using System.Diagnostics;
using System.Text.Json;
using LanDeviceBridge.Host;

namespace LanDeviceBridge_Desktop;

internal sealed record DesktopSession(Guid? ServiceId, string? Channel, string? TerminalToken = null,
    string? Theme = null, bool MultiVideo = false, string[]? HiddenChannels = null,
    int ChannelNumberLength = ChannelChat.DefaultChannelNumberLength)
{
    internal static DesktopSession Load(string? pairingStore)
    {
        if (pairingStore is null) return new(null, null);

        try
        {
            var path = pairingStore + ".desktop.json";
            if (File.Exists(path) && JsonSerializer.Deserialize<DesktopSession>(File.ReadAllText(path)) is { } session)
                return new(session.ServiceId == Guid.Empty ? null : session.ServiceId,
                    CollaborationChannels.NormalizeNumber(session.Channel),
                    session.TerminalToken is { Length: 64 } token && token.All(Uri.IsHexDigit) ? token : null,
                    session.Theme, session.MultiVideo, session.HiddenChannels,
                    session.ChannelNumberLength is >= 1 and <= ChannelChat.DefaultChannelNumberLength
                        ? session.ChannelNumberLength : ChannelChat.DefaultChannelNumberLength);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Loch could not load the desktop session: {0}", error.Message);
        }
        return new(null, null);
    }

    internal void Save(string? pairingStore)
    {
        if (pairingStore is null) return;
        var path = pairingStore + ".desktop.json";
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(pending, JsonSerializer.Serialize(this));
            File.Move(pending, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Loch could not save the desktop session: {0}", error.Message);
        }
        finally
        {
            try { if (File.Exists(pending)) File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Loch could not remove a desktop session staging file: {0}", error.Message);
            }
        }
    }
}
