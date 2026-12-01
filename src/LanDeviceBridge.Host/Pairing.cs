using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace LanDeviceBridge.Host;

public sealed record Invitation(string Code, DateTimeOffset Expires);
public sealed record PairRequest(string? Code, string? Name);
public sealed record PairGrant(Guid DeviceId, string Token);
public enum CameraQuality { Standard, Low, High }
public sealed record DeviceStatus(Guid Id, string Name, bool Online, CameraQuality Quality = CameraQuality.Standard);
public enum MediaKind { Camera, Voice, Sound }
public enum MediaState { Idle, Failed, ActionRequired, Starting, Active }
public readonly record struct MediaStatus(bool Available, MediaState State);
public readonly record struct DeviceMediaChange(Guid Device, Guid Connection, MediaKind Kind, MediaState State, bool? Requested);
internal sealed record DevicePreferences(CameraQuality Quality, bool SoundAllowed);
internal sealed record MediaInstruction(MediaKind Kind, bool Enabled, bool Failed = false);

public sealed class Pairing : IDisposable
{
    private const int MaxIncorrectCodes = 8;
    private readonly object gate = new();
    private readonly Dictionary<string, Device> devices = new(StringComparer.Ordinal);
    private readonly PairingStore? store;
    private Invitation? invitation;
    private int incorrectCodes;

    public Pairing(string? storePath = null)
    {
        if (storePath is null) return;
        store = new PairingStore(storePath);
        try
        {
            var ids = new HashSet<Guid>();
            foreach (var saved in store.Load())
            {
                if (saved is null || !IsToken(saved.TokenHash) || saved.Id == Guid.Empty ||
                    !IsName(saved.Name) || !Enum.IsDefined(saved.Quality) || !ids.Add(saved.Id) ||
                    !devices.TryAdd(saved.TokenHash, new Device(saved.Id, saved.Name, saved.Quality)))
                    throw new InvalidDataException("配对记录格式不正确。");
            }
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public Invitation Invite()
    {
        lock (gate)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            incorrectCodes = 0;
            invitation = new Invitation(code, DateTimeOffset.UtcNow.AddMinutes(3));
            return invitation;
        }
    }

    public bool IsActive(Invitation candidate)
    {
        lock (gate)
            return ReferenceEquals(invitation, candidate) && candidate.Expires > DateTimeOffset.UtcNow &&
                incorrectCodes < MaxIncorrectCodes;
    }

    public bool IsAwaitingRegeneration(Invitation candidate)
    {
        lock (gate)
            return ReferenceEquals(invitation, candidate) && incorrectCodes >= MaxIncorrectCodes;
    }

    public PairGrant? Redeem(PairRequest request)
    {
        var name = request.Name?.Trim();
        if (name is null || !IsName(name) || request.Code is not { Length: 6 } code || !code.All(char.IsAsciiDigit))
            return null;

        lock (gate)
        {
            if (invitation is null || invitation.Expires <= DateTimeOffset.UtcNow || incorrectCodes >= MaxIncorrectCodes)
                return null;
            if (!string.Equals(invitation.Code, code, StringComparison.Ordinal))
            {
                incorrectCodes++;
                return null;
            }

            var token = NewToken();
            var key = TokenHash(token);
            var device = new Device(Guid.NewGuid(), name);
            store?.Save([.. SavedRecords(), device.Save(key)]);
            devices.Add(key, device);
            invitation = null;
            return new PairGrant(device.Id, token);
        }
    }

    internal DeviceSession? Connect(string token)
    {
        if (!IsToken(token)) return null;
        lock (gate)
        {
            if (!devices.TryGetValue(TokenHash(token), out var device))
                return null;

            var session = new DeviceSession(device.Id, device.Preferences);
            device.Sessions.Add(session);
            return session;
        }
    }

    internal bool Disconnect(string token, DeviceSession session)
    {
        session.Disconnected.TrySetResult(false);
        lock (gate)
        {
            if (devices.TryGetValue(TokenHash(token), out var device))
            {
                device.Sessions.Remove(session);
                return device.Sessions.Count == 0;
            }
            return true;
        }
    }

    internal DeviceSession? FindSession(string token, Guid connection)
    {
        if (!IsToken(token)) return null;
        lock (gate)
        {
            return devices.TryGetValue(TokenHash(token), out var device)
                ? device.Sessions.FirstOrDefault(session => session.ConnectionId == connection &&
                    !session.Disconnected.Task.IsCompleted)
                : null;
        }
    }

    internal bool ContainsToken(string token)
    {
        if (!IsToken(token)) return false;
        lock (gate)
            return devices.ContainsKey(TokenHash(token));
    }

    public void DisconnectDevice(Guid id)
    {
        lock (gate)
        {
            var device = devices.Values.FirstOrDefault(item => item.Id == id);
            if (device is null)
                return;

            DisconnectSessions(device);
        }
    }

    internal Guid? Remove(string token)
    {
        if (!IsToken(token)) return null;
        lock (gate)
            return RemoveHash(TokenHash(token));
    }

    internal bool RemoveDevice(Guid id)
    {
        lock (gate)
        {
            var pair = devices.FirstOrDefault(item => item.Value.Id == id);
            return pair.Key is not null && RemoveHash(pair.Key) is not null;
        }
    }

    private Guid? RemoveHash(string key)
    {
        if (!devices.TryGetValue(key, out var device)) return null;
        store?.Save(SavedRecords().Where(item => item.Id != device.Id).ToArray());
        devices.Remove(key);
        DisconnectSessions(device, removed: true);
        return device.Id;
    }

    private static void DisconnectSessions(Device device, bool removed = false)
    {
        foreach (var session in device.Sessions)
            session.Disconnected.TrySetResult(removed);
        device.Sessions.Clear();
    }

    public void SetCameraQuality(Guid id, CameraQuality quality)
    {
        if (!Enum.IsDefined(quality))
            throw new ArgumentOutOfRangeException(nameof(quality));

        lock (gate)
        {
            var device = devices.Values.FirstOrDefault(item => item.Id == id);
            if (device is null || device.Preferences.Quality == quality)
                return;

            store?.Save(SavedRecords().Select(item => item.Id == id ? item with { Quality = quality } : item).ToArray());
            device.Update(device.Preferences with { Quality = quality });
        }
    }

    internal void RefreshSoundPermission(Guid id, Func<Guid, bool> isAllowed)
    {
        lock (gate)
        {
            var device = devices.Values.FirstOrDefault(item => item.Id == id);
            if (device is null)
                return;

            var allowed = isAllowed(id);
            if (device.Preferences.SoundAllowed != allowed)
                device.Update(device.Preferences with { SoundAllowed = allowed });
        }
    }

    internal bool UpdateMedia(DeviceSession session, MediaKind? kind, MediaState state)
    {
        lock (gate)
        {
            if (session.Disconnected.Task.IsCompleted) return false;
            if (kind is null)
            {
                session.ControlsMedia = true;
                return true;
            }
            if (!session.ControlsMedia) return false;
            session.MediaStates[(int)kind.Value] = state;
            return true;
        }
    }

    internal MediaStatus GetMediaStatus(Guid id, MediaKind kind)
    {
        lock (gate)
        {
            var sessions = devices.Values.FirstOrDefault(item => item.Id == id)?.Sessions;
            if (sessions is null) return default;
            var state = MediaState.Idle;
            var available = false;
            foreach (var session in sessions)
            {
                if (!session.ControlsMedia || session.Disconnected.Task.IsCompleted) continue;
                available = true;
                state = (MediaState)Math.Max((int)state, (int)session.MediaStates[(int)kind]);
            }
            return new(available, state);
        }
    }

    internal bool SendMediaInstruction(Guid id, MediaInstruction instruction, Guid? connection = null)
    {
        lock (gate)
        {
            var sessions = devices.Values.FirstOrDefault(item => item.Id == id)?.Sessions;
            if (sessions is null) return false;
            var sent = false;
            for (var index = sessions.Count - 1; index >= 0; index--)
            {
                var session = sessions[index];
                if (!session.ControlsMedia || session.Disconnected.Task.IsCompleted ||
                    (connection is not null && session.ConnectionId != connection)) continue;
                if (!session.MediaCommands.Writer.TryWrite(instruction)) continue;
                ref var state = ref session.MediaStates[(int)instruction.Kind];
                if (!instruction.Enabled || state != MediaState.Active)
                    state = instruction.Failed ? MediaState.Failed : instruction.Enabled ? MediaState.Starting : MediaState.Idle;
                sent = true;
                if (instruction.Enabled || connection is not null) break;
            }
            return sent;
        }
    }

    internal bool IsMediaSessionActive(Guid id, Guid connection)
    {
        lock (gate)
            return devices.Values.FirstOrDefault(item => item.Id == id)?.Sessions.Any(session =>
                session.ConnectionId == connection && session.ControlsMedia && !session.Disconnected.Task.IsCompleted) == true;
    }

    public DeviceStatus[] Snapshot()
    {
        lock (gate)
            return devices.Values.Select(device => device.Status).ToArray();
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static bool IsToken(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);
    private static bool IsName(string? name) => name is { Length: >= 1 and <= 48 } && !name.Any(char.IsControl);
    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    private IEnumerable<SavedPairing> SavedRecords() => devices.Select(item => item.Value.Save(item.Key));
    public void Dispose() => store?.Dispose();

    private sealed class Device(Guid id, string name, CameraQuality quality = CameraQuality.Standard)
    {
        public Guid Id { get; } = id;
        public DevicePreferences Preferences { get; private set; } = new(quality, false);
        public List<DeviceSession> Sessions { get; } = [];
        public DeviceStatus Status => new(Id, name, Sessions.Count > 0, Preferences.Quality);
        public SavedPairing Save(string key) => new(key, Id, name, Preferences.Quality);

        public void Update(DevicePreferences preferences)
        {
            Preferences = preferences;
            foreach (var session in Sessions)
                session.Changes.Writer.TryWrite(preferences);
        }
    }
}

internal sealed class DeviceSession(Guid id, DevicePreferences initialPreferences)
{
    internal Guid Id { get; } = id;
    internal Guid ConnectionId { get; } = Guid.NewGuid();
    internal DevicePreferences InitialPreferences { get; } = initialPreferences;
    internal TaskCompletionSource<bool> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool ControlsMedia { get; set; }
    internal MediaState[] MediaStates { get; } = new MediaState[3];
    internal Channel<MediaInstruction> MediaCommands { get; } = Channel.CreateBounded<MediaInstruction>(8);
    internal Channel<DevicePreferences> Changes { get; } = Channel.CreateBounded<DevicePreferences>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
}
