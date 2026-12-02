using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanDeviceBridge.Host;

public sealed record TerminalDevice(Guid Id, string Kind, string Name, string? Address, string? Browser,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

public sealed record ConnectionEvent(DateTimeOffset At, string Event, string? Connection, string? Address,
    string? Path, int? Status, Guid? TerminalId, string? Channel, string? Detail, string? Browser);

internal sealed record TerminalHello(string? Token, string? Kind, string? Name);

public sealed class ConnectionHistory
{
    private const int DeviceLimit = 512;
    private const int RecentLimit = 200;
    private const long LogLimit = 1024 * 1024;
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    private readonly object gate = new();
    private readonly Dictionary<string, Registration> terminals = new(StringComparer.Ordinal);
    private readonly Queue<ConnectionEvent> recent = new();
    private readonly string? registry;
    private bool registryWritable = true;

    public string? LogPath { get; }

    internal ConnectionHistory(string? pairingStore)
    {
        if (pairingStore is null) return;

        var root = Path.GetDirectoryName(Path.GetFullPath(pairingStore))!;
        var name = Path.GetFileNameWithoutExtension(pairingStore);
        var prefix = name == "pairings" ? "" : name + "-";
        registry = Path.Combine(root, prefix + "terminals.json");
        LogPath = Path.Combine(root, "Logs", prefix + "connections.jsonl");
        LoadRegistry();
        LoadRecent(LogPath + ".1");
        LoadRecent(LogPath);
    }

    public TerminalDevice[] Devices()
    {
        lock (gate)
            return terminals.Values.Select(entry => entry.Device).OrderByDescending(device => device.LastSeen).ToArray();
    }

    public ConnectionEvent[] Recent()
    {
        lock (gate)
            return [.. recent.Reverse()];
    }

    internal TerminalDevice? Register(string? token, string? kind, string? name, string? address, string? browser)
    {
        if (!IsHexKey(token) || kind is not ("browser" or "desktop")) return null;

        var key = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token!)));
        name = BoundedText(name, 48);
        address = BoundedText(address, 64);
        browser = BoundedText(browser, 512);
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            var existing = terminals.GetValueOrDefault(key);
            var previous = existing?.Device;
            var device = new TerminalDevice(previous?.Id ?? Guid.NewGuid(), previous?.Kind ?? kind,
                name ?? previous?.Name ?? (kind == "desktop" ? "Loch 桌面" : "Web 设备"),
                address ?? previous?.Address, browser ?? previous?.Browser, previous?.FirstSeen ?? now, now);
            var changed = previous is null || previous.Name != device.Name ||
                previous.Address != device.Address || previous.Browser != device.Browser;
            var written = existing?.WrittenAt ?? DateTimeOffset.MinValue;
            terminals[key] = new Registration(key, device, written);
            if (terminals.Count > DeviceLimit)
            {
                var oldest = terminals.MinBy(entry => entry.Value.Device.LastSeen);
                terminals.Remove(oldest.Key);
            }

            if ((changed || now - written >= TimeSpan.FromSeconds(30)) && SaveRegistry())
                terminals[key] = new Registration(key, device, now);
            return device;
        }
    }

    internal void Record(string kind, string? connection = null, string? address = null, string? path = null,
        int? status = null, Guid? terminal = null, string? channel = null, string? detail = null, string? browser = null)
    {
        var entry = new ConnectionEvent(DateTimeOffset.UtcNow, kind, BoundedText(connection, 128),
            BoundedText(address, 64), BoundedText(path, 160), status, terminal, BoundedText(channel, 12),
            BoundedText(detail, 100), BoundedText(browser, 512));
        lock (gate)
        {
            Enqueue(entry);
            if (LogPath is null) return;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length >= LogLimit)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
                File.AppendAllText(LogPath, JsonSerializer.Serialize(entry, Format) + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Loch could not record a connection event: {0}", error.Message);
            }
        }
    }

    private void Enqueue(ConnectionEvent entry)
    {
        recent.Enqueue(entry);
        if (recent.Count > RecentLimit) recent.Dequeue();
    }

    private void LoadRecent(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            foreach (var line in File.ReadLines(path).TakeLast(RecentLimit))
            {
                try
                {
                    if (JsonSerializer.Deserialize<ConnectionEvent>(line, Format) is { Event.Length: > 0 } entry)
                        Enqueue(entry);
                }
                catch (JsonException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Loch could not load connection history: {0}", error.Message);
        }
    }

    private void LoadRegistry()
    {
        if (registry is null || !File.Exists(registry)) return;
        try
        {
            var entries = JsonSerializer.Deserialize<Registration[]>(File.ReadAllText(registry), Format);
            if (entries is null || entries.Length > DeviceLimit || entries.Any(entry => entry?.Device is null ||
                !IsHexKey(entry.Key) || entry.Device.Id == Guid.Empty) ||
                entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != entries.Length)
                throw new InvalidDataException("Loch terminal registry has an invalid format.");
            foreach (var entry in entries)
                terminals.Add(entry.Key, entry with { WrittenAt = entry.Device.LastSeen });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            registryWritable = false;
            Trace.TraceWarning("Loch could not load the terminal registry: {0}", error.Message);
        }
    }

    private bool SaveRegistry()
    {
        if (registry is null || !registryWritable) return false;
        var pending = registry + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
            File.WriteAllText(pending, JsonSerializer.Serialize(terminals.Values, Format));
            File.Move(pending, registry, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Loch could not save the terminal registry: {0}", error.Message);
            return false;
        }
        finally
        {
            try { if (File.Exists(pending)) File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Loch could not remove a terminal registry staging file: {0}", error.Message);
            }
        }
    }

    private static bool IsHexKey(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string? BoundedText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new StringBuilder(Math.Min(value.Length, limit));
        foreach (var character in value)
        {
            if (!char.IsControl(character)) text.Append(character);
            if (text.Length == limit) break;
        }
        return text.ToString();
    }

    private sealed record Registration(string Key, TerminalDevice Device, DateTimeOffset WrittenAt);
}
