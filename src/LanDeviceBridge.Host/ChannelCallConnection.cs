using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanDeviceBridge.Host;

internal static class ChannelCallWire
{
    internal const int AudioHeaderBytes = 16;
    internal const int AudioFrameBytes = AudioHeaderBytes + AudioChannels.VoicePacketBytes;
    internal static Guid AudioId(ReadOnlySpan<byte> frame) => new(frame[..AudioHeaderBytes], bigEndian: true);

    internal static async ValueTask<(WebSocketMessageType Type, int Count)?> ReadAsync(WebSocket socket, byte[] buffer,
        CancellationToken cancellation)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(count), cancellation);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            count += part.Count;
            if (part.EndOfMessage) return (part.MessageType, count);
        }
        throw new InvalidDataException("Invalid call message size.");
    }
}

internal sealed record ChannelCallHello(Guid? Id = null, string? Key = null, string? Name = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChannelCallHello))]
[JsonSerializable(typeof(ChannelCallSignal))]
internal partial class ChannelCallJson : JsonSerializerContext;

public sealed record ChannelCallFrame(ChannelCallSignal? Signal = null, Guid? CallId = null, byte[]? Audio = null);

public sealed class ChannelCallConnection : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim send = new(1);

    public static async Task<ChannelCallConnection> OpenAsync(ChannelPeer peer, string number, string name,
        CancellationToken cancellation)
    {
        if (CollaborationChannels.NormalizeNumber(number) != number)
            throw new ArgumentException("Invalid channel number.", nameof(number));
        var connection = new ChannelCallConnection();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            connection.socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                peer.CheckCertificate(certificate, errors);
            await connection.socket.ConnectAsync(peer.Endpoint($"/channel/v1/{number}/call", "wss"), deadline.Token);
            await connection.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new ChannelCallHello(Name: name),
                    ChannelCallJson.Default.ChannelCallHello),
                WebSocketMessageType.Text, deadline.Token);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async IAsyncEnumerable<ChannelCallFrame> ReadAsync([EnumeratorCancellation] CancellationToken cancellation)
    {
        // The peer list may contain every desktop in the channel.
        var buffer = new byte[64 * 1024];
        while (await ChannelCallWire.ReadAsync(socket, buffer, cancellation) is { } frame)
        {
            if (frame.Type == WebSocketMessageType.Text)
            {
                var signal = JsonSerializer.Deserialize(buffer.AsSpan(0, frame.Count), ChannelCallJson.Default.ChannelCallSignal);
                if (signal is not null) yield return new ChannelCallFrame(Signal: signal);
            }
            else if (frame.Count == ChannelCallWire.AudioFrameBytes)
                yield return new ChannelCallFrame(CallId: ChannelCallWire.AudioId(buffer),
                    Audio: buffer.AsSpan(ChannelCallWire.AudioHeaderBytes, AudioChannels.VoicePacketBytes).ToArray());
        }
    }

    public ValueTask SignalAsync(ChannelCallSignal signal, CancellationToken cancellation) =>
        SendAsync(JsonSerializer.SerializeToUtf8Bytes(signal, ChannelCallJson.Default.ChannelCallSignal),
            WebSocketMessageType.Text, cancellation);

    public ValueTask AudioAsync(Guid callId, byte[] packet, CancellationToken cancellation)
    {
        if (packet.Length != AudioChannels.VoicePacketBytes)
            throw new ArgumentException("Unexpected call audio length.", nameof(packet));
        var frame = new byte[ChannelCallWire.AudioFrameBytes];
        callId.TryWriteBytes(frame, bigEndian: true, out _);
        packet.CopyTo(frame, ChannelCallWire.AudioHeaderBytes);
        return SendAsync(frame, WebSocketMessageType.Binary, cancellation);
    }

    private async ValueTask SendAsync(byte[] bytes, WebSocketMessageType type, CancellationToken cancellation)
    {
        await send.WaitAsync(cancellation);
        try { await socket.SendAsync(bytes.AsMemory(), type, true, cancellation); }
        finally { send.Release(); }
    }

    public void Dispose() => socket.Dispose();
}
