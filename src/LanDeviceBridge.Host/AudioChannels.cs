using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace LanDeviceBridge.Host;

public readonly record struct AudioSignal(double Level, bool Receiving, bool Audible);
internal sealed record SoundPlaybackStats(int Received, int Dropped, int Underruns, int FullScaleSamples,
    int Peak, int QueuedPackets, int TargetPackets)
{
    internal bool IsValid => Received is >= 0 and <= 5000 && Dropped >= 0 && Dropped <= Received &&
        Underruns is >= 0 and <= 500 && FullScaleSamples is >= 0 and <= 500_000 && Peak is >= 0 and <= 32768 &&
        QueuedPackets is >= 0 and <= 8 && TargetPackets is >= 3 and <= 6;
}

internal sealed record SoundDiagnostics(long CapturedPackets, long FullScaleInputPackets,
    long PlaybackUnderruns, long PlaybackDrops, DateTimeOffset? PlaybackUpdatedAt, SoundPlaybackStats? LatestPlayback);

public sealed class AudioChannels
{
    public const int SampleRate = 48_000;
    public const int PacketSamples = 960;
    public const int VoicePacketBytes = PacketSamples * 2;
    public const int SoundPacketBytes = PacketSamples * 4;

    private readonly ConcurrentDictionary<Guid, Feed> voices = new();
    private readonly ConcurrentDictionary<Guid, Feed> sounds = new();
    internal event Action<Guid>? SoundPermissionChanged;

    public bool HasVoice(Guid device) => voices.ContainsKey(device);
    public bool IsVoiceSource(Guid device, Guid connection) =>
        voices.TryGetValue(device, out var feed) && feed.Owner == connection;
    public bool IsSoundAllowed(Guid device) => sounds.ContainsKey(device);
    public bool HasSoundGrants => !sounds.IsEmpty;
    public int SoundListeners(Guid device) => sounds.TryGetValue(device, out var feed) ? feed.ListenerCount : 0;
    public AudioSignal VoiceSignal(Guid device) => voices.TryGetValue(device, out var feed) ? feed.Signal : default;
    public AudioSignal SoundSignal(Guid device) => sounds.TryGetValue(device, out var feed) ? feed.Signal : default;
    internal SoundDiagnostics? GetSoundDiagnostics(Guid device) =>
        sounds.TryGetValue(device, out var feed) ? feed.Diagnostics : null;

    internal void ReportSoundPlayback(Guid device, SoundPlaybackStats stats)
    {
        if (sounds.TryGetValue(device, out var feed) && stats.IsValid)
            feed.ReportPlayback(stats);
    }

    public void StopSound()
    {
        foreach (var device in sounds.Keys)
            SetSoundAllowed(device, false);
    }

    public void SetSoundAllowed(Guid device, bool allowed)
    {
        if (allowed)
        {
            if (sounds.TryAdd(device, new Feed()))
                SoundPermissionChanged?.Invoke(device);
        }
        else if (sounds.TryRemove(device, out var feed))
        {
            feed.Close();
            SoundPermissionChanged?.Invoke(device);
        }
    }

    public void PublishSound(byte[] packet)
    {
        if (packet.Length != SoundPacketBytes)
            throw new ArgumentException("Expected one 20 ms stereo PCM16 packet.", nameof(packet));
        var feeds = sounds.Values;
        if (feeds.Count == 0)
            return;
        var level = GetPeak(packet);
        foreach (var feed in feeds)
            feed.Publish(packet, level);
    }

    public async IAsyncEnumerable<byte[]> ReadVoiceAsync(Guid device,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        if (!voices.TryGetValue(device, out var feed) || feed.Listen() is not { } reader)
            yield break;
        try
        {
            await foreach (var packet in reader.Reader.ReadAllAsync(cancellation))
                yield return packet;
        }
        finally
        {
            feed.Unlisten(reader);
        }
    }

    internal async Task AcceptDeviceAsync(HttpContext context, Pairing devices, CancellationToken stopping)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var cancellation = lifetime.Token;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var buffer = new byte[1024];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), handshake.Token);
            var hello = received is { MessageType: WebSocketMessageType.Text, EndOfMessage: true }
                ? JsonSerializer.Deserialize<AudioHello>(buffer.AsSpan(0, received.Count), JsonSerializerOptions.Web)
                : null;
            var session = hello?.Token is { } token ? devices.FindSession(token, hello.Session) : null;
            if (session is null || hello?.Kind is not ("voice" or "sound"))
            {
                await RejectAsync(socket, "请先配对并连接电脑。", cancellation);
                return;
            }

            var transfer = hello.Kind == "voice" ? ReceiveVoiceAsync(socket, session, cancellation)
                : SendSoundAsync(socket, session.Id, cancellation);
            await Task.WhenAny(transfer, session.Disconnected.Task);
            await lifetime.CancelAsync();
            await transfer;
        }
        catch (JsonException)
        {
            if (socket.State == WebSocketState.Open)
                await RejectAsync(socket, "音频连接信息无效。", cancellation);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
    }

    internal async Task AcceptVoiceSubscriberAsync(HttpContext context, Guid device, CancellationToken stopping)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!voices.TryGetValue(device, out var feed) || feed.Listen() is not { } reader)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            await SendFeedAsync(socket, reader.Reader, 1, lifetime.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        finally
        {
            feed.Unlisten(reader);
        }
    }

    private async Task ReceiveVoiceAsync(WebSocket socket, DeviceSession session, CancellationToken cancellation)
    {
        var device = session.Id;
        var feed = new Feed(session.ConnectionId);
        if (!voices.TryAdd(device, feed))
        {
            await RejectAsync(socket, "这台设备已在共享麦克风。", cancellation);
            return;
        }

        try
        {
            await SendReadyAsync(socket, 1, cancellation);
            var buffer = new byte[VoicePacketBytes];
            var length = 0;
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), cancellation);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;
                if (result.MessageType != WebSocketMessageType.Binary)
                    break;
                length += result.Count;
                if (result.EndOfMessage && length == buffer.Length)
                {
                    feed.Publish(buffer, GetPeak(buffer));
                    buffer = new byte[VoicePacketBytes];
                    length = 0;
                    continue;
                }
                if (result.EndOfMessage || length == buffer.Length)
                    break;
            }
            await RejectAsync(socket, "麦克风数据格式无效。", cancellation);
        }
        finally
        {
            voices.TryRemove(new KeyValuePair<Guid, Feed>(device, feed));
            feed.Close();
        }
    }

    private async Task SendSoundAsync(WebSocket socket, Guid device, CancellationToken cancellation)
    {
        if (!sounds.TryGetValue(device, out var feed) || feed.Listen() is not { } reader)
        {
            await RejectAsync(socket, "请先在电脑上开启声音共享。", cancellation);
            return;
        }
        try
        {
            await SendFeedAsync(socket, reader.Reader, 2, cancellation);
        }
        finally
        {
            feed.Unlisten(reader);
        }
    }

    private static async Task SendFeedAsync(WebSocket socket, ChannelReader<byte[]> reader, int channels,
        CancellationToken cancellation)
    {
        await SendReadyAsync(socket, channels, cancellation);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var send = SendAsync(lifetime.Token);
        var receive = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
        try
        {
            var completed = await Task.WhenAny(send, receive);
            await completed;
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task SendAsync(CancellationToken token)
        {
            await foreach (var packet in reader.ReadAllAsync(token))
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token);
        }
    }

    private static ValueTask SendReadyAsync(WebSocket socket, int channels, CancellationToken cancellation) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "audio-ready", format = "pcm-s16le", sampleRate = SampleRate, channels, packetSamples = PacketSamples,
        }).AsMemory(), WebSocketMessageType.Text, true, cancellation);

    private static Task RejectAsync(WebSocket socket, string reason, CancellationToken cancellation) =>
        socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, cancellation);

    private sealed record AudioHello(string? Token, Guid Session, string? Kind);

    private static int GetPeak(ReadOnlySpan<byte> packet)
    {
        var peak = 0;
        for (var index = 0; index < packet.Length; index += 2)
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(packet[index..])));
        return peak;
    }

    private sealed class Feed(Guid owner = default)
    {
        private readonly object gate = new();
        private readonly HashSet<Channel<byte[]>> listeners = [];
        private bool closed;
        private long packetAt = -2000;
        private long signalAt = -2000;
        private int peak;
        private long capturedPackets;
        private long fullScaleInputPackets;
        private long playbackDrops;
        private long playbackUnderruns;
        private DateTimeOffset? playbackUpdatedAt;
        private SoundPlaybackStats? latestPlayback;
        internal Guid Owner { get; } = owner;
        internal int ListenerCount { get { lock (gate) return listeners.Count; } }
        internal SoundDiagnostics Diagnostics
        {
            get
            {
                lock (gate)
                    return new(capturedPackets, fullScaleInputPackets, playbackUnderruns, playbackDrops,
                        playbackUpdatedAt, latestPlayback);
            }
        }

        internal void ReportPlayback(SoundPlaybackStats stats)
        {
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (closed || listeners.Count == 0 || now - playbackUpdatedAt < TimeSpan.FromSeconds(1)) return;
                latestPlayback = stats;
                playbackUpdatedAt = now;
                playbackUnderruns += stats.Underruns;
                playbackDrops += stats.Dropped;
            }
        }
        internal AudioSignal Signal
        {
            get
            {
                lock (gate)
                {
                    var now = Environment.TickCount64;
                    return now - packetAt <= 1200
                        ? new AudioSignal(Math.Sqrt(peak / 32768.0) * 100, true, now - signalAt <= 700)
                        : default;
                }
            }
        }

        internal Channel<byte[]>? Listen()
        {
            lock (gate)
            {
                if (closed) return null;
                var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(6)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                });
                listeners.Add(channel);
                return channel;
            }
        }

        internal void Publish(byte[] packet, int level)
        {
            lock (gate)
            {
                if (closed) return;
                capturedPackets++;
                if (level >= 32767) fullScaleInputPackets++;
                packetAt = Environment.TickCount64;
                if (level >= 24)
                    signalAt = packetAt;
                peak = Math.Max(level, peak * 9 / 10);
                foreach (var listener in listeners)
                    listener.Writer.TryWrite(packet);
            }
        }

        internal void Unlisten(Channel<byte[]> channel)
        {
            lock (gate)
                listeners.Remove(channel);
            channel.Writer.TryComplete();
        }

        internal void Close()
        {
            lock (gate)
            {
                closed = true;
                foreach (var listener in listeners)
                {
                    while (listener.Reader.TryRead(out _)) { }
                    listener.Writer.TryComplete();
                }
                listeners.Clear();
            }
        }
    }
}
