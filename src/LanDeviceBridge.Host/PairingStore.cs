using System.Text.Json;

namespace LanDeviceBridge.Host;

internal sealed record SavedPairing(string TokenHash, Guid Id, string Name, CameraQuality Quality);

internal sealed class PairingStore : IDisposable
{
    private readonly string path;
    private readonly FileStream exclusive;

    internal PairingStore(string path)
    {
        this.path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        exclusive = new FileStream(this.path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal SavedPairing[] Load()
    {
        if (!File.Exists(path)) return [];
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<SavedPairing[]>(file)
            ?? throw new InvalidDataException("配对记录格式不正确。");
    }

    internal void Save(SavedPairing[] records)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, records);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose() => exclusive.Dispose();
}
