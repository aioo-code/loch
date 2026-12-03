using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace LanDeviceBridge.Host;

public sealed record ChatSession(Guid Id, string Name);
public sealed record ChatDelivery(Guid Session, string Name, string Status, string? Turn = null, string? Reply = null, string? Error = null);
public sealed record ChatMessage(Guid Id, Guid Sender, string Name, string Text, string? PhotoType,
    DateTimeOffset At, ChatDelivery[] Deliveries)
{
    public ChatAttachment[] Attachments { get; init; } = [];
}

public sealed record ChatView(string Number, bool Ended, Guid Member, ChatSession[] Sessions, ChatMessage[] Messages, Guid[] Previous)
{
    public ChatAttachmentPolicy AttachmentPolicy => ChatFiles.Policy;
    public ChatMemberInfo[] Members { get; init; } = [];
}
public sealed record ChatOverview(string Number, bool Ended, ChatSession[] Sessions, ChatMemberInfo[] Members, ChatInviteInfo[] Invites);
public sealed record ChatMemberInfo(Guid Id, string Name);
public sealed record ChatInviteInfo(Guid Id, string Kind, DateTimeOffset Expires);
public sealed record ChatInvitation(string Number, string Kind, string Url, DateTimeOffset Expires)
{
    public Guid Id { get; init; }
}

public enum ChatSessionAvailability { Unknown, Offline, Ready, Busy, Waiting }

public sealed class ChannelChat : IAsyncDisposable
{
    public const int PhotoLimit = ChatFiles.MaxFileBytes;
    public const int DefaultChannelNumberLength = 8;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly string root;
    private readonly string index;
    private readonly Uri? endpoint;
    private readonly string origin;
    private readonly CancellationTokenSource stopping;
    private readonly Task worker;
    private readonly CollaborationChannels channels;
    private Room[] rooms;
    private int channelNumberLength;

    public bool CodexConfigured => endpoint is not null;

    internal ChannelChat(string pairingStore, Uri? endpoint, string origin, CancellationToken applicationStopping,
        CollaborationChannels channels, int channelNumberLength)
    {
        var path = Path.GetFullPath(pairingStore);
        root = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-channels");
        index = Path.Combine(root, "messages.json");
        this.endpoint = endpoint;
        this.origin = origin;
        this.channels = channels;
        SetChannelNumberLength(channelNumberLength);
        rooms = File.Exists(index) ? JsonSerializer.Deserialize<Room[]>(File.ReadAllText(index), Json)
            ?? throw new IOException("Loch 频道记录无法读取。") : [];
        var unknown = rooms.Select(room => room with { Messages = room.Messages.Select(message =>
            message with { Deliveries = message.Deliveries.Select(delivery => delivery.Status == "sending"
                ? delivery with { Status = "uncertain", Error = "Loch 重启前未能确认送达，请先在 Codex 核对。" }
                : delivery).ToArray() }).ToArray() }).ToArray();
        if (rooms.Any(room => room.Messages.Any(message => message.Deliveries.Any(delivery => delivery.Status == "sending"))))
            Save(unknown);
        stopping = CancellationTokenSource.CreateLinkedTokenSource(applicationStopping);
        worker = endpoint is null ? Task.CompletedTask : RunAsync(endpoint, stopping.Token);
    }

    public ChatOverview[] Overview()
    {
        lock (gate)
            return rooms.Select(room => new ChatOverview(room.Number, room.Ended, room.Sessions,
                room.Members.Select(x => new ChatMemberInfo(x.Id, x.Name)).ToArray(),
                room.Invites.Where(x => x.Expires > DateTimeOffset.UtcNow)
                    .Select(x => new ChatInviteInfo(x.Id, x.Kind, x.Expires)).ToArray())).ToArray();
    }

    public string Create()
    {
        lock (gate)
        {
            var number = AllocateChannelNumber();
            Save([.. rooms, NewRoom(number)]);
            return number;
        }
    }

    public void SetChannelNumberLength(int length)
    {
        if (length is < 1 or > DefaultChannelNumberLength)
            throw new ArgumentOutOfRangeException(nameof(length));
        lock (gate) channelNumberLength = length;
    }

    private string AllocateChannelNumber()
    {
        var limit = 10;
        for (var i = 1; i < channelNumberLength; i++) limit *= 10;
        var first = channelNumberLength == 1 ? 0 : limit / 10;
        var used = rooms.Select(room => room.Number).Concat(channels.ActiveNumbers())
            .Where(number => number.Length == channelNumberLength && number.All(char.IsAsciiDigit))
            .Select(number => int.Parse(number, CultureInfo.InvariantCulture))
            .Where(number => number >= first)
            .Distinct().Order().ToArray();
        var available = limit - first - used.Length;
        if (available == 0) throw new ChatProblem(409, "当前位数的频道号已用完，请在设置中增加新频道号位数。");

        // Pick a free position, then advance it past the occupied numbers.
        var candidate = first + RandomNumberGenerator.GetInt32(available);
        foreach (var occupied in used)
        {
            if (occupied > candidate) break;
            candidate++;
        }
        return candidate.ToString(CultureInfo.InvariantCulture);
    }

    public void OpenLocalChannel(string number)
    {
        var normalized = CollaborationChannels.NormalizeNumber(number)
            ?? throw new ChatProblem(400, "频道号须为 1 至 12 位数字。");
        lock (gate)
        {
            var existing = rooms.FirstOrDefault(room => room.Number == normalized);
            if (existing is { Ended: true }) throw new ChatProblem(409, "此频道已结束，请新建频道。");
            if (existing is null) Save([.. rooms, NewRoom(normalized)]);
        }
    }

    public async Task<string> JoinAsync(Guid thread, string? number, string? invite, string? name, bool move,
        CancellationToken cancellation)
    {
        var server = RequireCodex();
        using var ct = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        ct.CancelAfter(TimeSpan.FromSeconds(6));
        (string Status, bool Approval, string? Name) info;
        try
        {
            using var codex = new SharedCodex(server);
            await codex.ConnectAsync(ct.Token);
            info = await codex.ThreadAsync(thread, ct.Token);
        }
        catch (Exception error) when (error is CodexRpcError or IOException or WebSocketException or OperationCanceledException)
        {
            throw new ChatProblem(409, "Loch 无法在共享 App Server 找到当前会话。请用 Loch Codex 启动项打开该会话。");
        }
        if (info.Status is not ("idle" or "active"))
            throw new ChatProblem(409, "当前会话尚未在共享 App Server 中打开。");

        lock (gate)
        {
            var prior = rooms.FirstOrDefault(room => !room.Ended && room.Sessions.Any(session => session.Id == thread));
            if (invite is null && number is null && prior is not null) return prior.Number;
            Room? target;
            Invited? accepted = null;
            if (invite is not null)
                (target, accepted) = FindInvite(invite, "ai");
            else if (number is not null)
            {
                var normalized = CollaborationChannels.NormalizeNumber(number) ?? throw new ChatProblem(400, "频道号须为 1 至 12 位数字。");
                target = rooms.FirstOrDefault(room => room.Number == normalized) ?? NewRoom(normalized);
            }
            else target = NewRoom(AllocateChannelNumber());
            if (target.Ended) throw new ChatProblem(409, "频道已结束。");
            if (prior is not null && prior.Number != target.Number && !move)
                throw new ChatProblem(409, $"当前会话已在频道 {prior.Number}。请先确认切换。");
            var updated = target with
            {
                Sessions = target.Sessions.Any(x => x.Id == thread) ? target.Sessions :
                    [.. target.Sessions, new ChatSession(thread, BoundedName(string.IsNullOrWhiteSpace(name) ? info.Name : name, "Codex " + thread.ToString("N")[..6]))]
            };
            if (accepted is not null) updated = ConsumeInvite(updated, accepted);
            var next = rooms.Where(room => room.Number != updated.Number).ToList();
            if (prior is not null && prior.Number != target.Number)
                next = next.Select(room => room.Number == prior.Number ? WithoutSession(room, thread) : room).ToList();
            Save([.. next, updated]);
            return updated.Number;
        }
    }

    public void ClearArchive(string number)
    {
        lock (gate)
        {
            var room = FindRoom(number);
            if (!room.Ended || room.Messages.Any(message => message.Deliveries.Any(d => d.Status is "sending" or "running" or "approval")))
                throw new ChatProblem(409, "请在频道结束且所有投递收尾后清理。");
            // Codex turns may still refer to the original files.
            Save(rooms.Where(item => item.Number != number).ToArray());
        }
    }

    public ChatInvitation Invite(string number, string kind)
    {
        if (kind is not ("ni" or "ai")) throw new ChatProblem(400, "请选择 NI 或 AI 邀请。");
        if (kind == "ai") RequireCodex();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var entry = new Invited(Guid.NewGuid(), Digest(token), kind, DateTimeOffset.UtcNow.AddMinutes(15));
        lock (gate)
        {
            var room = Active(number);
            Replace(room with { Invites = [.. room.Invites.Where(x => x.Expires > DateTimeOffset.UtcNow), entry] });
        }
        return new(number, kind, $"{origin}/codex#invite={token}", entry.Expires) { Id = entry.Id };
    }

    public async Task<Dictionary<Guid, ChatSessionAvailability>> CheckSessionsAsync(ChatSession[] sessions,
        CancellationToken cancellation)
    {
        var result = new Dictionary<Guid, ChatSessionAvailability>();
        if (endpoint is null || sessions.Length == 0) return result;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var codex = new SharedCodex(endpoint);
            await codex.ConnectAsync(budget.Token).ConfigureAwait(false);
            foreach (var session in sessions)
            {
                try
                {
                    var status = await codex.ThreadAsync(session.Id, budget.Token).ConfigureAwait(false);
                    result[session.Id] = status.Status switch
                    {
                        "idle" => ChatSessionAvailability.Ready,
                        "active" when status.Approval => ChatSessionAvailability.Waiting,
                        "active" => ChatSessionAvailability.Busy,
                        _ => ChatSessionAvailability.Offline
                    };
                }
                catch (CodexRpcError) { result[session.Id] = ChatSessionAvailability.Offline; }
            }
        }
        catch (Exception error) when (error is CodexRpcError or IOException or WebSocketException or OperationCanceledException or
            JsonException or InvalidOperationException or KeyNotFoundException)
        {
            cancellation.ThrowIfCancellationRequested();
            Trace.TraceWarning("Loch Codex status check: {0}", error.GetType().Name);
        }
        return result;
    }

    public void Revoke(string number, Guid id)
    {
        lock (gate)
        {
            var room = Active(number);
            Replace(room with { Invites = room.Invites.Where(x => x.Id != id).ToArray() });
        }
    }

    public bool WasInviteRedeemed(string number, Guid id)
    {
        lock (gate)
            return rooms.FirstOrDefault(x => x.Number == number)?.InviteReceipts.Any(receipt => receipt.Id == id) == true;
    }

    public void Remove(string number, Guid id)
    {
        lock (gate)
        {
            var room = Active(number);
            Replace(WithoutSession(room with { Members = room.Members.Where(x => x.Id != id).ToArray() }, id));
        }
    }

    public void End(string number)
    {
        lock (gate)
        {
            var room = Active(number);
            Replace(room with
            {
                Ended = true, Invites = [],
                Messages = room.Messages.Select(message => message with { Deliveries = message.Deliveries.Select(d =>
                    d.Status == "queued" ? d with { Status = "undelivered", Error = "频道已结束。" } : d).ToArray() }).ToArray(),
            });
        }
    }

    internal void Leave(string number, string token, bool local)
    {
        lock (gate)
        {
            var room = Active(number);
            var member = Member(room, token, local);
            if (!local) Replace(room with { Members = room.Members.Where(x => x.Id != member.Id).ToArray() });
        }
    }

    internal string Redeem(string code, string token, string? name)
    {
        lock (gate)
        {
            var (room, invite) = FindInvite(code, "ni");
            var hash = Digest(token);
            var member = room.Members.FirstOrDefault(x => x.Token == hash) ??
                new MemberState(Guid.NewGuid(), hash, BoundedName(name, "现场"), []);
            Replace(ConsumeInvite(room with
            {
                Members = [.. room.Members.Where(x => x.Id != member.Id), member]
            }, invite));
            return room.Number;
        }
    }

    internal ChatOverview[] Rooms(string token, bool local)
    {
        var hash = Digest(token);
        lock (gate)
            return rooms.Where(room => local || (!room.Ended && room.Members.Any(member => member.Token == hash)))
                .Select(room => new ChatOverview(room.Number, room.Ended, CodexConfigured ? room.Sessions : [], [], [])).ToArray();
    }

    public ChatView View(string number, string token, bool local)
    {
        lock (gate)
        {
            var room = local ? FindRoom(number) : Active(number);
            var member = Member(room, token, local);
            return new(room.Number, room.Ended, member.Id, local || CodexConfigured ? room.Sessions : [], room.Messages, member.LastTargets)
            {
                Members = room.Members.Where(entry => entry.Id != Guid.Empty)
                    .Select(entry => new ChatMemberInfo(entry.Id, entry.Name)).ToArray()
            };
        }
    }

    public string? ReadPhoto(string number, Guid id, string token, bool local, out string? type)
    {
        lock (gate)
        {
            var room = local ? FindRoom(number) : Active(number);
            _ = Member(room, token, local);
            type = room.Messages.FirstOrDefault(message => message.Id == id)?.PhotoType;
            return type is null ? null : PhotoPath(number, id, type);
        }
    }

    public (string Path, string Name)? ReadAttachment(string number, Guid id, int index, string token, bool local)
    {
        lock (gate)
        {
            var room = local ? FindRoom(number) : Active(number);
            _ = Member(room, token, local);
            var files = room.Messages.FirstOrDefault(message => message.Id == id)?.Attachments;
            if (files is null || index < 0 || index >= files.Length) return null;
            var name = files[index].Name;
            return (AttachmentPath(number, id, index, name), name);
        }
    }

    public ChatMessage SubmitFromDesktop(string number, string localToken, Guid id, string text, string target, byte[]? photo,
        IReadOnlyList<ChatAttachmentUpload>? attachments = null) =>
        Submit(number, localToken, true, id, text.Trim(), target, photo, attachments ?? []);

    public void RetryFromDesktop(string number, string localToken, Guid message, Guid session) =>
        Retry(number, localToken, true, message, session);

    internal ChatMessage Submit(string number, string token, bool local, Guid id, string text, string? targetSpec,
        byte[]? photo, IReadOnlyList<ChatAttachmentUpload> attachments)
    {
        string? type = null;
        if (photo is { Length: > PhotoLimit }) throw new ChatProblem(413, "请选择小于 12 MB 的照片。");
        if (photo is not null) type = ImageType(photo) ?? throw new ChatProblem(400, "请选择 JPEG、PNG 或 WebP 照片。");
        var photoSize = photo?.Length ?? 0;
        ChatFiles.ValidateLimits(attachments.Count + (photo is null ? 0 : 1),
            attachments.Select(x => x.Content.Length).DefaultIfEmpty(photoSize).Max(),
            photoSize + attachments.Sum(x => (long)x.Content.Length));
        var files = attachments.Select(file => new ChatAttachment(ChatFiles.ValidateName(file.Name), file.Content.Length,
            Path.GetExtension(file.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp"
                ? ImageType(file.Content) : null)).ToArray();
        if (text.Length > 4000 || (text.Length == 0 && type is null && files.Length == 0))
            throw new ChatProblem(400, "请输入文字或添加附件。文字最多 4000 字。");
        lock (gate)
        {
            var room = Active(number);
            var member = Member(room, token, local);
            if (room.Messages.FirstOrDefault(x => x.Id == id) is { } previous)
            {
                if (previous.Sender != member.Id) throw new ChatProblem(409, "消息编号冲突。");
                return previous;
            }
            var targets = targetSpec == "channel" ? [] : CodexTargets(room, member, targetSpec);
            var message = new ChatMessage(id, member.Id, member.Name, text, type, DateTimeOffset.UtcNow,
                targets.Select(s => new ChatDelivery(s.Id, s.Name, "queued")).ToArray()) { Attachments = files };
            var saved = new List<string>();
            try
            {
                if (type is not null) WriteFile(PhotoPath(number, id, type), photo!, saved);
                for (var i = 0; i < files.Length; i++)
                    WriteFile(AttachmentPath(number, id, i, files[i].Name), attachments[i].Content, saved);
                Replace(room with
                {
                    Members = [.. room.Members.Where(x => x.Id != member.Id),
                        targets.Length == 0 ? member : member with { LastTargets = targets.Select(x => x.Id).ToArray() }],
                    Messages = [.. room.Messages, message]
                });
            }
            catch
            {
                foreach (var path in saved)
                {
                    try { File.Delete(path); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { Trace.TraceWarning("Loch could not remove an incomplete chat attachment: {0}", error.Message); }
                }
                throw;
            }
            return message;
        }
    }

    internal void Retry(string number, string token, bool local, Guid messageId, Guid sessionId)
    {
        lock (gate)
        {
            var room = Active(number);
            var member = Member(room, token, local);
            var message = room.Messages.FirstOrDefault(x => x.Id == messageId) ?? throw new ChatProblem(404, "消息不存在。");
            if (!local && message.Sender != member.Id) throw new ChatProblem(403, "请由发送者重试。");
            var delivery = message.Deliveries.FirstOrDefault(x => x.Session == sessionId);
            if (delivery is not { Status: "undelivered" } || !room.Sessions.Any(x => x.Id == sessionId))
                throw new ChatProblem(409, "此投递无法重试。");
            RequireCodex();
            Update(number, messageId, delivery with { Status = "queued", Error = null });
        }
    }

    private Uri RequireCodex() => endpoint ?? throw new ChatProblem(409, "当前服务未启用 Codex 接入。请通过「Loch - Codex」启动。");

    private ChatSession[] CodexTargets(Room room, MemberState member, string? targetSpec)
    {
        RequireCodex();
        return Targets(room, member, targetSpec);
    }

    private async Task RunAsync(Uri server, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(650));
        var active = new Dictionary<Guid, Task>();
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                foreach (var session in active.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray())
                {
                    await active[session];
                    active.Remove(session);
                }
                (string Number, ChatMessage Message, ChatDelivery Delivery)[] jobs;
                lock (gate)
                    jobs = rooms.SelectMany(room => room.Messages.SelectMany(message => message.Deliveries.Where(d =>
                        d.Status is "queued" or "running" or "approval").Select(d => (room.Number, Message: message, Delivery: d))))
                        .OrderBy(job => job.Delivery.Turn is null).ThenBy(job => job.Message.At).ToArray();
                foreach (var job in jobs)
                    if (!active.ContainsKey(job.Delivery.Session))
                        active.Add(job.Delivery.Session, Task.Run(() => ProcessAsync(server, job.Number, job.Message, job.Delivery, ct)));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await Task.WhenAll(active.Values); }
    }

    private async Task ProcessAsync(Uri server, string number, ChatMessage message, ChatDelivery delivery, CancellationToken ct)
    {
        var starting = false;
        try
        {
            using var codex = new SharedCodex(server);
            using (var connect = Budget(ct))
                await codex.ConnectAsync(connect.Token);

            if (delivery.Turn is null)
            {
                using (var budget = Budget(ct))
                {
                    var status = await codex.ThreadAsync(delivery.Session, budget.Token);
                    if (status.Status == "active") return;
                    if (status.Status != "idle")
                    {
                        Update(number, message.Id, delivery with { Status = "undelivered", Error = "目标会话离线，请在 Windows 打开后重试。" });
                        return;
                    }
                    lock (gate)
                    {
                        var room = FindRoom(number);
                        if (room.Ended || !room.Sessions.Any(x => x.Id == delivery.Session) ||
                            room.Messages.First(x => x.Id == message.Id).Deliveries.First(d => d.Session == delivery.Session).Status != "queued")
                            return;
                        Update(number, message.Id, delivery with { Status = "sending" });
                        starting = true;
                    }
                    var images = new List<string>();
                    var paths = new List<string>();
                    if (message.PhotoType is { } photoType) images.Add(PhotoPath(number, message.Id, photoType));
                    for (var i = 0; i < message.Attachments.Length; i++)
                    {
                        var file = message.Attachments[i];
                        (file.ImageType is null ? paths : images).Add(AttachmentPath(number, message.Id, i, file.Name));
                    }
                    var text = paths.Count == 0 ? message.Text :
                        (message.Text.Length == 0 ? "" : message.Text + "\n\n") + "频道附件（本机路径）\n" + string.Join('\n', paths);
                    var turn = await codex.StartAsync(delivery.Session, text, images, budget.Token);
                    delivery = delivery with { Status = "running", Turn = turn };
                    Update(number, message.Id, delivery);
                    starting = false;
                }
            }
            using var read = Budget(ct);
            var result = await codex.TurnAsync(delivery.Session, delivery.Turn!, read.Token);
            if (result.Status == "completed")
                Update(number, message.Id, delivery with { Status = "completed", Reply = result.Reply });
            else if (result.Status is "failed" or "interrupted")
                Update(number, message.Id, delivery with { Status = "failed", Error = "Codex 本轮未完成。" });
            else
            {
                var thread = await codex.ThreadAsync(delivery.Session, read.Token);
                var status = thread.Approval ? "approval" : "running";
                if (status != delivery.Status) Update(number, message.Id, delivery with { Status = status });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (CodexRpcError error) when (starting && error.Message.Contains("active turn", StringComparison.OrdinalIgnoreCase))
        {
            Update(number, message.Id, delivery with { Status = "queued" });
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Loch Codex delivery {0}: {1}", message.Id, error.GetType().Name);
            if (delivery.Turn is null)
            {
                Update(number, message.Id, delivery with
                {
                    Status = starting && error is not CodexRpcError ? "uncertain" : "undelivered",
                    Error = starting && error is not CodexRpcError ? "送达结果未知，请先在 Codex 核对。" : "目标暂不可达，请在 Windows 核对后重试。"
                });
            }
        }
    }

    private void Update(string number, Guid id, ChatDelivery delivery)
    {
        lock (gate)
        {
            var room = FindRoom(number);
            var message = room.Messages.First(x => x.Id == id);
            var previous = message.Deliveries.First(x => x.Session == delivery.Session);
            if (previous == delivery || (previous.Status == "undelivered" && delivery.Status != "queued")) return;
            Replace(room with { Messages = room.Messages.Select(item => item.Id == id
                ? item with { Deliveries = item.Deliveries.Select(x => x.Session == delivery.Session ? delivery : x).ToArray() }
                : item).ToArray() });
        }
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(8));
        return linked;
    }

    private static ChatSession[] Targets(Room room, MemberState member, string? request)
    {
        if (request == "all" && room.Sessions.Length > 0) return room.Sessions;
        if (request is null or "" or "last")
        {
            if (member.LastTargets.Length == 0 && room.Sessions.Length == 1) return room.Sessions;
            var last = member.LastTargets.Select(id => room.Sessions.FirstOrDefault(session => session.Id == id)).ToArray();
            if (last.Length > 0 && last.All(x => x is not null)) return last.OfType<ChatSession>().ToArray();
        }
        else if (Guid.TryParse(request, out var id) && room.Sessions.FirstOrDefault(x => x.Id == id) is { } one)
            return [one];
        throw new ChatProblem(400, "请选择要发送的会话。");
    }

    private (Room Room, Invited Invite) FindInvite(string token, string role)
    {
        if (token.Length != 48 || !token.All(char.IsAsciiHexDigit)) throw new ChatProblem(404, "邀请无效或已过期。");
        var hash = Digest(token);
        foreach (var room in rooms.Where(x => !x.Ended))
            if (room.Invites.FirstOrDefault(x => x.Kind == role && x.Digest == hash && x.Expires > DateTimeOffset.UtcNow) is { } invite)
                return (room, invite);
        throw new ChatProblem(404, "邀请无效、已使用或已过期。");
    }

    private static Room ConsumeInvite(Room room, Invited invite) => room with
    {
        Invites = room.Invites.Where(x => x.Id != invite.Id).ToArray(),
        InviteReceipts = [.. room.InviteReceipts.Where(x => x.Expires > DateTimeOffset.UtcNow),
            new InviteReceipt(invite.Id, invite.Expires)]
    };

    private static MemberState Member(Room room, string key, bool local)
    {
        var hash = Digest(key);
        return room.Members.FirstOrDefault(x => x.Token == hash) ?? (local
            ? new MemberState(Guid.Empty, hash, "本机管理台", [])
            : throw new ChatProblem(403, "请先使用 NI 邀请加入频道。"));
    }

    private Room FindRoom(string number) =>
        rooms.FirstOrDefault(x => x.Number == number) ?? throw new ChatProblem(404, "找不到频道。");

    private Room Active(string number) => FindRoom(number) is { Ended: false } room
        ? room : throw new ChatProblem(409, "频道已结束。");

    private static Room NewRoom(string number) => new(number, false, [], [], [], []);

    private static Room WithoutSession(Room room, Guid thread) => room with
    {
        Sessions = room.Sessions.Where(x => x.Id != thread).ToArray(),
        Messages = room.Messages.Select(message => message with { Deliveries = message.Deliveries.Select(d =>
            d.Session == thread && d.Status == "queued" ? d with { Status = "undelivered", Error = "该会话已离开频道。" } : d).ToArray() }).ToArray()
    };

    private void Replace(Room item) => Save([.. rooms.Where(x => x.Number != item.Number), item]);

    private void Save(Room[] next)
    {
        Directory.CreateDirectory(root);
        var temporary = index + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
        File.Move(temporary, index, overwrite: true);
        rooms = next;
    }

    private string PhotoPath(string number, Guid id, string type) =>
        Path.Combine(root, number, id.ToString("N") + "." + type["image/".Length..]);

    private string AttachmentPath(string number, Guid id, int index, string name) =>
        Path.Combine(root, number, id.ToString("N"), index.ToString(CultureInfo.InvariantCulture), ChatFiles.ValidateName(name));

    private static void WriteFile(string path, byte[] content, List<string> saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        saved.Add(path);
        File.WriteAllBytes(path, content);
    }

    private static string? ImageType(ReadOnlySpan<byte> photo)
    {
        if (photo.Length < 12) return null;
        if (photo.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (photo.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "image/png";
        return photo[..4].SequenceEqual("RIFF"u8) && photo[8..12].SequenceEqual("WEBP"u8) ? "image/webp" : null;
    }

    private static string BoundedName(string? value, string fallback) =>
        value?.Trim() is { Length: > 0 and <= 48 } name && !name.Any(char.IsControl) ? name : fallback;

    private static string Digest(string token) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        try { await worker; }
        finally { stopping.Dispose(); }
    }

    private sealed record Invited(Guid Id, string Digest, string Kind, DateTimeOffset Expires);
    private sealed record InviteReceipt(Guid Id, DateTimeOffset Expires);
    private sealed record MemberState(Guid Id, string Token, string Name, Guid[] LastTargets);
    private sealed record Room(string Number, bool Ended, ChatSession[] Sessions, MemberState[] Members, Invited[] Invites, ChatMessage[] Messages)
    {
        public InviteReceipt[] InviteReceipts { get; init; } = [];
    }
}

internal sealed class ChatProblem(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
