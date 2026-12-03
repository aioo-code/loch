using System.Text.Json;
using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace LanDeviceBridge_Desktop;

internal sealed class CameraPreview(WebView2 surface, TextBlock status, TextBlock metrics, Button rotateButton,
    Action? promote = null)
{
    private const string PreviewHost = "loch-preview.test";
    private const string PreviewUrl = "https://" + PreviewHost + "/index.html";
    private readonly Dictionary<Guid, int> orientations = new();
    private CancellationTokenSource? watching;
    private Guid? selected;
    private Task? initialize;
    private string? stream;
    private TaskCompletionSource? frameProcessed;
    private Action? requestKeyframe;
    private BridgeHost? previewHost;
    private string? frameSize;
    private int slowSamples;
    private bool promotable;
    private CoreWebView2PreferredColorScheme colorScheme;

    internal void SetTheme(ElementTheme theme)
    {
        colorScheme = theme == ElementTheme.Dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        if (surface.CoreWebView2 is { } browser) browser.Profile.PreferredColorScheme = colorScheme;
    }

    internal void SetPromotable(bool value)
    {
        if (promotable == value) return;
        promotable = value;
        if (stream is not null && initialize?.IsCompletedSuccessfully == true)
            Post(new { type = "promotion", stream, enabled = value });
    }

    internal void Select(BridgeHost? host, DeviceStatus? device, RemoteChannelCamera? remote = null)
    {
        if (selected == device?.Id)
            return;

        Stop();
        selected = device?.Id;
        if (device is null || host is null && remote is null)
        {
            HidePreview();
            status.Text = "等待 Web 设备共享摄像头。";
            return;
        }

        var current = new CancellationTokenSource();
        watching = current;
        stream = Guid.NewGuid().ToString("N");
        if (remote is null && host is not null)
        {
            previewHost = host;
            requestKeyframe = () => host.RequestVideoKeyframe(device.Id);
        }
        status.Text = "等待首帧…";
        surface.Visibility = Visibility.Visible;
        _ = WatchAsync(host, device, remote, current, stream);
    }

    internal void Stop()
    {
        watching?.Cancel();
        watching = null;
        selected = null;
        if (stream is not null || surface.Visibility != Visibility.Collapsed) HidePreview();
    }

    private void ClearFrameState()
    {
        stream = null;
        frameProcessed = null;
        requestKeyframe = null;
        previewHost = null;
        frameSize = null;
        slowSamples = 0;
        rotateButton.IsEnabled = false;
        metrics.Text = string.Empty;
        metrics.Visibility = Visibility.Collapsed;
    }

    private void HidePreview()
    {
        surface.Visibility = Visibility.Collapsed;
        ClearFrameState();
        if (initialize?.IsCompletedSuccessfully == true)
            Post(new { type = "reset", stream, turns = 0 });
    }

    internal void Rotate()
    {
        if (!rotateButton.IsEnabled || selected is not { } device || stream is null)
            return;

        var turns = (orientations.GetValueOrDefault(device) + 1) % 4;
        orientations[device] = turns;
        Post(new { type = "rotate", stream, turns });
    }

    private async Task WatchAsync(BridgeHost? host, DeviceStatus device, RemoteChannelCamera? remote,
        CancellationTokenSource current, string id)
    {
        try
        {
            initialize ??= InitializeAsync();
            await initialize.WaitAsync(current.Token);
            current.Token.ThrowIfCancellationRequested();
            Post(new { type = "reset", stream = id, turns = orientations.GetValueOrDefault(device.Id), promotable });
            var frames = remote is null ? host!.ReadVideoFramesAsync(device.Id, current.Token)
                : remote.ReadFramesAsync(current.Token);
            await foreach (var frame in frames)
            {
                var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                frameProcessed = processed;
                Post(new { type = "frame", stream = id, data = Convert.ToBase64String(frame) });
                await processed.Task.WaitAsync(TimeSpan.FromSeconds(3), current.Token);
            }

            if (watching == current)
            {
                selected = null;
                status.Text = "摄像头共享已结束。";
                HidePreview();
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (watching == current)
            {
                if (error is TimeoutException)
                    selected = null;
                status.Text = $"无法打开摄像头预览：{error.Message}";
                HidePreview();
            }
        }
        finally
        {
            if (watching == current)
                watching = null;
            current.Dispose();
        }
    }

    private async Task InitializeAsync()
    {
        await surface.EnsureCoreWebView2Async();
        var browser = surface.CoreWebView2;
        browser.Profile.PreferredColorScheme = colorScheme;
        browser.SetVirtualHostNameToFolderMapping(PreviewHost, Path.Combine(AppContext.BaseDirectory, "preview"),
            CoreWebView2HostResourceAccessKind.Deny);
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.IsStatusBarEnabled = false;
        browser.NavigationStarting += (_, args) => args.Cancel = args.Uri != PreviewUrl;
        browser.WebMessageReceived += OnWebMessage;

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(CoreWebView2 _, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess)
                loaded.TrySetResult();
            else
                loaded.TrySetException(new InvalidOperationException("本地预览页面未能加载。"));
        }

        browser.NavigationCompleted += Completed;
        try
        {
            browser.Navigate(PreviewUrl);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            browser.NavigationCompleted -= Completed;
        }
    }

    private void OnWebMessage(CoreWebView2 _, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (stream is null || args.Source != PreviewUrl)
            return;

        using var message = JsonDocument.Parse(args.WebMessageAsJson);
        var data = message.RootElement;
        if (!data.TryGetProperty("stream", out var id) || id.GetString() != stream)
            return;

        switch (data.GetProperty("type").GetString())
        {
            case "promote":
                if (promotable) promote?.Invoke();
                break;
            case "frame-processed":
                frameProcessed?.TrySetResult();
                break;
            case "need-keyframe":
                if (frameSize is not null) status.Text = "正在恢复画面…";
                requestKeyframe?.Invoke();
                break;
            case "frame":
                var size = $"{data.GetProperty("width").GetInt32()} × {data.GetProperty("height").GetInt32()}";
                if (frameSize != size || !rotateButton.IsEnabled)
                    status.Text = $"摄像头画面 · {size}";
                frameSize = size;
                rotateButton.IsEnabled = true;
                break;
            case "stats":
                var framesPerSecond = data.GetProperty("fps").GetDouble();
                var bitsPerSecond = data.GetProperty("bitrate").GetDouble();
                var bitrate = bitsPerSecond >= 1_000_000
                    ? $"{bitsPerSecond / 1_000_000:0.0} Mbps"
                    : $"{bitsPerSecond / 1000:0} kbps";
                metrics.Text = $"{framesPerSecond:0.0} fps · {bitrate}";
                metrics.Visibility = Visibility.Visible;
                if (frameSize is not null)
                {
                    slowSamples = framesPerSecond < 10 ? Math.Min(2, slowSamples + 1) : 0;
                    if (framesPerSecond == 0 && slowSamples >= 2)
                        status.Text = "正在恢复画面…";
                    else if (framesPerSecond > 0)
                        status.Text = $"{(slowSamples >= 2 ? "帧率偏低" : "摄像头画面")} · {frameSize}";
                }
                if (selected is { } currentDevice)
                    previewHost?.ReportVideoPreview(currentDevice, framesPerSecond, bitsPerSecond);
                break;
            case "error":
                status.Text = "正在恢复画面…";
                if (selected is { } failedDevice)
                    previewHost?.ReportVideoDecodeError(failedDevice);
                break;
        }
    }

    private void Post(object data) => surface.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(data));
}
