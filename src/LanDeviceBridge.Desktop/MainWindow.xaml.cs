using LanDeviceBridge.Host;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow : Window
{
    private const double CompactWidth = 720;
    private readonly DispatcherQueueTimer refresh;
    private readonly CameraPreview cameraPreview;
    private readonly WindowsAudio windowsAudio;
    private readonly TrayIcon? tray;
    private Task? shutdown;
    private BridgeHost? host;
    private BridgeOptions? options;
    private DeviceItem[] lastDevices = [];
    private ActiveTransfer[] lastTransfers = [];
    private Guid? selectedDevice;
    private string? channelNumber;
    private RemoteChannelCamera[] remoteCameras = [];
    private bool refreshingDevices;
    private bool closed;
    private bool voiceBusy;
    private bool soundBusy;
    private bool removeDialogOpen;
    private bool paneBeforeExpand;
    private string? voiceError;
    private string? soundError;

    public MainWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Loch.ico");
        AppWindow.SetIcon(iconPath);
        cameraPreview = new CameraPreview(PreviewSurface, PreviewStatus, PreviewMetrics, RotateButton);
        windowsAudio = new WindowsAudio((voice, message) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            if (voice) voiceError = $"无法播放麦克风：{message}";
            else soundError = $"无法采集电脑声音：{message}";
            RefreshAudio();
        }));
        ConfigureChrome();
        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromSeconds(1);
        refresh.Tick += (_, _) =>
        {
            RefreshStatus();
            ScanServices();
        };
        tray = TrayIcon.TryCreate(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
            () => DispatcherQueue.TryEnqueue(ShowFromTray),
            () => DispatcherQueue.TryEnqueue(ExitFromTray),
            () => DispatcherQueue.TryEnqueue(() => { if (!closed) AppWindow.Show(false); }));
        AppWindow.Closing += CloseToTray;
        Closed += OnClosed;
    }

    private void ConfigureChrome()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
            return;

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        SetTitleBar(CaptionDragArea);
        CaptionDragArea.LayoutUpdated += (_, _) => UpdateCaptionInset();
        UpdateCaptionInset();
    }

    private void UpdateCaptionInset()
    {
        if (closed || !ExtendsContentIntoTitleBar)
            return;
        var scale = ContentRoot.XamlRoot?.RasterizationScale ?? 1;
        var rightInset = AppWindow.TitleBar.RightInset / scale;
        if (CaptionInset.Width != rightInset)
            CaptionInset.Width = rightInset;
    }

    private void UpdateLayout(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < CompactWidth;
        Workspace.DisplayMode = compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        CompactPaneBacking.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        UpdateCaptionInset();
    }

    private void TogglePane(object sender, RoutedEventArgs args) =>
        Workspace.IsPaneOpen = !Workspace.IsPaneOpen;

    private void RotatePreview(object sender, RoutedEventArgs args) => cameraPreview.Rotate();

    private void ExpandPreview(object sender, RoutedEventArgs args)
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            Workspace.IsPaneOpen = paneBeforeExpand;
            ExpandPreviewButton.Content = "放大";
        }
        else
        {
            paneBeforeExpand = Workspace.IsPaneOpen;
            Workspace.IsPaneOpen = false;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            ExpandPreviewButton.Content = "还原";
        }
    }

    private void WorkbenchKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape || AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
            return;
        args.Handled = true;
        ExpandPreview(sender, args);
    }

    private void ChannelNumberKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == Windows.System.VirtualKey.Enter && ChannelButton.IsEnabled)
        {
            args.Handled = true;
            JoinChannel(sender, args);
        }
    }

    private void JoinChannel(object sender, RoutedEventArgs args)
    {
        if (selectedService is null) return;
        var number = CollaborationChannels.NormalizeNumber(ChannelNumberInput.Text);
        if (number is null)
        {
            ChannelStatus.Text = "请输入 1 至 12 位数字。";
            return;
        }
        SelectChannel(number);
        ChannelFlyout.Hide();
    }

    private void LeaveChannel(object sender, RoutedEventArgs args)
    {
        SelectChannel(null);
        ChannelFlyout.Hide();
    }

    private void SelectChannel(string? number)
    {
        ChannelStatus.Text = number is null ? string.Empty : $"频道 {number}";
        if (channelNumber == number) return;

        CancelServiceScan();
        remoteCameras = [];
        channelNumber = number;
        selectedDevice = null;
        cameraPreview.Stop();
        SaveSession();
        RefreshServiceControls();
        RefreshStatus();
        ScanServices();
    }

    private void ToggleCamera(object sender, RoutedEventArgs args)
    {
        if (host is not { } running || Devices.SelectedItem is not DeviceItem { IsPaired: true } item) return;
        var device = item.Device.Id;
        var camera = running.GetMediaStatus(device, MediaKind.Camera);
        running.ControlMedia(device, MediaKind.Camera, !item.Sharing && !InProgress(camera));
        RefreshPreview();
    }

    private async void ToggleVoice(object sender, RoutedEventArgs args)
    {
        if (host is { } running && Devices.SelectedItem is DeviceItem item)
        {
            var device = item.Device.Id;
            await ChangeVoiceAsync(device, windowsAudio.IsMonitoring(device) ||
                InProgress(running.GetMediaStatus(device, MediaKind.Voice)));
        }
    }

    private async Task ChangeVoiceAsync(Guid device, bool stop)
    {
        if (host is not { } running || voiceBusy)
            return;
        voiceBusy = true;
        voiceError = null;
        RefreshAudio();
        try
        {
            if (stop)
            {
                running.ControlMedia(device, MediaKind.Voice, false);
                await windowsAudio.StopMonitoringAsync(device);
            }
            else if (running.Audio.HasVoice(device))
                await windowsAudio.StartMonitoringAsync(running.Audio, device);
            else
                running.ControlMedia(device, MediaKind.Voice, true);
        }
        catch (Exception error) { voiceError = $"无法切换麦克风监听：{error.Message}"; }
        finally
        {
            voiceBusy = false;
            if (!closed) RefreshAudio();
        }
    }

    private async void ToggleSound(object sender, RoutedEventArgs args)
    {
        if (host is { } running && Devices.SelectedItem is DeviceItem item)
            await ChangeSoundAsync(item.Device.Id, stop: running.Audio.IsSoundAllowed(item.Device.Id));
    }

    private async Task ChangeSoundAsync(Guid device, bool stop)
    {
        if (host is not { } running || soundBusy)
            return;
        soundBusy = true;
        soundError = null;
        RefreshAudio();
        try
        {
            if (stop)
            {
                running.ControlMedia(device, MediaKind.Sound, false);
                await windowsAudio.SetSoundAsync(running, device, false);
            }
            else if (await windowsAudio.SetSoundAsync(running, device, true))
                running.ControlMedia(device, MediaKind.Sound, true);
        }
        catch (Exception error) { soundError = $"无法切换声音共享：{error.Message}"; }
        finally
        {
            soundBusy = false;
            if (!closed) RefreshAudio();
        }
    }

    private async void OnDeviceMediaChanged(BridgeHost running, DeviceMediaChange change)
    {
        if (closed || host != running || !running.IsMediaSessionActive(change)) return;
        try
        {
            if (change.Kind == MediaKind.Voice && change.State == MediaState.Active &&
                running.Audio.IsVoiceSource(change.Device, change.Connection))
            {
                voiceError = null;
                await windowsAudio.StartMonitoringAsync(running.Audio, change.Device);
            }
            else if (change.Kind == MediaKind.Sound && change.Requested is { } enabled)
            {
                soundError = null;
                if (!await windowsAudio.SetSoundAsync(running, change.Device, enabled,
                        () => running.IsMediaSessionActive(change)) && enabled)
                    running.ReportMediaFailure(change);
            }
        }
        catch (Exception error)
        {
            if (change.Kind == MediaKind.Sound)
            {
                soundError = $"无法采集电脑声音：{error.Message}";
                running.ReportMediaFailure(change);
            }
            else voiceError = $"无法播放麦克风：{error.Message}";
        }

        if (!closed)
        {
            RefreshAudio();
            RefreshPreview();
        }
    }

    private static bool InProgress(MediaStatus status) =>
        status.State is MediaState.Active or MediaState.Starting or MediaState.ActionRequired;

    private void RefreshAudio()
    {
        var item = Devices.SelectedItem as DeviceItem;
        var device = item?.Device.Id ?? Guid.Empty;
        var online = item?.Device.Online == true;
        var audio = host?.Audio;
        var hasVoice = online && audio?.HasVoice(device) == true;
        var voice = host?.GetMediaStatus(device, MediaKind.Voice) ?? default;
        var sound = host?.GetMediaStatus(device, MediaKind.Sound) ?? default;
        var monitoring = windowsAudio.IsMonitoring(device);
        var sharingSound = online && audio?.IsSoundAllowed(device) == true;
        var voiceSignal = hasVoice ? audio!.VoiceSignal(device) : default;
        var soundSignal = sharingSound ? audio!.SoundSignal(device) : default;

        VoiceButton.IsEnabled = !voiceBusy && online && (hasVoice || monitoring || voice.Available);
        VoiceButton.Content = monitoring || InProgress(voice) ? "停止麦克风"
            : hasVoice ? "监听麦克风" : "开启手机麦克风";
        VoiceStatus.Text = voiceError ?? (monitoring ? $"本机正在监听 · {SignalText(voiceSignal)}"
            : hasVoice ? $"手机正在发送，本机尚未监听 · {SignalText(voiceSignal)}"
            : voice.State == MediaState.ActionRequired ? "请在手机上允许使用麦克风。"
            : voice.State == MediaState.Starting ? "正在开启手机麦克风…"
            : voice.State == MediaState.Failed ? "麦克风开启失败，可重试。"
            : voice.Available ? "开启后，手机麦克风会传到本机。"
            : online ? "在手机页面点「共享麦克风」。" : "请选择在线设备。");
        VoiceMeter.Visibility = hasVoice ? Visibility.Visible : Visibility.Collapsed;
        VoiceMeter.Value = voiceSignal.Level;
        SoundButton.IsEnabled = !soundBusy && online && item?.IsPaired == true;
        SoundButton.Content = sharingSound ? "停止共享声音" : "共享电脑声音";
        SoundStatus.Text = soundError ?? (sharingSound
            ? audio!.SoundListeners(device) > 0 ? $"手机正在收听 · {SignalText(soundSignal)}"
                : sound.State == MediaState.ActionRequired ? "浏览器需要一次操作，请在手机上点「收听电脑声音」。"
                : sound.State == MediaState.Failed ? "手机播放未开启，可在手机上重试。"
                : "已开启共享，等待手机接入。"
            : online ? "可将电脑正在播放的声音发送到这台手机。" : "请选择在线设备。");
        SoundMeter.Visibility = sharingSound ? Visibility.Visible : Visibility.Collapsed;
        SoundMeter.Value = soundSignal.Level;
        RefreshActiveTransfers();
    }

    private static string SignalText(AudioSignal signal) =>
        signal.Audible ? "有音频信号" : signal.Receiving ? "当前静音" : "等待音频信号";

    private void RefreshActiveTransfers()
    {
        var transfers = new List<ActiveTransfer>();
        foreach (var device in host?.Devices.Snapshot() ?? [])
        {
            if (windowsAudio.IsMonitoring(device.Id))
                transfers.Add(new(device.Id, device.Name, true));
            if (host?.Audio.IsSoundAllowed(device.Id) == true)
                transfers.Add(new(device.Id, device.Name, false));
        }
        if (lastTransfers.SequenceEqual(transfers))
            return;

        lastTransfers = transfers.ToArray();
        Transfers.ItemsSource = lastTransfers;
        TransferStrip.Visibility = lastTransfers.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StopActiveTransfer(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ActiveTransfer transfer }) return;
        if (transfer.IsVoice) await ChangeVoiceAsync(transfer.Device, stop: true);
        else await ChangeSoundAsync(transfer.Device, stop: true);
    }

    private async void ReleaseUnusedAudio()
    {
        try { await windowsAudio.ReleaseUnusedAudioAsync(); }
        catch (Exception error)
        {
            soundError = $"无法关闭声音采集：{error.Message}";
            if (!closed) RefreshAudio();
        }
    }

    private void QualityChanged(object sender, SelectionChangedEventArgs args)
    {
        if (host is not { } running || Devices.SelectedItem is not DeviceItem device ||
            QualityPicker.SelectedItem is not ComboBoxItem { Tag: string value } ||
            !Enum.TryParse<CameraQuality>(value, out var quality) || quality == device.Device.Quality)
            return;

        try { running.Devices.SetCameraQuality(device.Device.Id, quality); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowPairingError(error); }
        RefreshStatus();
    }

    private void OpenDeviceMenu(object? sender, object args)
    {
        if (sender is not MenuFlyout flyout)
            return;

        var item = (flyout.Target as FrameworkElement)?.DataContext as DeviceItem;
        var disconnect = (MenuFlyoutItem)flyout.Items[0];
        var remove = (MenuFlyoutItem)flyout.Items[1];
        disconnect.Tag = item?.Device.Id;
        disconnect.IsEnabled = item is { IsPaired: true, Device.Online: true };
        remove.Tag = item;
        remove.IsEnabled = item?.IsPaired == true;
    }

    private void DisconnectDevice(object sender, RoutedEventArgs args)
    {
        if (host is not { } running || sender is not MenuFlyoutItem { Tag: Guid device })
            return;

        running.DisconnectDevice(device);
        RefreshStatus();
    }

    private async void RemovePairing(object sender, RoutedEventArgs args)
    {
        if (removeDialogOpen || host is not { } running ||
            sender is not MenuFlyoutItem { Tag: DeviceItem item })
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = ContentRoot.XamlRoot,
            Title = "移除配对？",
            Content = new TextBlock
            {
                Text = $"与「{item.Name}」的连接会结束。再次使用时，需要重新配对。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "移除配对",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        removeDialogOpen = true;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed)
            {
                running.RemoveDevice(item.Device.Id);
                RefreshStatus();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowPairingError(error);
        }
        finally
        {
            removeDialogOpen = false;
        }
    }

    private void ShowPairingError(Exception error)
    {
        StartError.Title = "无法保存配对记录";
        StartError.Message = error.Message;
        StartError.IsClosable = true;
        StartError.IsOpen = true;
    }

    private void Start(object sender, RoutedEventArgs args)
    {
        ContentRoot.Loaded -= Start;
        try
        {
            var scale = ContentRoot.XamlRoot.RasterizationScale;
            var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Resize(new SizeInt32(
                Math.Min((int)Math.Round(1080 * scale), workArea.Width),
                Math.Min((int)Math.Round(720 * scale), workArea.Height)));
            options = BridgeOptions.FromEnvironment();
            var session = DesktopSession.Load(options.PairingStore);
            terminalToken = session.TerminalToken ?? Convert.ToHexString(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            preferredService = session.ServiceId;
            channelNumber = session.Channel;
            ChannelNumberInput.Text = channelNumber ?? string.Empty;
            refresh.Start();
            RefreshServiceControls();
            RefreshStatus();
            ScanServices();
        }
        catch (Exception error)
        {
            ServiceStatus.Text = "本机通道不可用";
            StartError.Message = error.Message;
            StartError.IsOpen = true;
        }
    }

    private static async Task<BitmapImage> CreateQrAsync(string url)
    {
        using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(code.GetGraphic(4));
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);

        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }

    private void RefreshStatus()
    {
        if (closed) return;
        RefreshCallConnection();
        var running = IsLocalServiceSelected ? host : null;

        DeviceItem[] devices;
        if (channelNumber is { } number && running is not null)
            devices = running.GetChannelCameras(number).Select(device => new DeviceItem(
                new DeviceStatus(device.Id, device.Name, Online: true), device.VideoActive,
                IsPaired: false, CallAvailable: device.CallAvailable)).ToArray();
        else if (channelNumber is not null && selectedService is not null)
            devices = remoteCameras.Select(remote => new DeviceItem(
                new DeviceStatus(remote.Camera.Id, remote.Camera.Name, Online: true),
                remote.Camera.VideoActive, IsPaired: false, Remote: remote, CallAvailable: remote.Camera.CallAvailable)).ToArray();
        else if (running is not null)
            devices = running.Devices.Snapshot().Select(device =>
                new DeviceItem(device, device.Online && running.HasVideoSource(device.Id))).ToArray();
        else
            devices = [];

        if (!lastDevices.SequenceEqual(devices))
        {
            lastDevices = devices;
            refreshingDevices = true;
            try
            {
                Devices.ItemsSource = devices;
                Devices.SelectedItem = devices.FirstOrDefault(item => item.Device.Id == selectedDevice)
                    ?? devices.FirstOrDefault(item => item.Sharing)
                    ?? devices.FirstOrDefault(item => item.Device.Online)
                    ?? devices.FirstOrDefault();
                selectedDevice = (Devices.SelectedItem as DeviceItem)?.Device.Id;
            }
            finally
            {
                refreshingDevices = false;
            }
        }

        EmptyState.Text = selectedService is null
            ? preferredService is null ? "请选择 Loch 服务" : "等待所选服务恢复"
            : channelNumber is not null ? "频道内暂无现场设备"
            : "输入频道号加入";
        EmptyState.Visibility = devices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineCount.Text = $"{devices.Count(item => item.Device.Online)} 台在线";
        RefreshCurrentDevice();
        RefreshPreview();
        RefreshAudio();
        RefreshCallControls();
        ReleaseUnusedAudio();
    }

    private void DeviceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (refreshingDevices)
            return;

        selectedDevice = (Devices.SelectedItem as DeviceItem)?.Device.Id;
        voiceError = null;
        soundError = null;
        RefreshCurrentDevice();
        RefreshPreview();
        RefreshAudio();
        RefreshCallControls();
        if (Workspace.DisplayMode == SplitViewDisplayMode.Overlay && selectedDevice is not null)
            Workspace.IsPaneOpen = false;
    }

    private void RefreshCurrentDevice()
    {
        var item = Devices.SelectedItem as DeviceItem;
        CurrentDeviceName.Text = item?.Name ?? "现场画面";
        CurrentDeviceStatus.Text = (item, channelNumber) switch
        {
            (null, null) => "选择服务并加入频道",
            (null, _) => "等待频道内的现场设备",
            (_, { }) => item.Status,
            _ => item.Device.Online ? "已连接" : "已断开 · 可从设备页面重连",
        };
        LegacyDeviceButton.Visibility = item?.IsPaired == true ? Visibility.Visible : Visibility.Collapsed;
        CurrentDeviceMenu.DataContext = item;
        CurrentDeviceMenu.IsEnabled = item?.IsPaired == true;
    }

    private void RefreshPreview()
    {
        var item = Devices.SelectedItem as DeviceItem;
        var camera = item is null ? default : host?.GetMediaStatus(item.Device.Id, MediaKind.Camera) ?? default;
        CameraButton.IsEnabled = item?.Device.Online == true && camera.Available;
        CameraButton.Content = item?.Sharing == true || InProgress(camera) ? "停止手机摄像头" : "开启手机摄像头";
        var quality = (item?.Device.Quality ?? CameraQuality.Standard).ToString();
        QualityPicker.IsEnabled = item?.IsPaired == true;
        QualityPicker.Visibility = item?.IsPaired == true ? Visibility.Visible : Visibility.Collapsed;
        QualityPicker.SelectedItem = QualityPicker.Items.OfType<ComboBoxItem>()
            .First(option => Equals(option.Tag, quality));
        if (item?.Sharing == true)
        {
            PreviewPrompt.Text = "正在等待摄像头画面。";
            cameraPreview.Select(host, item.Device, item.Remote);
            return;
        }

        cameraPreview.Select(host, null);
        PreviewStatus.Text = item is null ? "暂无画面" : !item.Device.Online ? "设备已断开"
            : camera.State == MediaState.Starting ? "正在开启手机摄像头…"
            : camera.State == MediaState.ActionRequired ? "请在手机上允许使用摄像头。"
            : camera.State == MediaState.Failed ? "摄像头开启失败，可重试。" : "尚未共享摄像头";
        PreviewPrompt.Text = item is null
            ? selectedService is null ? "选择 Loch 服务后加入频道。"
                : channelNumber is null ? "加入频道后，可查看现场共享的画面。"
                : "等待现场设备加入频道并共享摄像头。"
            : item.Device.Online
                ? item.IsPaired ? "在手机上开启摄像头后，画面会显示在这里。" : "等待现场共享摄像头。"
                : "打开这台设备的 Web 页面并重新连接。";
    }

    private void CloseToTray(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closed || tray?.IsRegistered != true) return;
        args.Cancel = true;
        sender.Hide();
    }

    private void ShowFromTray()
    {
        if (closed) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private async void ExitFromTray()
    {
        if (closed) return;
        try { await ShutdownAsync(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Loch shutdown failed: {0}", error.Message); }
        finally
        {
            tray?.Dispose();
            Application.Current.Exit();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        tray?.Dispose();
        try { await ShutdownAsync(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Loch shutdown failed: {0}", error.Message); }
    }

    private Task ShutdownAsync() => shutdown ??= DisposeServicesAsync();

    private async Task DisposeServicesAsync()
    {
        closed = true;
        refresh.Stop();
        CancelServiceScan();
        var callWorker = callLink?.Worker;
        CloseCallLink();
        cameraPreview.Stop();
        if (callWorker is not null) await callWorker;
        if (localServiceTransition is { } transition) await transition;
        try { await windowsAudio.DisposeAsync(); }
        finally
        {
            if (host is not null)
                await host.DisposeAsync();
        }
    }

    public sealed record DeviceItem(DeviceStatus Device, bool Sharing, bool IsPaired = true,
        RemoteChannelCamera? Remote = null, bool CallAvailable = false)
    {
        public string Name => Device.Name;
        public string Status => Sharing ? "共享中" : Device.Online ? "在线 · 未共享" : "离线";
    }

    public sealed record ActiveTransfer(Guid Device, string Name, bool IsVoice)
    {
        public string Description => IsVoice ? $"正在监听「{Name}」的麦克风" : $"正在向「{Name}」共享电脑声音";
        public string Action => IsVoice ? "停止麦克风" : "停止共享声音";
        public string ActionName => $"{Action} · {Name}";
    }
}
