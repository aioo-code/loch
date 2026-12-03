using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private const int VideosPerPage = 4;
    private readonly List<VideoTile> videoTiles = [];
    private readonly List<Guid> mosaicOrder = [];
    private readonly HashSet<FlyoutBase> openVideoFlyouts = [];
    private int videoPage;
    private int videoPageCount;
    private int mosaicSize;
    private bool videoPointerOver;
    private bool videoOverlayVisible;

    private void InitializeVideoOverlay()
    {
        var handler = new PointerEventHandler(VideoPointerChanged);
        VideoStage.AddHandler(UIElement.PointerEnteredEvent, handler, true);
        VideoStage.AddHandler(UIElement.PointerMovedEvent, handler, true);
        VideoStage.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(VideoPointerExited), true);
        VideoStage.GotFocus += (_, _) => UpdateVideoOverlay();
        VideoStage.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(UpdateVideoOverlay);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) SetVideoPointerOver(false);
        };
        TrackVideoFlyout(VideoOptionsButton.Flyout);
        TrackVideoFlyout(LegacyDeviceButton.Flyout);
    }

    private void TrackVideoFlyout(FlyoutBase flyout)
    {
        flyout.Opened += (_, _) =>
        {
            openVideoFlyouts.Add(flyout);
            UpdateVideoOverlay();
        };
        flyout.Closed += (_, _) =>
        {
            openVideoFlyouts.Remove(flyout);
            UpdateVideoOverlay();
        };
    }

    private void VideoPointerChanged(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(VideoStage).Position;
        var inside = point.X >= 0 && point.X < VideoStage.ActualWidth &&
            point.Y >= 0 && point.Y < VideoStage.ActualHeight;
        if (inside != videoPointerOver) SetVideoPointerOver(inside);
    }

    private void VideoPointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (args.OriginalSource is Grid grid && grid == VideoStage) SetVideoPointerOver(false);
        else VideoPointerChanged(sender, args);
    }

    private void SetVideoPointerOver(bool inside)
    {
        videoPointerOver = inside;
        UpdateVideoOverlay();
    }

    private bool VideoHasKeyboardFocus()
    {
        if (FocusManager.GetFocusedElement(ContentRoot.XamlRoot) is not Control { FocusState: FocusState.Keyboard } focused)
            return false;
        for (DependencyObject? element = focused; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element == VideoStage) return true;
        return false;
    }

    private void UpdateVideoOverlay()
    {
        if (closed || ContentRoot.XamlRoot is null) return;
        var hasTools = VideoToolbar.Visibility == Visibility.Visible || LegacyDeviceButton.Visibility == Visibility.Visible ||
            CallActions.Visibility == Visibility.Visible || CallInfo.Visibility == Visibility.Visible;
        var visible = hasTools && ChannelPage.Visibility == Visibility.Visible && ChannelBody.Visibility == Visibility.Visible &&
            VideoStage.Visibility == Visibility.Visible &&
            (activeCall is not null || videoPointerOver || openVideoFlyouts.Count > 0 || VideoHasKeyboardFocus());
        if (visible == videoOverlayVisible) return;
        videoOverlayVisible = visible;
        VideoOverlay.Opacity = visible ? 1 : 0;
        VideoOverlay.IsHitTestVisible = visible;
        foreach (var tile in videoTiles) tile.SetOverlayVisible(visible);
    }

    private void ToggleVideoLayout(object sender, RoutedEventArgs args) =>
        SetVideoLayout(MultiPreviewToggle.IsChecked == true);

    private void SetVideoLayout(bool multiple)
    {
        multiVideo = multiple;
        videoPage = 0;
        applyingPreferences = true;
        try
        {
            MultiPreviewToggle.IsChecked = multiple;
            VideoLayoutPicker.SelectedIndex = multiple ? 1 : 0;
        }
        finally { applyingPreferences = false; }
        SaveSession();
        RefreshPreview();
    }

    private void ChangeVideoPage(object sender, RoutedEventArgs args)
    {
        if (videoPageCount <= 1) return;
        videoPage = (videoPage + 1) % videoPageCount;
        RefreshPreview();
    }

    private void UpdateVideoToolbar(DeviceItem? item)
    {
        var shareCount = lastDevices.Count(device => device.Sharing);
        var showLayout = shareCount > 1 || shareCount == 1 && item?.Sharing != true;
        var showRotation = !multiVideo && item?.Sharing == true;
        var showOptions = showRotation || item?.IsPaired == true;
        var hasLiveVideo = multiVideo ? shareCount > 0 : item?.Sharing == true;
        var showFullscreen = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
            || hasLiveVideo;
        MultiPreviewToggle.Visibility = showLayout ? Visibility.Visible : Visibility.Collapsed;
        RotateButton.Visibility = showRotation ? Visibility.Visible : Visibility.Collapsed;
        VideoOptionsButton.Visibility = showOptions ? Visibility.Visible : Visibility.Collapsed;
        ExpandPreviewButton.Visibility = showFullscreen ? Visibility.Visible : Visibility.Collapsed;
        VideoToolbar.Visibility = showLayout || showOptions || showFullscreen ? Visibility.Visible : Visibility.Collapsed;
        VideoTelemetry.Visibility = hasLiveVideo ? Visibility.Visible : Visibility.Collapsed;
        UpdateVideoOverlay();
    }

    private bool RefreshVideoStage()
    {
        if (ChannelPage.Visibility != Visibility.Visible || VideoStage.Visibility != Visibility.Visible)
        {
            StopVideoPreviews();
            return true;
        }

        var sources = multiVideo ? lastDevices.Where(item => item.Sharing).OrderBy(item => item.Name)
            .ThenBy(item => item.Device.Id).ToArray() : [];
        if (sources.Length == 0)
        {
            foreach (var tile in videoTiles) tile.Stop();
            MultiVideoFrame.Visibility = Visibility.Collapsed;
            SingleVideoFrame.Visibility = Visibility.Visible;
            NextVideoPage.Visibility = Visibility.Collapsed;
            return false;
        }

        cameraPreview.Stop();
        SingleVideoFrame.Visibility = Visibility.Collapsed;
        PreviewMetrics.Visibility = Visibility.Collapsed;
        MultiVideoFrame.Visibility = Visibility.Visible;
        videoPageCount = (sources.Length + VideosPerPage - 1) / VideosPerPage;
        videoPage = Math.Clamp(videoPage, 0, videoPageCount - 1);
        NextVideoPage.Visibility = videoPageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviewStatus.Visibility = Visibility.Visible;
        PreviewStatus.Text = videoPageCount > 1
            ? $"{sources.Length} 路直播 · 第 {videoPage + 1} / {videoPageCount} 组"
            : $"{sources.Length} 路直播";

        var page = sources.Skip(videoPage * VideosPerPage).Take(VideosPerPage).ToArray();
        UpdateVideoTiles(page);
        return true;
    }

    private void UpdateVideoTiles(DeviceItem[] page)
    {
        var current = page.ToDictionary(item => item.Device.Id);
        mosaicOrder.RemoveAll(id => !current.ContainsKey(id));
        if (mosaicOrder.Count == 0 && Devices.SelectedItem is DeviceItem selected && current.ContainsKey(selected.Device.Id))
            mosaicOrder.Add(selected.Device.Id);
        foreach (var item in page)
            if (!mosaicOrder.Contains(item.Device.Id)) mosaicOrder.Add(item.Device.Id);
        foreach (var tile in videoTiles)
            if (tile.DeviceId is Guid id && !current.ContainsKey(id)) tile.Stop();

        var split = page.Length >= 3;
        ConfigureVideoGrid(page.Length);
        for (var slot = 0; slot < mosaicOrder.Count; slot++)
        {
            var id = mosaicOrder[slot];
            var tile = videoTiles.Find(existing => existing.DeviceId == id) ??
                videoTiles.Find(existing => existing.DeviceId is null) ?? AddVideoTile();
            var primary = split && slot == 0;
            Grid.SetColumn(tile.Root, split ? (primary ? 1 : 0) : slot);
            Grid.SetRow(tile.Root, split && !primary ? slot - 1 : 0);
            Grid.SetRowSpan(tile.Root, primary ? page.Length - 1 : 1);
            tile.Show(IsLocalServiceSelected ? host : null, current[id], split && !primary);
        }
    }

    private VideoTile AddVideoTile()
    {
        var tile = new VideoTile(FocusVideo, PromoteVideo, (Style)ContentRoot.Resources["VideoTileOverlayButton"]);
        tile.Root.Style = (Style)ContentRoot.Resources["VideoTileStyle"];
        tile.SetTheme(ContentRoot.ActualTheme);
        tile.SetOverlayVisible(videoOverlayVisible);
        TrackVideoFlyout(tile.OptionsFlyout);
        videoTiles.Add(tile);
        MultiVideoGrid.Children.Add(tile.Root);
        return tile;
    }

    private void ConfigureVideoGrid(int size)
    {
        if (mosaicSize == size) return;
        mosaicSize = size;
        MultiVideoGrid.ColumnDefinitions.Clear();
        MultiVideoGrid.RowDefinitions.Clear();
        MultiVideoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (size > 1)
            MultiVideoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(size >= 3 ? 2 : 1, GridUnitType.Star) });
        for (var i = 0; i < Math.Max(1, size - 1); i++)
            MultiVideoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
    }

    private void PromoteVideo(Guid device)
    {
        var slot = mosaicOrder.IndexOf(device);
        if (!multiVideo || mosaicOrder.Count < 3 || slot <= 0) return;
        (mosaicOrder[0], mosaicOrder[slot]) = (mosaicOrder[slot], mosaicOrder[0]);
        RefreshPreview();
    }

    private void FocusVideo(Guid device)
    {
        if (lastDevices.FirstOrDefault(item => item.Device.Id == device) is not { } selected) return;
        Devices.SelectedItem = selected;
        SetVideoLayout(false);
    }

    private void StopVideoPreviews()
    {
        cameraPreview.Stop();
        foreach (var tile in videoTiles) tile.Stop();
    }

    private void SyncVideoTheme()
    {
        cameraPreview.SetTheme(ContentRoot.ActualTheme);
        foreach (var tile in videoTiles) tile.SetTheme(ContentRoot.ActualTheme);
    }

    private sealed class VideoTile
    {
        private readonly CameraPreview preview;
        private readonly Button options;
        private readonly TextBlock name = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        public Guid? DeviceId { get; private set; }
        public Grid Root { get; } = new() { RowSpacing = 2 };
        public FlyoutBase OptionsFlyout => options.Flyout;

        public void SetTheme(ElementTheme theme) => preview.SetTheme(theme);

        public VideoTile(Action<Guid> focus, Action<Guid> promote, Style overlayStyle)
        {
            var surface = new WebView2 { Visibility = Visibility.Collapsed };
            var status = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 2, 8, 4) };
            var metrics = new TextBlock { Visibility = Visibility.Collapsed, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            var rotate = new Button { Content = "旋转画面", IsEnabled = false };
            preview = new CameraPreview(surface, status, metrics, rotate, () =>
            {
                if (DeviceId is Guid current) promote(current);
            });
            rotate.Click += (_, _) => preview.Rotate();
            var single = new Button { Content = "单独查看" };
            var flyout = new Flyout { Content = new StackPanel { Spacing = 8, Children = { single, rotate, metrics } } };
            single.Click += (_, _) =>
            {
                flyout.Hide();
                if (DeviceId is Guid current) focus(current);
            };
            options = new Button
            {
                Content = new FontIcon { Glyph = "\uE712", FontSize = 12 },
                Style = overlayStyle,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                Flyout = flyout
            };
            AutomationProperties.SetName(options, "此路画面选项");
            ToolTipService.SetToolTip(options, "此路画面选项");

            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            name.Margin = new Thickness(8, 4, 8, 3);
            Root.Children.Add(name);

            var frame = new Border { Child = surface,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
            Root.Children.Add(frame);
            Grid.SetRow(frame, 1);
            Root.Children.Add(options);
            Grid.SetRow(options, 1);
            Root.Children.Add(status);
            Grid.SetRow(status, 2);
        }

        public void SetOverlayVisible(bool visible)
        {
            options.Opacity = visible ? 1 : 0;
            options.IsHitTestVisible = visible;
        }

        public void Show(BridgeHost? host, DeviceItem item, bool promotable)
        {
            DeviceId = item.Device.Id;
            name.Text = item.Name;
            AutomationProperties.SetName(Root, $"{item.Name} 直播");
            Root.Visibility = Visibility.Visible;
            preview.SetPromotable(promotable);
            preview.Select(host, item.Device, item.Remote);
        }

        public void Stop()
        {
            DeviceId = null;
            preview.Stop();
            Root.Visibility = Visibility.Collapsed;
        }
    }
}
