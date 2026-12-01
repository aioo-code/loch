using System.Net.WebSockets;
using System.Text.Json;

if (args is not [var portText, var idText, var output, var framesText] ||
    !int.TryParse(portText, out var port) || port is < 1 or > 65535 ||
    !Guid.TryParse(idText, out var device) ||
    !int.TryParse(framesText, out var frames) || frames is < 1 or > 1800 ||
    Environment.GetEnvironmentVariable("BRIDGE_LOCAL_TOKEN") is not { Length: >= 32 } token)
{
    Console.Error.WriteLine("Set BRIDGE_LOCAL_TOKEN and supply: local-port device-id output.h264 frame-count");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
using var socket = new ClientWebSocket();
socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/local/v1/devices/{device:D}/video"), timeout.Token);
var buffer = new byte[65536];
var received = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage)
    throw new InvalidOperationException("The source did not describe its video format.");

using var metadata = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
if (metadata.RootElement.GetProperty("codec").GetString() != "h264" ||
    metadata.RootElement.GetProperty("format").GetString() != "annex-b")
    throw new InvalidOperationException("Expected Annex B H.264 video.");

await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
    buffer.Length, FileOptions.Asynchronous);
for (var frame = 0; frame < frames; frame++)
{
    do
    {
        received = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
        if (received.MessageType != WebSocketMessageType.Binary)
        {
            Console.Error.WriteLine($"Video ended after {frame} complete access units.");
            return 1;
        }
        await file.WriteAsync(buffer.AsMemory(0, received.Count), timeout.Token);
    }
    while (!received.EndOfMessage);
}

using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token);
Console.WriteLine($"Received {frames} H.264 access units, {file.Length} bytes.");
return 0;
