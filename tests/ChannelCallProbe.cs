#:project ../src/LanDeviceBridge.Host/LanDeviceBridge.Host.csproj

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LanDeviceBridge.Host;

if (args is not [var portText, var number] || !int.TryParse(portText, out var port)) return 2;
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var services = await ChannelDiscovery.FindServicesAsync(BridgeOptions.FromEnvironment(), timeout.Token);
var service = services.Single(peer => peer.Port == port);
using var connection = await ChannelCallConnection.OpenAsync(service, number, "联测管理台", timeout.Token);
var read = ReadAsync();
while (await Console.In.ReadLineAsync(timeout.Token) is { } line)
{
    if (line.Split(' ') is not [var action, var idText] || !Guid.TryParse(idText, out var id)) return 2;
    if (action == "audio")
    {
        var sample = new byte[AudioChannels.VoicePacketBytes];
        Array.Fill(sample, (byte)17);
        for (var i = 0; i < 6; i++)
        {
            await connection.AudioAsync(id, sample, timeout.Token);
            await Task.Delay(20, timeout.Token);
        }
    }
    else
    {
        await connection.SignalAsync(action == "dial" ? new(action, Target: id) : new(action, id), timeout.Token);
    }
}
timeout.Cancel();
try { await read; } catch (OperationCanceledException) { }
return 0;

async Task ReadAsync()
{
    Guid? heard = null;
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    await foreach (var frame in connection.ReadAsync(timeout.Token))
    {
        if (frame.Signal is { } signal)
            Console.WriteLine(JsonSerializer.Serialize(signal, json));
        if (frame.CallId is { } id && heard != id && frame.Audio?.Any(sample => sample != 0) == true)
        {
            heard = id;
            Console.WriteLine(JsonSerializer.Serialize(new { type = "audio", id }, json));
        }
    }
}
