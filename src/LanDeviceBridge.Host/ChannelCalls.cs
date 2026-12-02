using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace LanDeviceBridge.Host;

public sealed record ChannelCallPeer(Guid Id, string Name);
public sealed record ChannelCallSignal(string Type, Guid? Id = null, Guid? Target = null, string? Name = null,
    string? Reason = null, ChannelCallPeer[]? Peers = null);

internal sealed class ChannelCalls(CancellationToken stopping)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, BrowserGrant> browsers = [];
    private readonly Dictionary<Guid, Endpoint> endpoints = [];

    internal string RegisterBrowser(ChannelMember member)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (gate)
            browsers.Add(member.Id, new BrowserGrant(member, key));
        return key;
    }

    internal void RemoveBrowser(Guid id)
    {
        lock (gate)
        {
            browsers.Remove(id);
            if (endpoints.TryGetValue(id, out var endpoint))
            {
                Remove(endpoint);
                endpoint.Socket.Abort();
            }
        }
    }

    internal bool HasBrowser(Guid id)
    {
        lock (gate)
            return endpoints.ContainsKey(id);
    }

    internal async Task RunAsync(WebSocket socket, string? desktopChannel, CancellationToken request)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(request, stopping);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[4096];
        Endpoint? endpoint = null;
        try
        {
            var helloFrame = await ChannelCallWire.ReadAsync(socket, buffer, handshake.Token);
            if (helloFrame is not { Type: WebSocketMessageType.Text } frame) return;
            var hello = JsonSerializer.Deserialize(buffer.AsSpan(0, frame.Count), ChannelCallJson.Default.ChannelCallHello);
            endpoint = Attach(socket, desktopChannel, hello);
            if (endpoint is null)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Call endpoint unavailable", handshake.Token);
                return;
            }

            var sending = SendAsync(endpoint, lifetime.Token);
            try
            {
                while (await ChannelCallWire.ReadAsync(socket, buffer, lifetime.Token) is { } packet)
                {
                    if (packet.Type == WebSocketMessageType.Binary)
                    {
                        if (packet.Count == ChannelCallWire.AudioFrameBytes)
                            Forward(endpoint, buffer.AsSpan(0, packet.Count));
                        continue;
                    }

                    var signal = JsonSerializer.Deserialize(buffer.AsSpan(0, packet.Count), ChannelCallJson.Default.ChannelCallSignal);
                    if (signal is not null) Process(endpoint, signal);
                }
            }
            finally
            {
                lock (gate) Remove(endpoint);
                await lifetime.CancelAsync();
                await sending;
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or JsonException or InvalidDataException)
        {
            socket.Abort();
        }
    }

    private Endpoint? Attach(WebSocket socket, string? desktopChannel, ChannelCallHello? hello)
    {
        lock (gate)
        {
            var desktop = desktopChannel is not null;
            var id = Guid.NewGuid();
            var channel = desktopChannel;
            var name = hello?.Name?.Trim();
            if (!desktop)
            {
                if (hello?.Id is not { } browser || !browsers.TryGetValue(browser, out var grant) ||
                    endpoints.ContainsKey(browser) || hello.Key is not { Length: 64 } key ||
                    !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(key),
                        System.Text.Encoding.ASCII.GetBytes(grant.Key)))
                    return null;
                id = browser;
                name = grant.Member.Name;
                channel = grant.Member.Number;
            }
            if (channel is null || name is not { Length: >= 1 and <= 48 } || name.Any(char.IsControl) ||
                endpoints.Count >= 256)
                return null;

            var endpoint = new Endpoint(id, channel, name, desktop, socket);
            endpoints.Add(id, endpoint);
            endpoint.Post(new ChannelCallSignal("ready"));
            if (desktop) PublishPeers(channel);
            else PublishPeers(endpoint);
            return endpoint;
        }
    }

    private void Remove(Endpoint endpoint)
    {
        if (!endpoints.TryGetValue(endpoint.Id, out var existing) || existing != endpoint) return;
        endpoints.Remove(endpoint.Id);
        endpoint.Outgoing.Writer.TryComplete();
        if (endpoint.Call is { } call) Finish(call, "disconnected");
        if (endpoint.Desktop) PublishPeers(endpoint.Number);
    }

    private void PublishPeers(string number)
    {
        foreach (var browser in endpoints.Values.Where(peer => !peer.Desktop && peer.Number == number))
            PublishPeers(browser);
    }

    private void PublishPeers(Endpoint browser) =>
        browser.Post(new ChannelCallSignal("peers", Peers: endpoints.Values
            .Where(peer => peer.Desktop && peer.Number == browser.Number)
            .Select(peer => new ChannelCallPeer(peer.Id, peer.Name)).ToArray()));

    private void Process(Endpoint from, ChannelCallSignal signal)
    {
        lock (gate)
        {
            if (!endpoints.TryGetValue(from.Id, out var existing) || existing != from) return;
            if (signal.Type == "dial")
            {
                if (from.Call is not null) return;
                if (signal.Target is not { } target || !endpoints.TryGetValue(target, out var to) ||
                    to.Number != from.Number || to.Desktop == from.Desktop)
                {
                    from.Post(new ChannelCallSignal("ended", Reason: "unavailable"));
                    return;
                }
                if (to.Call is not null)
                {
                    from.Post(new ChannelCallSignal("ended", Reason: "busy"));
                    return;
                }
                var call = new Call(Guid.NewGuid(), from, to);
                from.Call = to.Call = call;
                from.Post(ToSignal("ringing", call, to));
                to.Post(ToSignal("incoming", call, from));
                _ = ExpireAsync(call);
                return;
            }

            if (from.Call is not { } current || signal.Id != current.Id) return;
            if (signal.Type == "end")
            {
                Finish(current, current.Active ? "hangup" : current.Callee == from ? "declined" : "cancelled");
            }
            else if (signal.Type == "accept" && current.Callee == from && !current.Active)
            {
                current.Active = true;
                current.Ringing.Cancel();
                current.Caller.Post(ToSignal("active", current, current.Callee));
                current.Callee.Post(ToSignal("active", current, current.Caller));
            }
        }
    }

    private static ChannelCallSignal ToSignal(string type, Call call, Endpoint other) =>
        new(type, call.Id, other.Id, other.Name);

    private async Task ExpireAsync(Call call)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), call.Ringing.Token);
            lock (gate)
            {
                if (call.Caller.Call == call && !call.Active) Finish(call, "timeout");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (gate)
            {
                call.Ringing.Dispose();
                call.RingingFinished = true;
            }
        }
    }

    private static void Finish(Call call, string reason)
    {
        call.Caller.Call = call.Callee.Call = null;
        if (!call.RingingFinished) call.Ringing.Cancel();
        var signal = new ChannelCallSignal("ended", call.Id, Reason: reason);
        call.Caller.Post(signal);
        call.Callee.Post(signal);
    }

    private void Forward(Endpoint endpoint, ReadOnlySpan<byte> packet)
    {
        lock (gate)
        {
            if (endpoint.Call is not { Active: true } call || ChannelCallWire.AudioId(packet) != call.Id) return;
            var target = endpoint == call.Caller ? call.Callee : call.Caller;
            if (Volatile.Read(ref target.PendingAudio) >= 4) return;
            Interlocked.Increment(ref target.PendingAudio);
            if (!target.Outgoing.Writer.TryWrite(new Outbound(packet.ToArray(), call.Id)))
                Interlocked.Decrement(ref target.PendingAudio);
        }
    }

    private async Task SendAsync(Endpoint endpoint, CancellationToken cancellation)
    {
        try
        {
            await foreach (var frame in endpoint.Outgoing.Reader.ReadAllAsync(cancellation))
            {
                if (frame.Call is { } id)
                {
                    Interlocked.Decrement(ref endpoint.PendingAudio);
                    lock (gate)
                    {
                        if (endpoint.Call is not { Active: true } active || active.Id != id) continue;
                    }
                }
                await endpoint.Socket.SendAsync(frame.Bytes.AsMemory(),
                    frame.Call.HasValue ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, cancellation);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException)
        {
            endpoint.Socket.Abort();
        }
    }

    private sealed record BrowserGrant(ChannelMember Member, string Key);
    private sealed record Outbound(byte[] Bytes, Guid? Call = null);

    private sealed class Call(Guid id, Endpoint caller, Endpoint callee)
    {
        public Guid Id { get; } = id;
        public Endpoint Caller { get; } = caller;
        public Endpoint Callee { get; } = callee;
        public bool Active { get; set; }
        public CancellationTokenSource Ringing { get; } = new();
        public bool RingingFinished { get; set; }
    }

    private sealed class Endpoint(Guid id, string number, string name, bool desktop, WebSocket socket)
    {
        public Guid Id { get; } = id;
        public string Number { get; } = number;
        public string Name { get; } = name;
        public bool Desktop { get; } = desktop;
        public WebSocket Socket { get; } = socket;
        public Call? Call { get; set; }
        public int PendingAudio;
        public Channel<Outbound> Outgoing { get; } = Channel.CreateBounded<Outbound>(32);

        public void Post(ChannelCallSignal signal)
        {
            if (!Outgoing.Writer.TryWrite(new Outbound(JsonSerializer.SerializeToUtf8Bytes(signal,
                    ChannelCallJson.Default.ChannelCallSignal))))
                Socket.Abort();
        }
    }
}
