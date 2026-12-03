using Microsoft.AspNetCore.Http.Features;

namespace LanDeviceBridge.Host;

internal static class ChannelChatEndpoints
{
    public static void Map(WebApplication app, ChannelChat chat, BridgeOptions options)
    {
        var local = app.MapGroup("/local/v1/chat");
        local.MapGet("/channels", () => chat.Overview());
        local.MapPost("/channels", () => Respond(() => Results.Json(new { number = chat.Create() })));
        local.MapPost("/sessions", async (Join input, CancellationToken ct) =>
            await RespondAsync(async () => Results.Json(new
            {
                number = await chat.JoinAsync(input.Thread, input.Number, input.Invite, input.Name, input.Switch, ct)
            }))).AddEndpointFilter((context, next) => context.GetArgument<Join>(0).Thread == Guid.Empty
                ? ValueTask.FromResult<object?>(Results.BadRequest(new { error = "缺少当前 Codex 会话 ID。" })) : next(context));
        local.MapPost("/channels/{number}/invites", (string number, Kind request) =>
            Respond(() => Results.Json(chat.Invite(number, request.Role))));
        local.MapDelete("/channels/{number}/invites/{id:guid}", (string number, Guid id) =>
            Respond(() => { chat.Revoke(number, id); return Results.NoContent(); }));
        local.MapDelete("/channels/{number}/members/{id:guid}", (string number, Guid id) =>
            Respond(() => { chat.Remove(number, id); return Results.NoContent(); }));
        local.MapPost("/channels/{number}/end", (string number) =>
            Respond(() => { chat.End(number); return Results.NoContent(); }));
        MapMessages(local, chat, options, true);
        var phone = app.MapGroup("/device/v1/chat");
        phone.MapPost("/invites/redeem", (HttpContext context, Redeem entry) => Respond(() =>
            Results.Json(new { number = chat.Redeem(entry.Invite, BrowserKey(context, options), entry.Name) })));
        phone.MapGet("/channels", (HttpContext context) => Respond(() =>
            Results.Json(chat.Rooms(BrowserKey(context, options), false))));
        phone.MapPost("/channels/{number}/leave", (HttpContext context, string number) => Respond(() =>
        {
            chat.Leave(number, BrowserKey(context, options), false);
            return Results.NoContent();
        }));
        MapMessages(phone, chat, options, false);
    }

    private static void MapMessages(RouteGroupBuilder routes, ChannelChat chat, BridgeOptions options, bool local)
    {
        string Key(HttpContext context) => local ? options.LocalToken : BrowserKey(context, options);
        routes.MapGet("/channels/{number}/messages", (HttpContext context, string number) => Respond(() =>
            Results.Json(chat.View(number, Key(context), local))));
        routes.MapGet("/channels/{number}/messages/{id:guid}/photo", (HttpContext context, string number, Guid id) =>
            Respond(() => chat.ReadPhoto(number, id, Key(context), local, out var type) is { } path && File.Exists(path)
                ? Results.File(path, type!) : Results.NotFound()));
        routes.MapGet("/channels/{number}/messages/{id:guid}/attachments/{index:int}",
            (HttpContext context, string number, Guid id, int index) => Respond(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return chat.ReadAttachment(number, id, index, Key(context), local) is { } file && File.Exists(file.Path)
                    ? Results.File(file.Path, "application/octet-stream", fileDownloadName: file.Name)
                    : Results.NotFound();
            }));
        routes.MapPost("/channels/{number}/messages/{id:guid}/retry/{session:guid}",
            (HttpContext context, string number, Guid id, Guid session) => Respond(() =>
            {
                chat.Retry(number, Key(context), local, id, session);
                return Results.NoContent();
            }));
        routes.MapPost("/channels/{number}/messages", async (HttpContext context, string number) =>
            await RespondAsync(async () =>
            {
                var key = Key(context);
                _ = chat.View(number, key, local);
                if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "消息需要表单格式。" });
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = ChatFiles.MaxTotalBytes + 256 * 1024;
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                var photos = form.Files.GetFiles("photo");
                var uploads = form.Files.GetFiles("files");
                if (!Guid.TryParse(form["id"], out var id) || id == Guid.Empty || photos.Count > 1 ||
                    form.Files.Count != photos.Count + uploads.Count)
                    return Results.BadRequest(new { error = "消息格式不正确。" });
                ChatFiles.ValidateLimits(form.Files.Count, form.Files.Select(file => file.Length).DefaultIfEmpty().Max(),
                    form.Files.Sum(file => file.Length));
                foreach (var upload in uploads) ChatFiles.ValidateName(upload.FileName);
                var photo = photos.SingleOrDefault();
                if (photo is { Length: < 12 or > ChannelChat.PhotoLimit })
                    return Results.BadRequest(new { error = "请选择小于 12 MB 的照片。" });
                var bytes = photo is null ? null : await ReadUploadAsync(photo, context.RequestAborted);
                var attachments = new List<ChatAttachmentUpload>();
                foreach (var upload in uploads)
                    attachments.Add(new(upload.FileName, await ReadUploadAsync(upload, context.RequestAborted)));
                var message = chat.Submit(number, key, local, id, form["text"].ToString().Trim(),
                    form["target"].FirstOrDefault(), bytes, attachments);
                return Results.Json(message, statusCode: 202);
            }));
    }

    private static async Task<byte[]> ReadUploadAsync(IFormFile file, CancellationToken ct)
    {
        var bytes = new byte[(int)file.Length];
        await using var source = file.OpenReadStream();
        await source.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static string BrowserKey(HttpContext context, BridgeOptions options)
    {
        var origin = context.Request.Headers.Origin.ToString();
        var header = context.Request.Headers.Authorization.ToString();
        if (context.Connection.RemoteIpAddress is not { } ip || !BridgeOptions.IsLanAddress(ip) ||
            (origin.Length > 0 && origin != options.LanOrigin && origin != options.AdditionalWebOrigin) ||
            header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.Ordinal) ||
            !header[7..].All(char.IsAsciiHexDigit))
            throw new ChatProblem(403, "请从 Loch 频道页面加入。");
        return header[7..].ToLowerInvariant();
    }

    private static IResult Respond(Func<IResult> operation)
    {
        try { return operation(); }
        catch (ChatProblem error) { return Results.Json(new { error = error.Message }, statusCode: error.Status); }
    }

    private static async Task<IResult> RespondAsync(Func<Task<IResult>> operation)
    {
        try { return await operation(); }
        catch (ChatProblem error) { return Results.Json(new { error = error.Message }, statusCode: error.Status); }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        { return Results.Json(new { error = "附件合计不能超过 24 MB。" }, statusCode: 413); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "消息或附件格式不正确。" }); }
    }

    private sealed record Kind(string Role);
    private sealed record Redeem(string Invite, string? Name);
    private sealed record Join(Guid Thread, string? Number, string? Invite, string? Name, bool Switch);
}
