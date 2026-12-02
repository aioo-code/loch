namespace LanDeviceBridge.Host;

internal static class ServiceIdentity
{
    // Called while the host owns the pairing store lock.
    internal static Guid GetOrCreate(string? pairingStore)
    {
        var id = Guid.NewGuid();
        if (pairingStore is null) return id;

        var path = pairingStore + ".service-id";
        if (File.Exists(path))
        {
            if (Guid.TryParseExact(File.ReadAllText(path).Trim(), "N", out var existing) && existing != Guid.Empty)
                return existing;
            throw new InvalidDataException("本机 Loch 服务标识无效。");
        }

        var pending = path + "." + id.ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, id.ToString("N"));
            File.Move(pending, path);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
        return id;
    }
}
