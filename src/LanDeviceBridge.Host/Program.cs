using LanDeviceBridge.Host;

var options = BridgeOptions.FromEnvironment();

if (args is ["certificate", var directory])
{
    Console.WriteLine(DevelopmentCertificate.Create(directory, options.Address, options.CertificatePassword));
    return;
}

await using var host = await BridgeHost.StartAsync(options);
Console.WriteLine($"LAN endpoint {options.LanOrigin}");
await host.WaitForShutdownAsync();
