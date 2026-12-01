using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace LanDeviceBridge.Host;

internal sealed class VideoSessions
{
    private readonly ConcurrentDictionary<Guid, VideoStream> streams = new();

    internal bool HasSource(Guid device) => streams.ContainsKey(device);

    internal IEnumerable<VideoStream> Sources => streams.Values;

    internal void ReportPreview(Guid device, double framesPerSecond, double bitsPerSecond)
    {
        if (streams.TryGetValue(device, out var stream))
            stream.ReportPreview(framesPerSecond, bitsPerSecond);
    }

    internal void ReportDecodeError(Guid device)
    {
        if (streams.TryGetValue(device, out var stream))
            stream.ReportDecodeError();
    }

    internal void RequestKeyframe(Guid device)
    {
        if (streams.TryGetValue(device, out var stream))
            stream.RequestFreshKeyframe();
    }

    internal async IAsyncEnumerable<byte[]> ReadFramesAsync(Guid device,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        if (!streams.TryGetValue(device, out var stream) || stream.Subscribe(preview: true) is not { } subscription)
            yield break;

        try
        {
            await foreach (var frame in subscription.Frames.Reader.ReadAllAsync(cancellation))
                yield return frame;
        }
        finally
        {
            stream.Unsubscribe(subscription);
        }
    }

    internal async Task RunDeviceAsync(WebSocket socket, Guid device, IPAddress address,
        Func<object, CancellationToken, ValueTask> send, Func<Signal, bool> tryControl, CancellationToken cancellation)
    {
        var buffer = new byte[32 * 1024];
        VideoPeer? peer = null;
        VideoStream? stream = null;
        string? activeId = null;

        void Stop()
        {
            if (stream is not null)
            {
                streams.TryRemove(new KeyValuePair<Guid, VideoStream>(device, stream));
                stream.Dispose();
                stream = null;
            }
            peer?.Dispose();
            peer = null;
            activeId = null;
        }

        try
        {
            while (await ReceiveTextAsync(socket, buffer, cancellation) is { } message)
            {
                Signal? signal;
                try
                {
                    signal = JsonSerializer.Deserialize<Signal>(message, JsonSerializerOptions.Web);
                }
                catch (JsonException)
                {
                    break;
                }

                if (signal is null)
                    break;
                if (tryControl(signal))
                    continue;
                if (!Guid.TryParse(signal.Id, out _))
                    break;

                if (signal.Type == "video-stats")
                {
                    if (activeId == signal.Id && signal.Stats is { ValueKind: JsonValueKind.Object } stats)
                        stream?.ReportSender(stats);
                    continue;
                }

                if (signal.Type == "video-stop")
                {
                    if (activeId == signal.Id)
                        Stop();
                    continue;
                }

                if (signal.Type != "video-offer" || signal.Sdp is null)
                    break;

                Stop();
                var next = new VideoStream();
                if (!NativeRtc.IsAvailable || !streams.TryAdd(device, next))
                {
                    next.Dispose();
                    await send(new { type = "video-error", id = signal.Id, message = "当前无法开启视频会话。" }, cancellation);
                    continue;
                }

                stream = next;
                activeId = signal.Id;
                try
                {
                    peer = new VideoPeer(address, stream);
                    stream.RequestKeyframe = peer.RequestKeyframe;
                    var answer = await peer.AnswerAsync(signal.Sdp, cancellation);
                    stream.RecordFeedback(answer);
                    await send(new { type = "video-answer", id = activeId, sdp = answer }, cancellation);
                }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException)
                {
                    var failedId = activeId;
                    Stop();
                    await send(new { type = "video-error", id = failedId, message = "视频协商失败，请重新共享。" }, cancellation);
                }
            }
        }
        finally
        {
            Stop();
        }
    }

    internal async Task AcceptSubscriberAsync(HttpContext context, Guid device, CancellationToken stopping)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!streams.TryGetValue(device, out var stream) || stream.Subscribe() is not { } subscription)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            var send = SendVideoAsync(socket, subscription, lifetime.Token);
            var receive = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
            try
            {
                var completed = await Task.WhenAny(send, receive);
                await completed;
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", lifetime.Token);
            }
            finally
            {
                lifetime.Cancel();
                await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        finally
        {
            stream.Unsubscribe(subscription);
        }
    }

    private static async Task SendVideoAsync(WebSocket socket, VideoStream.Subscription subscription,
        CancellationToken cancellation)
    {
        await SendAsync(socket, new { type = "video", codec = "h264", format = "annex-b" }, cancellation);
        await foreach (var frame in subscription.Frames.Reader.ReadAllAsync(cancellation))
            await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, cancellation);
    }

    private static async ValueTask<string?> ReceiveTextAsync(WebSocket socket, byte[] buffer,
        CancellationToken cancellation)
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var message = await socket.ReceiveAsync(buffer.AsMemory(length), cancellation);
            if (message.MessageType != WebSocketMessageType.Text)
                return null;

            length += message.Count;
            if (message.EndOfMessage)
                return Encoding.UTF8.GetString(buffer, 0, length);
        }
        return null;
    }

    private static ValueTask SendAsync(WebSocket socket, object message, CancellationToken cancellation) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, cancellation);

    internal sealed record Signal(string? Type, string? Id, string? Sdp, JsonElement? Stats,
        string? Kind, string? State, bool? Enabled);
}
