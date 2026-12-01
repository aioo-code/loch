using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;

namespace LanDeviceBridge.Host;

public sealed class BridgeHost : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly PhysicalFileProvider assets;
    private readonly X509Certificate2 certificate;
    private readonly VideoSessions videoSessions = new();
    private readonly VideoDiagnostics videoDiagnostics;
    public Pairing Devices { get; }
    public AudioChannels Audio { get; } = new();
    public event Action<DeviceMediaChange>? MediaChanged;

    private BridgeHost(WebApplication app, PhysicalFileProvider assets, X509Certificate2 certificate, string? pairingStore)
    {
        this.app = app;
        this.assets = assets;
        this.certificate = certificate;
        Devices = new Pairing(pairingStore);
        videoDiagnostics = new VideoDiagnostics(videoSessions);
        Audio.SoundPermissionChanged += device => Devices.RefreshSoundPermission(device, Audio.IsSoundAllowed);
    }

    public static async Task<BridgeHost> StartAsync(BridgeOptions options)
    {
        if (!BridgeOptions.IsLanAddress(options.Address) || options.LanPort == options.LocalPort ||
            options.LanPort is < 1 or > 65535 || options.LocalPort is < 1 or > 65535 ||
            options.LocalToken.Length < 32)
            throw new ArgumentException("Configure a specific IPv4 address, distinct ports and a strong local token.");

        if (!File.Exists(Path.Combine(options.WebRoot, "index.html")))
            throw new FileNotFoundException("PWA build is missing.", options.WebRoot);

        if (options.AdditionalWebOrigin is { } origin &&
            (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
             !string.Equals(uri.GetLeftPart(UriPartial.Authority), origin, StringComparison.Ordinal) ||
             !IPAddress.TryParse(uri.Host, out var webAddress) || !BridgeOptions.IsLanAddress(webAddress)))
            throw new ArgumentException("BRIDGE_WEB_ORIGIN must be an HTTPS origin without a path.");

        var cert = X509CertificateLoader.LoadPkcs12FromFile(options.Certificate,
            options.CertificatePassword, X509KeyStorageFlags.UserKeySet);
        var assets = new PhysicalFileProvider(options.WebRoot);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = 8 * 1024;
            server.Listen(options.Address, options.LanPort, endpoint => endpoint.UseHttps(cert));
            server.Listen(IPAddress.Loopback, options.LocalPort);
        });

        var app = builder.Build();
        BridgeHost? host = null;
        try
        {
            host = new BridgeHost(app, assets, cert, options.PairingStore);
            host.Configure(options);
            await app.StartAsync();
            host.videoDiagnostics.Start();
            return host;
        }
        catch
        {
            if (host is not null)
                await host.DisposeAsync();
            else
            {
                await app.DisposeAsync();
                assets.Dispose();
                cert.Dispose();
            }
            throw;
        }
    }

    public Task WaitForShutdownAsync() => app.WaitForShutdownAsync();

    public bool HasVideoSource(Guid deviceId) => videoSessions.HasSource(deviceId);
    public MediaStatus GetMediaStatus(Guid device, MediaKind kind) =>
        kind == MediaKind.Camera && !NativeRtc.IsAvailable ? default : Devices.GetMediaStatus(device, kind);
    public bool ControlMedia(Guid device, MediaKind kind, bool enabled) =>
        Devices.SendMediaInstruction(device, new(kind, enabled));
    public void ReportMediaFailure(DeviceMediaChange request) =>
        Devices.SendMediaInstruction(request.Device, new(request.Kind, false, true), request.Connection);
    public bool IsMediaSessionActive(DeviceMediaChange request) =>
        Devices.IsMediaSessionActive(request.Device, request.Connection);

    public void DisconnectDevice(Guid deviceId)
    {
        Audio.SetSoundAllowed(deviceId, false);
        Devices.DisconnectDevice(deviceId);
    }

    public void RemoveDevice(Guid deviceId)
    {
        if (Devices.RemoveDevice(deviceId))
            Audio.SetSoundAllowed(deviceId, false);
    }

    public void RequestVideoKeyframe(Guid deviceId) => videoSessions.RequestKeyframe(deviceId);

    public void ReportVideoPreview(Guid deviceId, double framesPerSecond, double bitsPerSecond) =>
        videoSessions.ReportPreview(deviceId, framesPerSecond, bitsPerSecond);

    public void ReportVideoDecodeError(Guid deviceId) => videoSessions.ReportDecodeError(deviceId);

    public IAsyncEnumerable<byte[]> ReadVideoFramesAsync(Guid deviceId, CancellationToken cancellation) =>
        videoSessions.ReadFramesAsync(deviceId, cancellation);

    private void Configure(BridgeOptions options)
    {
        app.Use(async (context, next) =>
        {
            var local = context.Connection.LocalPort == options.LocalPort;
            var isLocalApi = context.Request.Path.StartsWithSegments("/local");
            if (local != isLocalApi)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (local && !TokenMatches(context.Request.Headers.Authorization, options.LocalToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });

        app.UseWebSockets();
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = assets });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = assets,
            ContentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider()
            {
                Mappings = { [".webmanifest"] = "application/manifest+json" }
            }
        });

        app.MapGet("/local/v1/devices", () => Results.Json(Devices.Snapshot().Select(device => new
        {
            device.Id,
            device.Name,
            device.Online,
            videoActive = videoSessions.HasSource(device.Id),
            voiceActive = Audio.HasVoice(device.Id),
            soundEnabled = Audio.IsSoundAllowed(device.Id),
            soundListeners = Audio.SoundListeners(device.Id),
            soundSignal = Audio.SoundSignal(device.Id),
            soundDiagnostics = Audio.GetSoundDiagnostics(device.Id),
        })));
        app.MapPost("/local/v1/invitation", () => Results.Json(Devices.Invite()));
        app.MapMethods("/local/v1/devices/{deviceId:guid}/video", ["GET", "CONNECT"],
            (HttpContext context, Guid deviceId) =>
                videoSessions.AcceptSubscriberAsync(context, deviceId, app.Lifetime.ApplicationStopping));
        app.MapMethods("/local/v1/devices/{deviceId:guid}/audio/voice", ["GET", "CONNECT"],
            (HttpContext context, Guid deviceId) =>
                Audio.AcceptVoiceSubscriberAsync(context, deviceId, app.Lifetime.ApplicationStopping));

        app.MapMethods("/device/v1/pair", ["OPTIONS", "POST", "DELETE"],
            (Func<HttpContext, Task<IResult>>)(context => PairRequestAsync(context, statusOnly: false)));
        app.MapMethods("/device/v1/pair/status", ["OPTIONS", "POST"],
            (Func<HttpContext, Task<IResult>>)(context => PairRequestAsync(context, statusOnly: true)));

        async Task<IResult> PairRequestAsync(HttpContext context, bool statusOnly)
        {
            if (!AllowsOrigin(context, options))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            context.Response.Headers.AccessControlAllowOrigin = context.Request.Headers.Origin.ToString();
            context.Response.Headers.Vary = "Origin";
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                context.Response.Headers.AccessControlAllowMethods = statusOnly ? "POST" : "POST, DELETE";
                context.Response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization";
                return Results.NoContent();
            }

            if (statusOnly || HttpMethods.IsDelete(context.Request.Method))
            {
                var authorization = context.Request.Headers.Authorization.ToString();
                if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) return Results.Unauthorized();
                var token = authorization[7..];
                if (statusOnly)
                    return Devices.ContainsToken(token) ? Results.NoContent() : Results.Unauthorized();

                if (Devices.Remove(token) is not { } removed) return Results.Unauthorized();
                Audio.SetSoundAllowed(removed, false);
                return Results.NoContent();
            }

            var request = await context.Request.ReadFromJsonAsync<PairRequest>(context.RequestAborted);
            var grant = request is null ? null : Devices.Redeem(request);
            return grant is null ? Results.Unauthorized() : Results.Json(grant);
        }

        app.MapMethods("/device/v1/session", ["GET", "CONNECT"], context => AcceptSessionAsync(context, options));
        app.MapMethods("/device/v1/audio", ["GET", "CONNECT"], async context =>
        {
            if (!AllowsOrigin(context, options) || !context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await Audio.AcceptDeviceAsync(context, Devices, app.Lifetime.ApplicationStopping);
        });
    }

    private async Task AcceptSessionAsync(HttpContext context, BridgeOptions options)
    {
        if (!AllowsOrigin(context, options) || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, app.Lifetime.ApplicationStopping);
        string? token = null;
        DeviceSession? device = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var buffer = new byte[512];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), handshake.Token);
            if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage)
                return;

            var candidate = Encoding.UTF8.GetString(buffer, 0, received.Count);
            device = Devices.Connect(candidate);
            if (device is null)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Pairing required", connection.Token);
                return;
            }

            token = candidate;
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "ready",
                deviceId = device.Id,
                audioSession = device.ConnectionId,
                computerName = Environment.MachineName,
                soundAllowed = device.InitialPreferences.SoundAllowed,
                soundStats = true,
                remoteMedia = MediaChanged is not null,
                video = NativeRtc.IsAvailable,
                videoStats = true,
                quality = device.InitialPreferences.Quality.ToString(),
            }), WebSocketMessageType.Text, true, connection.Token);

            if (await RunSessionAsync(socket, device, options.Address, connection.Token))
            {
                socket.Abort();
                return;
            }
            if (socket.State is WebSocketState.CloseReceived or WebSocketState.Open)
            {
                var status = socket.State == WebSocketState.CloseReceived
                    ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation;
                await socket.CloseOutputAsync(status, "", connection.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException)
        {
            socket.Abort();
        }
        finally
        {
            if (token is not null && device is not null && Devices.Disconnect(token, device))
                Audio.SetSoundAllowed(device.Id, false);
        }
    }

    private async Task<bool> RunSessionAsync(WebSocket socket, DeviceSession device, IPAddress address,
        CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var sending = new SemaphoreSlim(1);
        var media = videoSessions.RunDeviceAsync(socket, device.Id, address, SendAsync, TryMediaControl, lifetime.Token);
        var changes = PublishPreferencesAsync();
        var controls = PublishMediaInstructionsAsync();
        var first = await Task.WhenAny(media, changes, controls, device.Disconnected.Task);
        if (first == device.Disconnected.Task)
        {
            var type = await device.Disconnected.Task ? "pairing-removed" : "device-disconnected";
            using var notice = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            notice.CancelAfter(TimeSpan.FromMilliseconds(350));
            try { await SendAsync(new { type }, notice.Token); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        }
        await lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(media, changes, controls);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        return first == device.Disconnected.Task;

        bool TryMediaControl(VideoSessions.Signal signal)
        {
            var handle = MediaChanged;
            if (signal.Type == "sound-stats")
            {
                if (signal.Stats is { ValueKind: JsonValueKind.Object } sound)
                {
                    try
                    {
                        if (sound.Deserialize<SoundPlaybackStats>(JsonSerializerOptions.Web) is { } stats)
                            Audio.ReportSoundPlayback(device.Id, stats);
                    }
                    catch (JsonException) { }
                }
                return true;
            }
            if (signal.Type == "media-ready")
            {
                if (handle is not null) Devices.UpdateMedia(device, null, MediaState.Idle);
                return true;
            }

            if (signal.Type is not ("media-state" or "media-request")) return false;
            if (handle is null || !Enum.TryParse<MediaKind>(signal.Kind, true, out var kind) || !Enum.IsDefined(kind))
                return true;

            var requested = signal.Type == "media-request" ? signal.Enabled : null;
            MediaState state;
            if (signal.Type == "media-request")
            {
                if (kind != MediaKind.Sound || requested is null) return true;
                state = requested.Value ? MediaState.Starting : MediaState.Idle;
            }
            else if (!Enum.TryParse(signal.State, true, out state) || !Enum.IsDefined(state))
                return true;

            if (Devices.UpdateMedia(device, kind, state))
                handle(new(device.Id, device.ConnectionId, kind, state, requested));
            return true;
        }

        async Task PublishMediaInstructionsAsync()
        {
            await foreach (var instruction in device.MediaCommands.Reader.ReadAllAsync(lifetime.Token))
                await SendAsync(new
                {
                    type = instruction.Failed ? "media-failed" : "media-control",
                    kind = instruction.Kind.ToString().ToLowerInvariant(),
                    enabled = instruction.Enabled
                }, lifetime.Token);
        }

        async Task PublishPreferencesAsync()
        {
            var previous = device.InitialPreferences;
            await foreach (var preferences in device.Changes.Reader.ReadAllAsync(lifetime.Token))
            {
                if (preferences.Quality != previous.Quality)
                    await SendAsync(new { type = "camera-quality", quality = preferences.Quality.ToString() }, lifetime.Token);
                if (preferences.SoundAllowed != previous.SoundAllowed)
                    await SendAsync(new { type = "sound-permission", allowed = preferences.SoundAllowed }, lifetime.Token);
                previous = preferences;
            }
        }

        async ValueTask SendAsync(object message, CancellationToken token)
        {
            await sending.WaitAsync(token);
            try
            {
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(),
                    WebSocketMessageType.Text, true, token);
            }
            finally
            {
                sending.Release();
            }
        }
    }

    private static bool AllowsOrigin(HttpContext context, BridgeOptions options)
    {
        var origin = context.Request.Headers.Origin.ToString();
        return origin.Length > 0 && (origin == options.LanOrigin || origin == options.AdditionalWebOrigin);
    }

    private static bool TokenMatches(string? incoming, string expected) =>
        incoming is not null && incoming.StartsWith("Bearer ", StringComparison.Ordinal) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(incoming[7..]), Encoding.UTF8.GetBytes(expected));

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(timeout.Token);
        }
        finally
        {
            try
            {
                await videoDiagnostics.DisposeAsync();
                await app.DisposeAsync();
            }
            finally
            {
                Devices.Dispose();
                assets.Dispose();
                certificate.Dispose();
            }
        }
    }
}
