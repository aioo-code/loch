using LanDeviceBridge.Host;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow : Window
{
    private const double CompactWidth = 720;
    private readonly DispatcherQueueTimer refresh;
    private readonly CameraPreview cameraPreview;
    private readonly WindowsAudio windowsAudio;
    private BridgeHost? host;
    private BridgeOptions? options;
    private Invitation? invitation;
    private string? link;
    private DateTimeOffset copiedUntil;
    private DeviceItem[] lastDevices = [];
    private ActiveTransfer[] lastTransfers = [];
    private Guid? selectedDevice;
    private bool refreshingDevices;
    private bool closed;
    private bool voiceBusy;
    private bool soundBusy;
    private bool removeDialogOpen;
    private string? voiceError;
    private string? soundError;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Loch.ico"));
        cameraPreview = new CameraPreview(PreviewSurface, PreviewStatus, PreviewMetrics, RotateButton);
        windowsAudio = new WindowsAudio((voice, message) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            if (voice) voiceError = $"无法播放麦克风：{message}";
            else soundError = $"无法采集电脑声音：{message}";
            RefreshAudio();
        }));
        Workspace.RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, (_, _) => UpdatePairButton());
        ConfigureChrome();
        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromSeconds(1);
        refresh.Tick += (_, _) => RefreshStatus();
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
        if (!ExtendsContentIntoTitleBar)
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

    private void ToggleCamera(object sender, RoutedEventArgs args)
    {
        if (host is not { } running || Devices.SelectedItem is not DeviceItem item) return;
        var device = item.Device.Id;
        var camera = running.GetMediaStatus(device, MediaKind.Camera);
        running.ControlMedia(device, MediaKind.Camera, !item.Sharing && !InProgress(camera));
        RefreshPreview();
    }

    private void MediaTabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CapturePanel is null || VoicePanel is null || SoundPanel is null)
            return;

        var index = MediaTabs.SelectedIndex;
        CapturePanel.Visibility = index <= 0 ? Visibility.Visible : Visibility.Collapsed;
        VoicePanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        SoundPanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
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
        if (closed || !running.IsMediaSessionActive(change)) return;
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
        SoundButton.IsEnabled = !soundBusy && online;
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
        foreach (var item in lastDevices)
        {
            if (windowsAudio.IsMonitoring(item.Device.Id))
                transfers.Add(new(item.Device.Id, item.Name, true));
            if (host?.Audio.IsSoundAllowed(item.Device.Id) == true)
                transfers.Add(new(item.Device.Id, item.Name, false));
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
        disconnect.IsEnabled = item?.Device.Online == true;
        remove.Tag = item;
        remove.IsEnabled = item is not null;
    }

    private void OpenRowMenu(object sender, RoutedEventArgs args)
    {
        if (sender is Button button && VisualTreeHelper.GetParent(button) is Grid row)
            row.ContextFlyout?.ShowAt(button);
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

    private void UpdatePairButton()
    {
        PairFromPreview.Visibility = !Workspace.IsPaneOpen && lastDevices.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
        PairFromPreview.IsEnabled = GenerateButton.IsEnabled;
    }

    private async void Start(object sender, RoutedEventArgs args)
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
            var started = await BridgeHost.StartAsync(options);
            if (closed)
            {
                await started.DisposeAsync();
                return;
            }

            host = started;
            started.MediaChanged += change =>
                DispatcherQueue.TryEnqueue(() => OnDeviceMediaChanged(started, change));
            ServiceStatus.Text = options.LanOrigin;
            GenerateButton.IsEnabled = true;
            refresh.Start();
            if (started.Devices.Snapshot().Length == 0)
                await NewInvitationAsync();
            else
                RefreshStatus();
        }
        catch (Exception error)
        {
            ServiceStatus.Text = "本机通道不可用";
            StartError.Message = error.Message;
            StartError.IsOpen = true;
        }
    }

    private async void Generate(object sender, RoutedEventArgs args)
    {
        Workspace.IsPaneOpen = true;
        await NewInvitationAsync();
    }

    private async Task NewInvitationAsync()
    {
        if (host is null || options is null || !GenerateButton.IsEnabled)
            return;

        GenerateButton.IsEnabled = false;
        UpdatePairButton();
        try
        {
            invitation = host.Devices.Invite();
            copiedUntil = default;
            link = options.LanOrigin + "/#pair=" + invitation.Code;
            using var data = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
            using var code = new PngByteQRCode(data);
            using var stream = new InMemoryRandomAccessStream();
            using var writer = new DataWriter(stream);
            writer.WriteBytes(code.GetGraphic(4));
            await writer.StoreAsync();
            writer.DetachStream();
            stream.Seek(0);

            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            PairingImage.Source = image;
            RefreshStatus();
        }
        catch (Exception error)
        {
            InvitationStatus.Text = error.Message;
            PairingPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            GenerateButton.IsEnabled = true;
            UpdatePairButton();
        }
    }

    private void RefreshStatus()
    {
        if (host is not { } running)
            return;

        var now = DateTimeOffset.UtcNow;
        var valid = invitation is not null && running.Devices.IsActive(invitation);
        var expired = invitation is not null && invitation.Expires <= now;
        var tooManyAttempts = invitation is not null && running.Devices.IsAwaitingRegeneration(invitation);
        if (!valid && !expired && !tooManyAttempts)
        {
            invitation = null;
            link = null;
        }
        CopyButton.IsEnabled = valid;
        CopyButton.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        PairingCode.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        ShortCode.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        RenewButton.Visibility = expired || tooManyAttempts ? Visibility.Visible : Visibility.Collapsed;
        PairingPanel.Visibility = valid || expired || tooManyAttempts ? Visibility.Visible : Visibility.Collapsed;
        if (valid)
        {
            var seconds = (int)Math.Ceiling((invitation!.Expires - now).TotalSeconds);
            ShortCode.Text = invitation.Code;
            InvitationStatus.Text = now < copiedUntil ? "配对链接已复制" : $"配对码还有 {Math.Max(0, seconds)} 秒有效";
        }
        else if (tooManyAttempts) InvitationStatus.Text = "输入错误次数过多，请重新生成配对码";
        else if (expired) InvitationStatus.Text = "配对码已过期";

        var devices = running.Devices.Snapshot()
            .Select(device => new DeviceItem(device, device.Online && running.HasVideoSource(device.Id)))
            .ToArray();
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
            }
            finally
            {
                refreshingDevices = false;
            }
        }

        EmptyState.Visibility = devices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineCount.Text = $"{devices.Count(item => item.Device.Online)} 台在线";
        UpdatePairButton();
        RefreshCurrentDevice();
        RefreshPreview();
        RefreshAudio();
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
        if (Workspace.DisplayMode == SplitViewDisplayMode.Overlay && selectedDevice is not null)
            Workspace.IsPaneOpen = false;
    }

    private void RefreshCurrentDevice()
    {
        var item = Devices.SelectedItem as DeviceItem;
        CurrentDeviceName.Text = item?.Name ?? "未选择设备";
        CurrentDeviceStatus.Text = item is null ? "从设备侧栏添加或选择设备"
            : item.Device.Online ? "已连接" : "已断开 · 可从设备页面重连";
        CurrentDeviceMenu.DataContext = item;
        CurrentDeviceMenu.IsEnabled = item is not null;
    }

    private void RefreshPreview()
    {
        var item = Devices.SelectedItem as DeviceItem;
        var camera = item is null ? default : host?.GetMediaStatus(item.Device.Id, MediaKind.Camera) ?? default;
        CameraButton.IsEnabled = item?.Device.Online == true && camera.Available;
        CameraButton.Content = item?.Sharing == true || InProgress(camera) ? "停止手机摄像头" : "开启手机摄像头";
        var quality = (item?.Device.Quality ?? CameraQuality.Standard).ToString();
        QualityPicker.IsEnabled = item is not null;
        QualityPicker.SelectedItem = QualityPicker.Items.OfType<ComboBoxItem>()
            .First(option => Equals(option.Tag, quality));
        if (item?.Sharing == true)
        {
            PreviewPrompt.Text = "正在等待摄像头画面。";
            cameraPreview.Select(host, item.Device);
            return;
        }

        cameraPreview.Select(host, null);
        PreviewStatus.Text = item is null ? "尚无可预览设备" : !item.Device.Online ? "设备已断开"
            : camera.State == MediaState.Starting ? "正在开启手机摄像头…"
            : camera.State == MediaState.ActionRequired ? "请在手机上允许使用摄像头。"
            : camera.State == MediaState.Failed ? "摄像头开启失败，可重试。" : "尚未共享摄像头";
        PreviewPrompt.Text = item is null
            ? "添加设备后，可在这里查看摄像头画面。"
            : item.Device.Online
                ? camera.Available ? "从任一端开启摄像头后，画面会显示在这里。" : "在这台设备的 Web 页面点「共享摄像头」。"
                : "打开这台设备的 Web 页面并重新连接。";
    }

    private void CopyLink(object sender, RoutedEventArgs args)
    {
        if (link is null || invitation is null || host?.Devices.IsActive(invitation) != true)
            return;

        var data = new DataPackage();
        data.SetText(link);
        Clipboard.SetContent(data);
        copiedUntil = DateTimeOffset.UtcNow.AddSeconds(3);
        InvitationStatus.Text = "配对链接已复制";
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        closed = true;
        refresh.Stop();
        cameraPreview.Stop();
        try { await windowsAudio.DisposeAsync(); }
        finally
        {
            if (host is not null)
                await host.DisposeAsync();
        }
    }

    public sealed record DeviceItem(DeviceStatus Device, bool Sharing)
    {
        public string Name => Device.Name;
        public string Status => Sharing ? "共享中" : Device.Online ? "在线" : "离线";
    }

    public sealed record ActiveTransfer(Guid Device, string Name, bool IsVoice)
    {
        public string Description => IsVoice ? $"正在监听「{Name}」的麦克风" : $"正在向「{Name}」共享电脑声音";
        public string Action => IsVoice ? "停止麦克风" : "停止共享声音";
        public string ActionName => $"{Action} · {Name}";
    }
}
