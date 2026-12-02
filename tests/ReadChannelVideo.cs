#:project ../src/LanDeviceBridge.Host/LanDeviceBridge.Host.csproj

using LanDeviceBridge.Host;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
var options = BridgeOptions.FromEnvironment();
var services = await ChannelDiscovery.FindServicesAsync(options, timeout.Token);
if (args is ["--list"])
{
    foreach (var service in services)
        Console.WriteLine($"{service.Port} {service.Id:N}");
    return 0;
}

if (args is not [var portText, var number, var idText, var path] ||
    !int.TryParse(portText, out var port) || !Guid.TryParse(idText, out var id))
    return 2;
var servicePeer = services.Single(peer => peer.Port == port);
var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
if (!await ChannelDiscovery.RegisterDesktopAsync(servicePeer, token, Environment.MachineName, timeout.Token))
    throw new InvalidOperationException("The service did not register the desktop terminal.");
var cameras = await ChannelDiscovery.ReadCamerasAsync(servicePeer, number, timeout.Token)
    ?? throw new InvalidOperationException("The selected service is unavailable.");
var camera = cameras.Single(item => item.Camera.Id == id && item.Camera.VideoActive);

var received = 0;
await foreach (var frame in camera.ReadFramesAsync(timeout.Token))
{
    if (++received == 1)
    {
        var pending = path + ".tmp";
        await File.WriteAllBytesAsync(pending, frame, timeout.Token);
        File.Move(pending, path);
        Console.WriteLine("Receiving from " + camera.Peer.Address);
    }
}
Console.WriteLine($"Stream closed after {received} access units.");
return received > 0 ? 0 : 1;
