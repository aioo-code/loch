using System.Text.Json;
using System.Threading.Channels;

namespace LanDeviceBridge.Host;

internal sealed class VideoStream : IDisposable
{
    internal sealed class Subscription(bool preview)
    {
        internal readonly Channel<byte[]> Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(preview ? 4 : 8)
        {
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        internal bool NeedsKeyframe = true;
        internal bool IsPreview { get; } = preview;
    }

    private readonly object gate = new();
    private readonly HashSet<Subscription> subscribers = [];
    private bool closed;
    private long lastKeyframeRequest;
    private long receiveFrames;
    private long receiveBytes;
    private long previewQueueFlushes;
    private long decodeErrors;
    private long keyframeRequests;
    private TimedVideoSample<SenderVideoSample>? sender;
    private TimedVideoSample<PreviewVideoSample>? preview;
    private VideoFeedback? feedback;

    internal Guid DiagnosticId { get; } = Guid.NewGuid();
    internal long StartedAt { get; } = Environment.TickCount64;

    internal Action? RequestKeyframe { get; set; }

    internal Subscription? Subscribe(bool preview = false)
    {
        Subscription subscription;
        lock (gate)
        {
            if (closed)
                return null;

            subscription = new Subscription(preview);
            subscribers.Add(subscription);
        }

        RequestFreshKeyframe();
        return subscription;
    }

    internal void Unsubscribe(Subscription subscription)
    {
        lock (gate)
        {
            subscribers.Remove(subscription);
            subscription.Frames.Writer.TryComplete();
        }
    }

    internal void Publish(byte[] frame)
    {
        Interlocked.Increment(ref receiveFrames);
        Interlocked.Add(ref receiveBytes, frame.Length);
        var keyframe = ContainsIdr(frame);
        var needKeyframe = false;
        lock (gate)
        {
            foreach (var subscriber in subscribers)
            {
                if (subscriber.NeedsKeyframe && !keyframe)
                {
                    needKeyframe = true;
                    continue;
                }

                if (subscriber.Frames.Writer.TryWrite(frame))
                {
                    subscriber.NeedsKeyframe = false;
                    continue;
                }

                if (subscriber.IsPreview)
                    Interlocked.Increment(ref previewQueueFlushes);
                while (subscriber.Frames.Reader.TryRead(out _)) { }
                subscriber.NeedsKeyframe = !keyframe;
                if (keyframe)
                    subscriber.Frames.Writer.TryWrite(frame);
                else
                    needKeyframe = true;
            }
        }

        if (needKeyframe)
            RequestFreshKeyframe();
    }

    internal void RequestFreshKeyframe()
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref lastKeyframeRequest);
        if (RequestKeyframe is { } request && now - previous >= 500 &&
            Interlocked.CompareExchange(ref lastKeyframeRequest, now, previous) == previous)
        {
            Interlocked.Increment(ref keyframeRequests);
            request();
        }
    }

    internal void ReportSender(JsonElement stats)
    {
        var now = Environment.TickCount64;
        if (Volatile.Read(ref sender) is { } previous && now - previous.At < 1000)
            return;

        Volatile.Write(ref sender, new TimedVideoSample<SenderVideoSample>(now, SenderVideoSample.Read(stats)));
    }

    internal void ReportPreview(double framesPerSecond, double bitsPerSecond) =>
        Volatile.Write(ref preview, new TimedVideoSample<PreviewVideoSample>(Environment.TickCount64,
            new PreviewVideoSample(framesPerSecond, bitsPerSecond)));

    internal void ReportDecodeError() => Interlocked.Increment(ref decodeErrors);

    internal void RecordFeedback(string answer) =>
        Volatile.Write(ref feedback, new VideoFeedback(answer.Contains(" transport-cc", StringComparison.Ordinal),
            answer.Contains(" goog-remb", StringComparison.Ordinal), answer.Contains(" ack ccfb", StringComparison.Ordinal)));

    internal VideoCounters Counters() => new(Interlocked.Read(ref receiveFrames), Interlocked.Read(ref receiveBytes),
        Interlocked.Read(ref previewQueueFlushes), Interlocked.Read(ref decodeErrors), Interlocked.Read(ref keyframeRequests));

    internal TimedVideoSample<SenderVideoSample>? SenderSample => Volatile.Read(ref sender);
    internal TimedVideoSample<PreviewVideoSample>? PreviewSample => Volatile.Read(ref preview);
    internal VideoFeedback? Feedback => Volatile.Read(ref feedback);

    private static bool ContainsIdr(ReadOnlySpan<byte> frame)
    {
        for (var index = 0; index + 3 < frame.Length; index++)
            if (frame[index] == 0 && frame[index + 1] == 0 && frame[index + 2] == 1 &&
                (frame[index + 3] & 0x1f) == 5)
                return true;

        return false;
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            foreach (var subscriber in subscribers)
            {
                while (subscriber.Frames.Reader.TryRead(out _)) { }
                subscriber.Frames.Writer.TryComplete();
            }
            subscribers.Clear();
        }
    }
}
