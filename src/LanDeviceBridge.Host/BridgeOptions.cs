using System.Net;
using System.Security.Cryptography;

namespace LanDeviceBridge.Host;

public sealed record BridgeOptions(
    IPAddress Address,
    int LanPort,
    int LocalPort,
    string WebRoot,
    string Certificate,
    string? CertificatePassword,
    string LocalToken,
    string? AdditionalWebOrigin,
    string? PairingStore = null)
{
    public int ChannelDiscoveryPort { get; init; } = 17362;

    public string LanOrigin => $"https://{Address}:{LanPort}";

    public static BridgeOptions FromEnvironment() => new(
        IPAddress.Parse(Read("BRIDGE_ADDRESS", "127.0.0.1")),
        int.Parse(Read("BRIDGE_LAN_PORT", "17360")),
        int.Parse(Read("BRIDGE_LOCAL_PORT", "17361")),
        Path.GetFullPath(Read("BRIDGE_WEB_ROOT", Path.Combine(AppContext.BaseDirectory, "web"))),
        Path.GetFullPath(Read("BRIDGE_CERTIFICATE", Path.Combine(".runtime", "bridge.pfx"))),
        Environment.GetEnvironmentVariable("BRIDGE_CERTIFICATE_PASSWORD"),
        Read("BRIDGE_LOCAL_TOKEN", Convert.ToHexString(RandomNumberGenerator.GetBytes(32))),
        Environment.GetEnvironmentVariable("BRIDGE_WEB_ORIGIN"),
        Path.GetFullPath(Read("BRIDGE_PAIRING_STORE", Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Loch", "pairings.json"))))
    {
        ChannelDiscoveryPort = int.Parse(Read("BRIDGE_CHANNEL_DISCOVERY_PORT", "17362")),
    };

    internal static bool IsLanAddress(IPAddress address) => address.GetAddressBytes() is
        [10 or 127, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    private static string Read(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
}
