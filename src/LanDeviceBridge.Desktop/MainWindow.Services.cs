using System.Net.Sockets;
using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private Guid? preferredService;
    private ChannelPeer? selectedService;
    private ChannelPeer? registeredService;
    private string? terminalToken;
    private ChannelPeer[] services = [];
    private ServiceChoice[] choices = [];
    private CancellationTokenSource? serviceScan;
    private Task? localServiceTransition;
    private bool updatingServicePicker;
    private bool phoneEntryOpen;
    private bool connectionHistoryOpen;

    private bool IsLocalServiceSelected => host is { } local && selectedService?.Id == local.Service.Id;

    private void CancelServiceScan()
    {
        var scan = serviceScan;
        serviceScan = null;
        scan?.Cancel();
    }

    private async void ScanServices()
    {
        if (closed || serviceScan is not null || localServiceTransition is { IsCompleted: false } ||
            options is not { } settings)
            return;

        using var scan = new CancellationTokenSource();
        serviceScan = scan;
        try
        {
            ChannelPeer[] found;
            try { found = await ChannelDiscovery.FindServicesAsync(settings, scan.Token); }
            catch (SocketException) { found = []; }
            if (closed || serviceScan != scan) return;

            var local = host?.Service;
            services = (local is null ? found : found.Prepend(local))
                .DistinctBy(peer => peer.Id).OrderBy(peer => peer.Name).ThenBy(peer => peer.Origin).ToArray();
            if (preferredService is null && services is [var only])
            {
                preferredService = only.Id;
                SaveSession();
            }

            var chosen = services.FirstOrDefault(peer => peer.Id == preferredService);
            var cameras = Array.Empty<RemoteChannelCamera>();
            if (chosen is not null && chosen.Id != local?.Id && channelNumber is { } number)
            {
                var list = await ChannelDiscovery.ReadCamerasAsync(chosen, number, scan.Token);
                if (closed || serviceScan != scan) return;
                if (list is null)
                {
                    services = services.Where(peer => peer.Id != chosen.Id).ToArray();
                    chosen = null;
                }
                else cameras = list;
            }

            if (chosen is null)
                registeredService = null;
            else if (registeredService != chosen && terminalToken is { } token)
            {
                await ChannelDiscovery.RegisterDesktopAsync(chosen, token, Environment.MachineName, scan.Token);
                if (closed || serviceScan != scan) return;
                registeredService = chosen;
            }

            if (selectedService != chosen)
                StopVideoPreviews();
            selectedService = chosen;
            remoteCameras = cameras;
            RefreshServiceControls();
            RefreshStatus();
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        finally
        {
            if (serviceScan == scan) serviceScan = null;
        }
    }

    private void ServiceSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingServicePicker || ServicePicker.SelectedItem is not ServiceChoice choice) return;

        if (services.FirstOrDefault(peer => peer.Id == choice.Id) is { } service)
            JoinService(service);
    }

    private void JoinService(ChannelPeer service)
    {
        CancelServiceScan();
        if (preferredService != service.Id)
        {
            channelNumber = null;
        }
        preferredService = service.Id;
        selectedService = service;
        if (remoteChatOrigin is not null && remoteChatOrigin != service.Origin) CloseRemoteChat();
        selectedDevice = null;
        remoteCameras = [];
        StopVideoPreviews();
        SaveSession();
        RefreshServiceControls();
        RefreshStatus();
        ScanServices();
    }

    private void RefreshServiceControls()
    {
        var next = services.Select(peer => new ServiceChoice(peer.Id,
            peer.Id == host?.Service.Id ? "本机服务" : $"{peer.Name} · {peer.Address}:{peer.Port}")).ToList();
        if (preferredService is { } previous && next.All(choice => choice.Id != previous))
            next.Add(new(previous, "所选服务已离线"));
        updatingServicePicker = true;
        try
        {
            if (!choices.SequenceEqual(next))
            {
                choices = [.. next];
                ServicePicker.ItemsSource = choices;
            }
            ServicePicker.SelectedItem = choices.FirstOrDefault(choice => choice.Id == preferredService);
        }
        finally { updatingServicePicker = false; }

        LocalServiceLabel.Text = host is null ? "开启本机服务" : "停止本机服务";
        LocalServiceIcon.Glyph = host is null ? "\uE768" : "\uE71A";
        LocalServiceButton.IsEnabled = options is not null && localServiceTransition is not { IsCompleted: false };
        PhoneEntryButton.IsEnabled = selectedService is not null && !phoneEntryOpen && !connectionHistoryOpen;
        ConnectionHistoryButton.IsEnabled = IsLocalServiceSelected && !connectionHistoryOpen && !phoneEntryOpen;
        NewChannelButton.IsEnabled = options is not null && localServiceTransition is not { IsCompleted: false };
        ServiceContext.Text = selectedService is { } connected ? connected.Id == host?.Service.Id
            ? "本机服务在线" : $"{connected.Name} 在线"
            : preferredService is not null ? "服务离线 · 等待恢复"
            : services.Length == 0 ? "未发现 Loch 服务" : "请选择 Loch 服务";
        ServiceAddress.Text = selectedService?.Origin ?? string.Empty;
        ServiceAddress.Visibility = selectedService is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SaveSession() => new DesktopSession(preferredService, channelNumber, terminalToken,
        themeMode, multiVideo, hiddenChannels.Order().ToArray(), channelNumberLength).Save(options?.PairingStore);

    private async void ToggleLocalService(object sender, RoutedEventArgs args) => await ToggleLocalServiceAsync();

    private async Task ToggleLocalServiceAsync()
    {
        if (closed || options is not { } settings || localServiceTransition is { IsCompleted: false }) return;

        LocalServiceButton.IsEnabled = false;
        localServiceTransition = ChangeLocalServiceAsync(settings);
        try { await localServiceTransition; }
        finally
        {
            if (!closed)
            {
                RefreshServiceControls();
                RefreshStatus();
                ScanServices();
            }
        }
    }

    private async Task ChangeLocalServiceAsync(BridgeOptions settings)
    {
        StartError.IsOpen = false;
        try
        {
            if (host is not { } active)
            {
                var started = await BridgeHost.StartAsync(settings, channelNumberLength);
                if (closed)
                {
                    await started.DisposeAsync();
                    return;
                }

                started.Chat?.SetChannelNumberLength(channelNumberLength);
                host = started;
                started.MediaChanged += change =>
                    DispatcherQueue.TryEnqueue(() => OnDeviceMediaChanged(started, change));
                services = [started.Service, .. services.Where(peer => peer.Id != started.Service.Id)];
                JoinService(started.Service);
                return;
            }

            CancelServiceScan();
            host = null;
            services = services.Where(peer => peer.Id != active.Service.Id).ToArray();
            if (selectedService?.Id == active.Service.Id)
            {
                selectedService = null;
                remoteCameras = [];
                StopVideoPreviews();
            }

            active.Audio.StopSound();
            try
            {
                foreach (var device in active.Devices.Snapshot())
                    await windowsAudio.StopMonitoringAsync(device.Id);
                await windowsAudio.ReleaseUnusedAudioAsync();
            }
            finally { await active.DisposeAsync(); }
        }
        catch (Exception error)
        {
            if (!closed)
            {
                StartError.Message = error.Message;
                StartError.IsOpen = true;
            }
        }
    }

    private async void ShowPhoneEntry(object sender, RoutedEventArgs args)
    {
        if (selectedService is not { } service || phoneEntryOpen || connectionHistoryOpen) return;

        ServiceFlyout.Hide();
        phoneEntryOpen = true;
        RefreshServiceControls();
        try
        {
            var url = service.Origin + "/join";
            var qr = await CreateQrAsync(url);
            if (closed || selectedService != service) return;
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = url,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
            content.Children.Add(new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image { Source = qr, Width = 170, Height = 170 },
            });
            content.Children.Add(new TextBlock
            {
                Text = channelNumber is { } number ? $"手机在同一局域网扫码后，输入频道号 {number} 开启直播。" :
                    "手机在同一局域网扫码，再输入频道号开启直播。",
                TextWrapping = TextWrapping.Wrap,
            });
            var dialog = new ContentDialog
            {
                XamlRoot = ContentRoot.XamlRoot,
                Title = "手机直播入口",
                Content = content,
                CloseButtonText = "关闭",
            };
            await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            if (!closed)
            {
                StartError.Message = error.Message;
                StartError.IsOpen = true;
            }
        }
        finally
        {
            phoneEntryOpen = false;
            if (!closed) RefreshServiceControls();
        }
    }

    private async void ShowConnectionHistory(object sender, RoutedEventArgs args)
    {
        if (!IsLocalServiceSelected || host is not { } local || connectionHistoryOpen || phoneEntryOpen) return;
        ServiceFlyout.Hide();
        connectionHistoryOpen = true;
        RefreshServiceControls();
        try
        {
            var devices = local.Connections.Devices();
            var rows = local.Connections.Recent();
            var terminalLines = devices.Take(20).Select(device =>
                $"{device.Name} · {FormatTerminal(device)} · {device.Address ?? "地址未知"} · {device.LastSeen.ToLocalTime():MM-dd HH:mm:ss}");
            var eventLines = rows.Take(25).Select(row =>
                $"{row.At.ToLocalTime():MM-dd HH:mm:ss}  {row.Address ?? ""}  {FormatEvent(row)}");
            var summary = new StackPanel { Spacing = 12 };
            summary.Children.Add(new TextBlock { Text = $"已登记终端 {devices.Length} 台", TextWrapping = TextWrapping.Wrap });
            summary.Children.Add(new TextBlock
            {
                Text = devices.Length == 0 ? "暂无终端记录" : string.Join(Environment.NewLine, terminalLines),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
            summary.Children.Add(new TextBlock { Text = "最近连接事件", TextWrapping = TextWrapping.Wrap });
            summary.Children.Add(new TextBlock
            {
                Text = rows.Length == 0 ? "暂无连接记录" : string.Join(Environment.NewLine, eventLines),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
            var directory = local.Connections.LogPath is { } path ? Path.GetDirectoryName(path) : null;
            var dialog = new ContentDialog
            {
                XamlRoot = ContentRoot.XamlRoot,
                Title = "连接记录",
                PrimaryButtonText = directory is not null && Directory.Exists(directory) ? "打开日志目录" : "",
                CloseButtonText = "关闭",
                Content = new ScrollViewer { MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = summary },
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && directory is not null)
                await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(directory));
        }
        catch (Exception error)
        {
            if (!closed)
            {
                StartError.Message = error.Message;
                StartError.IsOpen = true;
            }
        }
        finally
        {
            connectionHistoryOpen = false;
            if (!closed) RefreshServiceControls();
        }
    }

    private static string FormatEvent(ConnectionEvent row) => row.Event switch
    {
        "tcp-open" => "建立连接",
        "tls-ready" => "建立 HTTPS",
        "tls-incomplete" => "TLS 握手未完成",
        "tcp-closed" => "连接结束",
        "http" => $"HTTP {row.Status} {row.Path}",
        "terminal-seen" => "登记终端",
        "channel-joined" => $"加入频道 {row.Channel}",
        "channel-left" => $"离开频道 {row.Channel}",
        "channel-rejected" => $"频道连接失败 · {row.Detail}",
        _ => row.Event,
    };

    private static string FormatTerminal(TerminalDevice device)
    {
        if (device.Kind == "desktop") return "Loch 桌面";
        if (device.Browser?.Contains("EdgiOS/", StringComparison.Ordinal) == true) return "Edge (iOS)";
        if (device.Browser?.Contains("EdgA/", StringComparison.Ordinal) == true) return "Edge (Android)";
        if (device.Browser?.Contains("Edg/", StringComparison.Ordinal) == true) return "Edge";
        if (device.Browser?.Contains("iPhone", StringComparison.Ordinal) == true) return "iPhone 浏览器";
        return "浏览器";
    }

    public sealed record ServiceChoice(Guid Id, string Label);
}
