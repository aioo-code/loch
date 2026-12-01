using System.Diagnostics;
using System.Text.Json;

namespace LanDeviceBridge.Host;

internal sealed record TimedVideoSample<T>(long At, T Value);
internal sealed record PreviewVideoSample(double Fps, double Bitrate);
internal sealed record VideoFeedback(bool TransportCc, bool Remb, bool Ccfb);
internal readonly record struct VideoCounters(long Frames, long Bytes, long QueueFlushes, long DecodeErrors, long KeyframeRequests);

internal sealed record SenderVideoSample(double? CaptureFps, double? EncodedFps, double? Bitrate,
    double? AvailableBitrate, double? LossFraction, double? JitterMs, double? RttMs, double? Width, double? Height,
    string? Limitation)
{
    internal static SenderVideoSample Read(JsonElement value)
    {
        double? Number(string name, double max) => value.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var number) &&
            number >= 0 && number <= max ? number : null;
        var limitation = value.TryGetProperty("limitation", out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString() : null;
        return new SenderVideoSample(Number("captureFps", 240), Number("encodedFps", 240), Number("bitrate", 1e9),
            Number("availableBitrate", 1e10), Number("lossFraction", 1), Number("jitterMs", 60_000),
            Number("rttMs", 60_000), Number("width", 16384), Number("height", 16384),
            limitation is "none" or "cpu" or "bandwidth" or "other" ? limitation : null);
    }
}

internal sealed class VideoDiagnostics(VideoSessions sessions) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource stopping = new();
    private Task? recording;

    internal void Start() => recording = Task.Run(() => RecordAsync(stopping.Token));

    private async Task RecordAsync(CancellationToken cancellation)
    {
        var previous = new Dictionary<Guid, (long At, VideoCounters Counters)>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        StreamWriter? log = null;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                var sourceList = sessions.Sources.ToArray();
                var now = Environment.TickCount64;
                var timestamp = DateTimeOffset.UtcNow;
                var next = new Dictionary<Guid, (long At, VideoCounters Counters)>(sourceList.Length);
                foreach (var source in sourceList)
                {
                    var id = source.DiagnosticId;
                    var counters = source.Counters();
                    var old = previous.GetValueOrDefault(id, (source.StartedAt, default));
                    next[id] = (now, counters);
                    var elapsed = (now - old.At) / 1000.0;
                    if (elapsed <= 0)
                        continue;

                    var sender = Recent(source.SenderSample, now, 5000);
                    var preview = Recent(source.PreviewSample, now, 3000);
                    var row = new
                    {
                        timestamp,
                        type = "sample",
                        stream = id,
                        seconds = Math.Round((now - source.StartedAt) / 1000.0, 2),
                        sender = sender?.Value,
                        senderAgeMs = sender is null ? (long?)null : Math.Max(0, now - sender.At),
                        receiver = new
                        {
                            fps = Math.Round((counters.Frames - old.Counters.Frames) / elapsed, 2),
                            bitrate = Math.Round((counters.Bytes - old.Counters.Bytes) * 8 / elapsed),
                        },
                        preview = preview?.Value,
                        previewAgeMs = preview is null ? (long?)null : Math.Max(0, now - preview.At),
                        queueFlushes = counters.QueueFlushes - old.Counters.QueueFlushes,
                        decodeErrors = counters.DecodeErrors - old.Counters.DecodeErrors,
                        keyframeRequests = counters.KeyframeRequests - old.Counters.KeyframeRequests,
                        feedback = source.Feedback,
                    };
                    log ??= OpenLog();
                    await log.WriteLineAsync(JsonSerializer.Serialize(row, Format).AsMemory(), cancellation);
                }
                foreach (var ended in previous.Keys.Where(id => !next.ContainsKey(id)))
                {
                    log ??= OpenLog();
                    var line = JsonSerializer.Serialize(new { timestamp, type = "ended", stream = ended }, Format);
                    await log.WriteLineAsync(line.AsMemory(), cancellation);
                }
                if (log is not null)
                    await log.FlushAsync(cancellation);
                previous = next;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Trace.TraceWarning("Loch stopped writing video diagnostics ({0}).", error.GetType().Name);
        }
        finally
        {
            try { log?.Dispose(); }
            catch (IOException) { }
        }
    }

    private static TimedVideoSample<T>? Recent<T>(TimedVideoSample<T>? sample, long now, int maxAge) =>
        sample is not null && now - sample.At <= maxAge ? sample : null;

    private static StreamWriter OpenLog()
    {
        var directory = Environment.GetEnvironmentVariable("BRIDGE_VIDEO_LOG_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Loch", "Logs");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"video-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{Environment.ProcessId}.jsonl");
        return new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous));
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        if (recording is not null)
            await recording;
        stopping.Dispose();
    }
}
