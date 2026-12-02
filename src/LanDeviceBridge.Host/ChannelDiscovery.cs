using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanDeviceBridge.Host;

public sealed record ChannelPeer(Guid Id, string Name, IPAddress Address, int Port, string Fingerprint)
{
    public string Origin => $"https://{Address}:{Port}";

    internal Uri Endpoint(string path, string scheme = "https") => new UriBuilder(scheme, Address.ToString(), Port, path).Uri;

    internal bool CheckCertificate(X509Certificate? certificate, SslPolicyErrors errors) =>
        certificate is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
        string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), Fingerprint, StringComparison.OrdinalIgnoreCase);
}

public sealed record RemoteChannelCamera(ChannelPeer Peer, string Number, ChannelCameraStatus Camera)
{
    public async IAsyncEnumerable<byte[]> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellation)
    {
        using var socket = new ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            Peer.CheckCertificate(certificate, errors);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(4));
            await socket.ConnectAsync(Peer.Endpoint($"/channel/v1/{Number}/devices/{Camera.Id:D}/video", "wss"), connect.Token);
        }

        var buffer = new byte[64 * 1024];
        using var frame = new MemoryStream();
        var header = await socket.ReceiveAsync(buffer.AsMemory(), cancellation);
        if (header is not { MessageType: WebSocketMessageType.Text, EndOfMessage: true })
            throw new InvalidDataException("频道视频格式无效。");
        using var metadata = JsonDocument.Parse(buffer.AsMemory(0, header.Count));
        if (metadata.RootElement.GetProperty("codec").GetString() != "h264" ||
            metadata.RootElement.GetProperty("format").GetString() != "annex-b")
            throw new InvalidDataException("频道视频格式无效。");

        while (true)
        {
            var packet = await socket.ReceiveAsync(buffer.AsMemory(), cancellation);
            if (packet.MessageType == WebSocketMessageType.Close)
                yield break;
            if (packet.MessageType != WebSocketMessageType.Binary || frame.Length + packet.Count > 16 * 1024 * 1024)
                throw new InvalidDataException("频道视频帧无效。");

            frame.Write(buffer, 0, packet.Count);
            if (packet.EndOfMessage)
            {
                yield return frame.ToArray();
                frame.SetLength(0);
            }
        }
    }
}

public sealed class ChannelDiscovery : IAsyncDisposable
{
    private const string Query = "LOCH-DISCOVER/2 ";
    private const string Response = "LOCH-HOST/2 ";
    private static readonly IPAddress Group = IPAddress.Parse("239.255.42.42");

    private readonly UdpClient listener;
    private readonly CancellationTokenSource lifetime;
    private readonly Task worker;

    internal ChannelDiscovery(BridgeOptions options, ChannelPeer service, CancellationToken stopping)
    {
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            socket.Client.ExclusiveAddressUse = false;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, options.ChannelDiscoveryPort));
            socket.JoinMulticastGroup(Group, options.Address);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        listener = socket;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        worker = ReplyAsync(service, lifetime.Token);
    }

    public static async Task<ChannelPeer[]> FindServicesAsync(BridgeOptions options, CancellationToken cancellation)
    {
        using var socket = new UdpClient(new IPEndPoint(options.Address, 0));
        socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, options.Address.GetAddressBytes());
        socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        var nonce = RandomNumberGenerator.GetHexString(16);
        var peers = new HashSet<ChannelPeer>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(650));

        try
        {
            await socket.SendAsync(Encoding.ASCII.GetBytes(Query + nonce),
                new IPEndPoint(Group, options.ChannelDiscoveryPort), deadline.Token);
            while (peers.Count < 32)
            {
                var received = await socket.ReceiveAsync(deadline.Token);
                var address = received.RemoteEndPoint.Address;
                var expected = Response + nonce + " ";
                if (!BridgeOptions.IsLanAddress(address) || received.Buffer.Length > 256)
                    continue;
                var text = Encoding.ASCII.GetString(received.Buffer);
                if (!text.StartsWith(expected, StringComparison.Ordinal))
                    continue;
                if (text[expected.Length..].Split(' ') is [var portText, var fingerprint, var idText, var encodedName] &&
                    int.TryParse(portText, out var port) && port is >= 1 and <= 65535 &&
                    fingerprint.Length == 64 && fingerprint.All(Uri.IsHexDigit) &&
                    Guid.TryParseExact(idText, "N", out var id) && id != Guid.Empty &&
                    DecodeServiceName(encodedName) is { } name)
                    peers.Add(new ChannelPeer(id, name, address, port, fingerprint));
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        return [.. peers];
    }

    public static async Task<RemoteChannelCamera[]?> ReadCamerasAsync(ChannelPeer peer, string number,
        CancellationToken cancellation)
    {
        if (CollaborationChannels.NormalizeNumber(number) != number)
            throw new ArgumentException("Invalid channel number.", nameof(number));

        using var http = OpenServiceClient(peer);
        try
        {
            using var response = await http.GetAsync(peer.Endpoint($"/channel/v1/{number}/devices"), cancellation);
            response.EnsureSuccessStatusCode();
            var cameras = await response.Content.ReadFromJsonAsync(ChannelJsonContext.Default.ChannelCameraStatusArray, cancellation);
            return (cameras ?? []).Where(camera => camera is { Id: var id, Name.Length: >= 1 and <= 48 } && id != Guid.Empty)
                .Select(camera => new RemoteChannelCamera(peer, number, camera)).ToArray();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    public static async Task<bool> RegisterDesktopAsync(ChannelPeer peer, string token, string name,
        CancellationToken cancellation)
    {
        using var http = OpenServiceClient(peer);
        try
        {
            using var response = await http.PostAsJsonAsync(peer.Endpoint("/device/v1/terminal"),
                new TerminalHello(token, "desktop", name), ChannelJsonContext.Default.TerminalHello, cancellation);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException ||
            error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    private static HttpClient OpenServiceClient(ChannelPeer peer) =>
        new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => peer.CheckCertificate(certificate, errors),
        })
        {
            Timeout = TimeSpan.FromSeconds(2),
            MaxResponseContentBufferSize = 64 * 1024
        };

    private static string? DecodeServiceName(string text)
    {
        Span<byte> bytes = stackalloc byte[96];
        if (!Convert.TryFromBase64String(text, bytes, out var written)) return null;
        var name = Encoding.UTF8.GetString(bytes[..written]);
        return name is { Length: >= 1 and <= 48 } && !name.Any(char.IsControl) ? name : null;
    }

    private async Task ReplyAsync(ChannelPeer service, CancellationToken cancellation)
    {
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(service.Name));
        var description = $"{service.Port} {service.Fingerprint} {service.Id:N} {name}";
        try
        {
            while (true)
            {
                var request = await listener.ReceiveAsync(cancellation);
                if (request.Buffer.Length != Query.Length + 16 || !BridgeOptions.IsLanAddress(request.RemoteEndPoint.Address))
                    continue;
                var text = Encoding.ASCII.GetString(request.Buffer);
                if (!text.StartsWith(Query, StringComparison.Ordinal) || !text[Query.Length..].All(Uri.IsHexDigit))
                    continue;
                var reply = Encoding.ASCII.GetBytes($"{Response}{text[Query.Length..]} {description}");
                await listener.SendAsync(reply, request.RemoteEndPoint, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (SocketException error) { System.Diagnostics.Trace.TraceWarning("Loch channel discovery stopped: {0}", error.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await worker; }
        finally
        {
            listener.Dispose();
            lifetime.Dispose();
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ChannelCameraStatus[]))]
[JsonSerializable(typeof(TerminalHello))]
internal partial class ChannelJsonContext : JsonSerializerContext;
