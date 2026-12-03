using System.Globalization;
using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private const double DockedWidth = 1010;
    private const double CompactWidth = 660;
    private string themeMode = "System";
    private bool applyingPreferences;
    private bool multiVideo;
    private int channelNumberLength = ChannelChat.DefaultChannelNumberLength;
    private bool compactChat;
    private bool showCompactChat;
    private NavigationViewPaneDisplayMode? drawerMode;
    private readonly HashSet<string> hiddenChannels = [];
    private WorkspaceTab[] drawerTabs = [];
    private ChatOverview? workspaceRoom;
    private ChannelChat? rosterSource;
    private ChatSession[] rosterSessions = [];
    private Dictionary<Guid, ChatSessionAvailability> rosterStatuses = [];
    private DateTimeOffset nextRosterCheck;
    private bool checkingRoster;
    private string[] rosterLines = [];
    private string[] avatarNames = [];

    private void LoadWorkbenchPreferences(DesktopSession session)
    {
        applyingPreferences = true;
        try
        {
            themeMode = session.Theme is "Light" or "Dark" ? session.Theme : "System";
            multiVideo = session.MultiVideo;
            channelNumberLength = session.ChannelNumberLength;
            foreach (var number in session.HiddenChannels ?? [])
                if (CollaborationChannels.NormalizeNumber(number) is { } normalized)
                    hiddenChannels.Add(normalized);
            if (channelNumber is not null) hiddenChannels.Remove(channelNumber);
            ThemePicker.SelectedIndex = themeMode switch { "Light" => 1, "Dark" => 2, _ => 0 };
            VideoLayoutPicker.SelectedIndex = multiVideo ? 1 : 0;
            ChannelNumberLengthPicker.ItemsSource = Enumerable.Range(1, ChannelChat.DefaultChannelNumberLength)
                .Select(length => $"{length} 位").ToArray();
            ChannelNumberLengthPicker.SelectedIndex = channelNumberLength - 1;
            MultiPreviewToggle.IsChecked = multiVideo;
            ApplyWindowTheme();
            ApplyWorkbenchLayout(ContentRoot.ActualWidth);
        }
        finally { applyingPreferences = false; }
    }

    private void ApplyWindowTheme()
    {
        ContentRoot.RequestedTheme = themeMode switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        SyncWindowTheme();
    }

    private void SyncWindowTheme()
    {
        var dark = ContentRoot.ActualTheme == ElementTheme.Dark;
        if (ExtendsContentIntoTitleBar)
        {
            AppWindow.TitleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            AppWindow.TitleBar.ButtonHoverForegroundColor = AppWindow.TitleBar.ButtonForegroundColor;
            AppWindow.TitleBar.ButtonPressedForegroundColor = AppWindow.TitleBar.ButtonForegroundColor;
        }
        SyncRemoteChatTheme();
        SyncVideoTheme();
    }

    private void AppearanceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (applyingPreferences || ThemePicker.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        themeMode = value;
        ApplyWindowTheme();
        SaveSession();
    }

    private void DefaultVideoLayoutChanged(object sender, SelectionChangedEventArgs args)
    {
        if (applyingPreferences || VideoLayoutPicker.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        SetVideoLayout(value == "Multiple");
    }

    private void ChannelNumberLengthChanged(object sender, SelectionChangedEventArgs args)
    {
        if (applyingPreferences || ChannelNumberLengthPicker.SelectedIndex < 0) return;
        channelNumberLength = ChannelNumberLengthPicker.SelectedIndex + 1;
        host?.Chat?.SetChannelNumberLength(channelNumberLength);
        SaveSession();
    }

    private void UpdateLayout(object sender, SizeChangedEventArgs args) => ApplyWorkbenchLayout(args.NewSize.Width);

    private void ApplyWorkbenchLayout(double width)
    {
        if (closed || width <= 0 || ChatRail is null || Workspace is null) return;
        var full = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        var mode = full || width < CompactWidth ? NavigationViewPaneDisplayMode.LeftMinimal :
            width < DockedWidth ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        if (drawerMode != mode)
        {
            drawerMode = mode;
            Workspace.PaneDisplayMode = mode;
            Workspace.IsPaneOpen = mode == NavigationViewPaneDisplayMode.Left;
        }
        compactChat = width < 870;
        ApplyChannelPanes(width);
        UpdateCaptionInset();
        if (cameraPreview is not null && options is not null) RefreshPreview();
    }

    private void ApplyChannelPanes(double width)
    {
        var full = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        var hasChat = workspaceRoom is not null || remoteChatOrigin is not null;
        var showChat = hasChat && !full && (!compactChat || showCompactChat);
        ChatToggleButton.Visibility = hasChat && compactChat && !full ? Visibility.Visible : Visibility.Collapsed;
        ChatToggleLabel.Text = showCompactChat ? "返回视频" : "聊天";
        ChatToggleIcon.Glyph = showCompactChat ? "\uE714" : "\uE8BD";
        ChatRail.Visibility = showChat ? Visibility.Visible : Visibility.Collapsed;
        VideoStage.Visibility = VideoControls.Visibility =
            compactChat && showChat ? Visibility.Collapsed : Visibility.Visible;
        var sideBySide = showChat && !compactChat;
        ChannelBody.ColumnDefinitions[1].Width = new GridLength(sideBySide ? Math.Clamp(width * .27, 258, 336) : 0);
        ChannelBody.ColumnSpacing = sideBySide ? 12 : 0;
        Grid.SetColumn(ChatRail, compactChat ? 0 : 1);
        UpdateChannelHeader();
        if (VideoStage.Visibility == Visibility.Collapsed) SetVideoPointerOver(false);
    }

    private void TogglePane(object sender, RoutedEventArgs args) => Workspace.IsPaneOpen = !Workspace.IsPaneOpen;

    private void ToggleChatPanel(object sender, RoutedEventArgs args)
    {
        showCompactChat = !showCompactChat;
        ApplyWorkbenchLayout(ContentRoot.ActualWidth);
    }

    private void SettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ShowSettingsPage();
    }

    private void ShowSettingsPage()
    {
        SettingsPage.Visibility = Visibility.Visible;
        ChannelPage.Visibility = Visibility.Collapsed;
        RefreshWorkspaceEntry();
        SetVideoPointerOver(false);
        Workspace.SelectedItem = SettingsItem;
        StopVideoPreviews();
        DismissCompactDrawer();
    }

    private void ShowChannelPage()
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        ChannelPage.Visibility = Visibility.Visible;
        RefreshWorkspaceEntry();
        DismissCompactDrawer();
    }

    private void BackToChannelPage(object sender, RoutedEventArgs args)
    {
        ShowChannelPage();
        RefreshStatus();
    }

    private void DismissCompactDrawer()
    {
        if (drawerMode != NavigationViewPaneDisplayMode.Left) Workspace.IsPaneOpen = false;
    }

    private async void WorkspaceItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer == SettingsItem) ShowSettingsPage();
        else if (args.InvokedItemContainer == JoinWorkspaceItem) await JoinWorkspaceAsync();
        else if (args.InvokedItemContainer == ManageWorkspaceItem) ManageChannelChat(this, new RoutedEventArgs());
        else if (args.InvokedItemContainer?.Tag is WorkspaceTab tab &&
                 (!tab.Local || !hiddenChannels.Contains(tab.Number)))
            OpenWorkspaceTab(tab.Number, tab.Local);
    }

    private void OpenWorkspaceTab(string number, bool local)
    {
        ShowChannelPage();
        showCompactChat = false;
        if (local && host is { } running && !IsLocalServiceSelected) JoinService(running.Service);
        if (local && IsLocalServiceSelected) CloseRemoteChat();
        if (local) hiddenChannels.Remove(number);
        SelectChannel(number);
        ApplyWorkbenchLayout(ContentRoot.ActualWidth);
        SaveSession();
        RefreshStatus();
    }

    private async void CreateWorkspaceChannel(object sender, RoutedEventArgs args)
    {
        if (closed || options is null || phoneEntryOpen || connectionHistoryOpen) return;
        try
        {
            if (host is null) await ToggleLocalServiceAsync();
            if (!closed && host?.Chat is { } chat) OpenWorkspaceTab(chat.Create(), local: true);
        }
        catch (Exception error) { ShowWorkspaceError(error.Message); }
    }

    private async void JoinEmptyChannel(object sender, RoutedEventArgs args) => await JoinWorkspaceAsync();

    private async Task JoinWorkspaceAsync()
    {
        if (phoneEntryOpen || connectionHistoryOpen) return;
        var number = new TextBox { Header = "直播频道号", PlaceholderText = "1 至 12 位数字", MaxLength = 12,
            Text = channelNumber ?? string.Empty };
        var dialog = new ContentDialog
        {
            XamlRoot = ContentRoot.XamlRoot, Title = "加入频道",
            Content = new StackPanel { Spacing = 8, Children =
            {
                number,
                new TextBlock { Text = selectedService is null ? "输入频道号前，请先从服务管理选择服务。" :
                    "收到人员邀请时，可用链接直接加入频道聊天。", TextWrapping = TextWrapping.Wrap }
            } },
            PrimaryButtonText = "加入直播", SecondaryButtonText = "使用人员邀请", CloseButtonText = "取消",
            IsPrimaryButtonEnabled = selectedService is not null && CollaborationChannels.NormalizeNumber(number.Text) is not null,
            DefaultButton = ContentDialogButton.Primary
        };
        number.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = selectedService is not null &&
            CollaborationChannels.NormalizeNumber(number.Text) is not null;
        connectionHistoryOpen = true;
        RefreshServiceControls();
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        finally { connectionHistoryOpen = false; RefreshServiceControls(); }
        if (result == ContentDialogResult.Secondary) { await OpenChannelMessagesAsync(); return; }
        if (result != ContentDialogResult.Primary || CollaborationChannels.NormalizeNumber(number.Text) is not { } joined) return;
        if (IsLocalServiceSelected && host?.Chat is { } chat && !chat.Overview().Any(room => room.Number == joined))
        {
            try { chat.OpenLocalChannel(joined); }
            catch (Exception error) { ShowWorkspaceError(error.Message); }
        }
        OpenWorkspaceTab(joined, IsLocalServiceSelected);
    }

    private void RefreshWorkspaceEntry()
    {
        var showWorkspace = channelNumber is not null || remoteChatOrigin is not null || lastDevices.Length > 0;
        EmptyChannel.Visibility = showWorkspace ? Visibility.Collapsed : Visibility.Visible;
        ChannelBody.Visibility = showWorkspace ? Visibility.Visible : Visibility.Collapsed;
        UpdateChannelHeader();
        if (!showWorkspace) SetVideoPointerOver(false);
        JoinWorkspaceItem.Visibility = showWorkspace || SettingsPage.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateChannelHeader()
    {
        ChannelHeader.Visibility = ChannelBody.Visibility == Visibility.Visible &&
            (WorkspaceChannelInfo.Visibility == Visibility.Visible || ChatToggleButton.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshChannelWorkspace()
    {
        if (closed || options is null) return;
        ResolveRemoteWorkspaceChannel();
        RefreshWorkspaceEntry();
        var rooms = host?.Chat?.Overview() ?? [];
        var number = channelNumber;
        var tabs = rooms.Where(room => !room.Ended && !hiddenChannels.Contains(room.Number))
            .OrderBy(room => room.Number).Select(room => new WorkspaceTab(room.Number, true)).ToList();
        if (number is not null && !tabs.Contains(new WorkspaceTab(number, IsLocalServiceSelected)))
            tabs.Insert(0, new WorkspaceTab(number, IsLocalServiceSelected));
        RefreshWorkspaceTabs(tabs.ToArray());
        var displayedNumber = remoteChatNumber ?? number;
        WorkspaceChannelInfo.Text = displayedNumber is null ? string.Empty :
            remoteChatNumber is not null && selectedService?.Origin != remoteChatOrigin ? "聊天已加入，等待发现现场服务。" :
            selectedService is null ? "等待所选服务恢复连接。" : string.Empty;
        WorkspaceChannelInfo.Visibility = WorkspaceChannelInfo.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        var source = IsLocalServiceSelected ? host?.Chat : null;
        var current = source is null ? null : rooms.FirstOrDefault(x => x.Number == number);
        if (rosterSource != source || workspaceRoom?.Number != current?.Number ||
            !rosterSessions.SequenceEqual(current?.Sessions ?? []))
        {
            rosterSource = source;
            rosterSessions = current?.Sessions ?? [];
            rosterStatuses = [];
            nextRosterCheck = default;
        }
        workspaceRoom = current;
        RefreshWorkspaceRoster();
        RefreshWorkspaceChat();
        if (current is { Ended: false, Sessions.Length: > 0 } && source?.CodexConfigured == true &&
            !checkingRoster && DateTimeOffset.UtcNow >= nextRosterCheck)
            CheckWorkspaceRoster(source, current.Number, current.Sessions);
    }

    private void RefreshWorkspaceTabs(WorkspaceTab[] tabs)
    {
        if (!drawerTabs.SequenceEqual(tabs))
        {
            drawerTabs = tabs;
            Workspace.MenuItems.Clear();
            foreach (var tab in tabs)
            {
                var label = $"频道 {tab.Number}";
                var close = new MenuFlyoutItem { Tag = tab, Text = "关闭标签" };
                AutomationProperties.SetName(close, $"关闭{label}标签");
                close.Click += CloseWorkspaceTab;
                var menu = new MenuFlyout();
                menu.Items.Add(close);
                var item = new NavigationViewItem { Tag = tab, ContextFlyout = menu,
                    Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                    Icon = new FontIcon { Glyph = "\uE8BD", FontSize = 15 } };
                AutomationProperties.SetName(item, label);
                Workspace.MenuItems.Add(item);
            }
        }
        Workspace.SelectedItem = SettingsPage.Visibility == Visibility.Visible ? SettingsItem :
            Workspace.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item =>
                item.Tag is WorkspaceTab tab && tab.Number == channelNumber && tab.Local == IsLocalServiceSelected);
    }

    private void CloseWorkspaceTab(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: WorkspaceTab tab }) return;
        if (tab.Local) hiddenChannels.Add(tab.Number);
        if (channelNumber == tab.Number && IsLocalServiceSelected == tab.Local)
        {
            if (!tab.Local) CloseRemoteChat();
            var fallback = drawerTabs.FirstOrDefault(other => other.Local == tab.Local && other.Number != tab.Number);
            SelectChannel(fallback?.Number);
        }
        SaveSession();
        RefreshStatus();
    }

    private void RefreshWorkspaceRoster()
    {
        var current = workspaceRoom;
        var isRemote = remoteChatOrigin is not null;
        var people = isRemote ? remotePeople :
            current?.Members.Where(member => member.Id != Guid.Empty).Select(member => member.Name).ToArray() ?? [];
        var sessions = isRemote ? remoteSessions : current?.Sessions.Select(session => session.Name).ToArray() ?? [];
        string[] names = [.. people, .. sessions];
        var codexLines = isRemote ? sessions.Select(name => $"{name} · Codex") :
            current?.Sessions.Select(session =>
                $"{session.Name} · Codex · {SessionAvailabilityText(rosterStatuses.GetValueOrDefault(session.Id),
                    rosterSource?.CodexConfigured == true, current.Ended)}") ?? [];
        string[] lines = [.. people.Select(name => $"{name} · 人员"), .. codexLines];
        if (!rosterLines.SequenceEqual(lines))
        {
            rosterLines = lines;
            ParticipantMembers.ItemsSource = lines;
        }
        ParticipantsButton.Visibility = channelNumber is null && remoteChatNumber is null ? Visibility.Collapsed : Visibility.Visible;
        ParticipantRoster.Visibility = current is not null || remoteChatNumber is not null ? Visibility.Visible : Visibility.Collapsed;
        ParticipantEmpty.Visibility = lines.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!avatarNames.SequenceEqual(names))
        {
            avatarNames = names;
            UpdateParticipantAvatars(names);
        }
    }

    private void UpdateParticipantAvatars(string[] names)
    {
        const int shown = 4;
        ParticipantAvatars.Children.Clear();
        var label = names.Length == 0 ? "参与者" : $"参与者 {names.Length}";
        AutomationProperties.SetName(ParticipantsButton, label);
        ToolTipService.SetToolTip(ParticipantsButton, label);
        if (names.Length == 0)
        {
            ParticipantAvatars.Children.Add(new FontIcon { Glyph = "\uE716", FontSize = 16 });
            return;
        }

        var template = (DataTemplate)ContentRoot.Resources["ParticipantAvatarTemplate"];
        var initials = names.Take(shown).Select(name => StringInfo.GetNextTextElement(name.Trim()).ToUpperInvariant());
        if (names.Length > shown)
            initials = initials.Append(names.Length - shown > 99 ? "99+" : $"+{names.Length - shown}");
        var index = 0;
        foreach (var initial in initials)
        {
            ParticipantAvatars.Children.Add(new ContentPresenter
            {
                Content = initial,
                ContentTemplate = template,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(index++ * 21, 0, 0, 0)
            });
        }
    }

    private async void CheckWorkspaceRoster(ChannelChat chat, string room, ChatSession[] sessions)
    {
        checkingRoster = true;
        try
        {
            var state = await chat.CheckSessionsAsync(sessions, CancellationToken.None);
            if (!closed && rosterSource == chat && workspaceRoom?.Number == room && rosterSessions.SequenceEqual(sessions))
            {
                rosterStatuses = state;
                nextRosterCheck = DateTimeOffset.UtcNow.AddSeconds(3);
                RefreshWorkspaceRoster();
            }
        }
        finally { checkingRoster = false; }
    }

    private void ShowWorkspaceError(string message)
    {
        StartError.Title = "频道操作失败";
        StartError.Message = message;
        StartError.IsOpen = true;
    }

    private sealed record WorkspaceTab(string Number, bool Local);
}
