namespace LanDeviceBridge.Host;

public sealed record ChannelCameraStatus(Guid Id, string Name, bool VideoActive, bool CallAvailable = false);

internal sealed record ChannelMember(Guid Id, string Number, string Name);

public sealed class CollaborationChannels
{
    private const int MemberLimit = 128;
    private readonly object gate = new();
    private readonly Dictionary<Guid, ChannelMember> members = [];

    public static string? NormalizeNumber(string? input) =>
        input?.Trim() is { Length: >= 1 and <= 12 } number && number.All(char.IsAsciiDigit) ? number : null;

    internal ChannelMember? Join(string? number, string? name)
    {
        number = NormalizeNumber(number);
        name = name?.Trim();
        if (number is null || name is not { Length: >= 1 and <= 48 } || name.Any(char.IsControl))
            return null;

        lock (gate)
        {
            if (members.Count >= MemberLimit) return null;
            var member = new ChannelMember(Guid.NewGuid(), number, name);
            members.Add(member.Id, member);
            return member;
        }
    }

    internal void Leave(ChannelMember member)
    {
        lock (gate)
            members.Remove(member.Id);
    }

    internal ChannelMember[] Snapshot(string number)
    {
        lock (gate)
            return members.Values.Where(member => member.Number == number).ToArray();
    }

    internal string[] ActiveNumbers()
    {
        lock (gate)
            return members.Values.Select(member => member.Number).Distinct().ToArray();
    }

    internal bool Contains(string number, Guid device)
    {
        lock (gate)
            return members.TryGetValue(device, out var member) && member.Number == number;
    }
}
