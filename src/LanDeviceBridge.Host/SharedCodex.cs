using System.Net.WebSockets;
using System.Text.Json;

namespace LanDeviceBridge.Host;

internal sealed class SharedCodex(Uri endpoint) : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private int sequence;

    public async Task ConnectAsync(CancellationToken cancellation)
    {
        await socket.ConnectAsync(endpoint, cancellation);
        await RequestAsync("initialize", new { clientInfo = new { name = "loch", version = "1" } }, cancellation);
        await SendAsync(new { method = "initialized", @params = new { } }, cancellation);
    }

    public async Task<(string Status, bool Approval, string? Name)> ThreadAsync(Guid thread, CancellationToken ct)
    {
        var value = (await RequestAsync("thread/read", new { threadId = thread, includeTurns = false }, ct)).GetProperty("thread");
        var status = value.GetProperty("status");
        var flags = status.TryGetProperty("activeFlags", out var list) && list.ValueKind == JsonValueKind.Array && list.EnumerateArray().Any(
            flag => flag.GetString() is "waitingOnApproval" or "waitingOnUserInput");
        return (status.GetProperty("type").GetString()!, flags,
            value.TryGetProperty("name", out var name) ? name.GetString() : null);
    }

    public async Task<string> StartAsync(Guid thread, string text, IReadOnlyList<string> images, CancellationToken ct)
    {
        var input = new List<object> { new { type = "text", text, textElements = Array.Empty<object>() } };
        foreach (var path in images) input.Add(new { type = "localImage", path });
        var result = await RequestAsync("turn/start", new { threadId = thread, input }, ct);
        return result.GetProperty("turn").GetProperty("id").GetString()!;
    }

    public async Task<(string Status, string? Reply)> TurnAsync(Guid thread, string turn, CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var result = await RequestAsync("thread/turns/list",
                new { threadId = thread, limit = 20, sortDirection = "desc", itemsView = "full", cursor }, ct);
            foreach (var entry in result.GetProperty("data").EnumerateArray())
            {
                if (entry.GetProperty("id").GetString() != turn) continue;
                var items = entry.GetProperty("items").EnumerateArray()
                    .Where(item => item.GetProperty("type").GetString() == "agentMessage").ToArray();
                var final = items.LastOrDefault(item => item.TryGetProperty("phase", out var phase) &&
                    phase.GetString() == "final_answer");
                var reply = final.ValueKind == JsonValueKind.Object ? final.GetProperty("text").GetString() :
                    items.LastOrDefault().ValueKind == JsonValueKind.Object ? items[^1].GetProperty("text").GetString() : null;
                return (entry.GetProperty("status").GetString()!, reply);
            }
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        return ("unknown", null);
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        var id = ++sequence;
        await SendAsync(new { id, method, @params = parameters }, ct);
        var buffer = new byte[8192];
        while (true)
        {
            using var body = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new IOException("The shared Codex App Server disconnected.");
                body.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            using var packet = JsonDocument.Parse(body.ToArray());
            var root = packet.RootElement;
            // Desktop handles interactive server requests for the chat it owns.
            if (root.TryGetProperty("method", out _) || !root.TryGetProperty("id", out var key) ||
                key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out var responseId) || responseId != id)
                continue;
            if (root.TryGetProperty("error", out var error))
                throw new CodexRpcError(error.GetProperty("message").GetString() ?? "Codex rejected the request.");
            return root.GetProperty("result").Clone();
        }
    }

    private Task SendAsync(object payload, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(payload)), WebSocketMessageType.Text, true, ct);

    public void Dispose() => socket.Dispose();
}

internal sealed class CodexRpcError(string message) : Exception(message);
