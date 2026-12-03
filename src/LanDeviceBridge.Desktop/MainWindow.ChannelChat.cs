using System.Net;
using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private string? managedChatNumber;

    private async Task OpenChannelMessagesAsync()
    {
        if (phoneEntryOpen || connectionHistoryOpen) return;
        var url = new TextBox
        {
            Header = "人员邀请链接或频道页",
            Text = selectedService is { } peer ? peer.Origin + "/codex" : string.Empty,
        };
        connectionHistoryOpen = true;
        RefreshServiceControls();
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = ContentRoot.XamlRoot, Title = "加入频道聊天", Content = url,
                PrimaryButtonText = "打开", CloseButtonText = "取消"
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var destination) || destination.Scheme != "https" ||
                !IPAddress.TryParse(destination.Host, out var address) || !BridgeOptions.IsLanAddress(address) ||
                destination.AbsolutePath != "/codex" || destination.UserInfo.Length != 0)
                throw new ArgumentException("请输入局域网 Loch 频道页或人员邀请链接。");
            await ShowRemoteChatAsync(destination);
        }
        catch (Exception error) { ShowWorkspaceError(error.Message); }
        finally
        {
            connectionHistoryOpen = false;
            if (!closed) RefreshServiceControls();
        }
    }

    private async void ManageChannelChat(object sender, RoutedEventArgs args)
    {
        if (phoneEntryOpen || connectionHistoryOpen) return;
        connectionHistoryOpen = true;
        RefreshServiceControls();
        try
        {
            if (host?.Chat is null)
            {
                var startResult = await new ContentDialog
                {
                    XamlRoot = ContentRoot.XamlRoot, Title = "频道管理", CloseButtonText = "关闭",
                    PrimaryButtonText = options is not null && host is null ? "开启本机服务" : string.Empty,
                    Content = new TextBlock { Text = "发送邀请需要开启本机服务。",
                        TextWrapping = TextWrapping.Wrap }
                }.ShowAsync();
                if (startResult == ContentDialogResult.Primary)
                    await ToggleLocalServiceAsync();
            }
            if (!closed && host?.Chat is { } chat)
            {
                if (IsLocalServiceSelected && channelNumber is { } current && !chat.Overview().Any(room => room.Number == current))
                    chat.OpenLocalChannel(current);
                var result = await ShowChannelChatDialogAsync(chat);
                if (result == ContentDialogResult.Primary && managedChatNumber is { } number)
                    OpenWorkspaceTab(number, local: true);
            }
        }
        catch (Exception error)
        {
            StartError.Message = error.Message;
            StartError.IsOpen = true;
        }
        finally
        {
            connectionHistoryOpen = false;
            if (!closed) RefreshServiceControls();
        }
    }

    private async Task<ContentDialogResult> ShowChannelChatDialogAsync(ChannelChat chat)
    {
        var room = new ComboBox { Header = "本机频道", DisplayMemberPath = "Number",
            PlaceholderText = "暂无频道", HorizontalAlignment = HorizontalAlignment.Stretch };

        var setup = new TextBlock
        {
            Text = chat.CodexConfigured
                ? "请将加入指令粘贴到从「Loch - Codex」打开的目标会话。"
                : "要邀请 Codex，请停止本机服务后从开始菜单打开「Loch - Codex」。",
            Visibility = chat.CodexConfigured ? Visibility.Collapsed : Visibility.Visible,
            TextWrapping = TextWrapping.Wrap
        };

        var ni = new Button { Content = "邀请人员" };
        var ai = new Button { Content = "邀请 Codex" };
        var inviteButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { ni, ai } };
        var shareText = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        var copy = new Button();
        var qr = new Image { Width = 132, Height = 132, HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(qr, "人员邀请二维码");
        var expiry = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var share = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed,
            Children = { shareText, copy, expiry, qr } };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(feedback,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var members = new ListView { MaxHeight = 152, ItemTemplate = (DataTemplate)ContentRoot.Resources["ChannelMemberTemplate"],
            SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(members, "频道成员及接收状态");
        var empty = new TextBlock { Text = "暂无成员", TextWrapping = TextWrapping.Wrap };
        var invites = new ComboBox { Header = "待使用邀请", DisplayMemberPath = nameof(ChatChoice.Name),
            PlaceholderText = "暂无待使用邀请", HorizontalAlignment = HorizontalAlignment.Stretch };
        var actions = new MenuFlyout();
        var history = new MenuFlyoutItem { Text = "查看记录" };
        var remove = new MenuFlyoutItem { Text = "移除选中成员" };
        var revoke = new MenuFlyoutItem { Text = "撤销选中邀请" };
        var end = new MenuFlyoutItem { Text = "结束频道" };
        var clear = new MenuFlyoutItem { Text = "清理归档" };
        foreach (var item in new[] { history, remove, revoke, end, clear }) actions.Items.Add(item);
        var more = new Button { Content = "频道操作", Flyout = actions };
        var content = new StackPanel { Spacing = 10, Children = { room, inviteButtons, setup, share, feedback,
            new TextBlock { Text = "成员", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, empty, members, invites, more } };
        var dialog = new ContentDialog
        {
            XamlRoot = ContentRoot.XamlRoot, Title = "频道管理", CloseButtonText = "关闭", PrimaryButtonText = "打开频道",
            Content = new ScrollViewer { Content = content, MaxHeight = 520 }
        };

        ChatOverview? selected = null;
        ChatOverview[] listedRooms = [];
        ChatInvitation? invitation = null;
        var readiness = new Dictionary<Guid, ChatSessionAvailability>();
        string? pendingClear = null;
        var updatingRoom = false;
        using var closing = new CancellationTokenSource();

        void Report(string text)
        {
            feedback.Text = text;
            feedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        void ClearInvitation()
        {
            invitation = null;
            if (chat.CodexConfigured) setup.Visibility = Visibility.Collapsed;
            share.Visibility = Visibility.Collapsed;
            shareText.Text = "";
            qr.Source = null;
            qr.Visibility = Visibility.Collapsed;
        }

        void UpdateMembers()
        {
            ChatChoice[] rows = selected is null ? [] :
                [.. selected.Sessions.Select(session => new ChatChoice(session.Id,
                        $"Codex · {session.Name}  {SessionAvailabilityText(readiness.GetValueOrDefault(session.Id), chat.CodexConfigured, selected.Ended)}")),
                 .. selected.Members.Select(member => new ChatChoice(member.Id, $"人员 · {member.Name}"))];
            ReplaceChoices(members, rows);
            empty.Text = selected?.Ended == true ? "频道已结束" : "暂无成员";
            empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            members.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            remove.IsEnabled = selected is { Ended: false } && members.SelectedItem is ChatChoice;
        }

        void ApplyRoom(ChatOverview? snapshot)
        {
            if (snapshot?.Number != selected?.Number)
            {
                managedChatNumber = snapshot?.Number;
                readiness = [];
                pendingClear = null;
                clear.Text = "清理归档";
                ClearInvitation();
                Report("");
            }
            selected = snapshot;
            var open = selected is { Ended: false };
            ni.IsEnabled = end.IsEnabled = open;
            dialog.IsPrimaryButtonEnabled = open;
            ai.IsEnabled = open && chat.CodexConfigured;
            history.IsEnabled = selected is not null;
            clear.IsEnabled = selected is { Ended: true };
            UpdateMembers();
            ReplaceChoices(invites, selected?.Invites.Select(x =>
                new ChatChoice(x.Id, $"{(x.Kind == "ai" ? "Codex" : "人员")} · {x.Expires.ToLocalTime():HH:mm} 到期")).ToArray() ?? []);
            revoke.IsEnabled = open && invites.SelectedItem is ChatChoice;
            if (invitation is { } current && selected?.Invites.All(x => x.Id != current.Id) != false)
            {
                ClearInvitation();
                if (chat.WasInviteRedeemed(current.Number, current.Id))
                    Report(current.Kind == "ai" ? "Codex 会话已加入频道。" : "受邀人员已加入频道。");
                else if (selected?.Ended == true)
                    Report("频道已结束，邀请已关闭。");
                else
                    Report(current.Expires <= DateTimeOffset.UtcNow ? "邀请已过期。" : "邀请已撤销。");
            }
        }

        void RefreshRooms(string? preferred)
        {
            var current = chat.Overview();
            var choice = current.FirstOrDefault(x => x.Number == preferred) ??
                current.FirstOrDefault(x => !x.Ended) ?? current.FirstOrDefault();
            if (!listedRooms.Select(x => (x.Number, x.Ended)).SequenceEqual(current.Select(x => (x.Number, x.Ended)))
                || (room.SelectedItem as ChatOverview)?.Number != choice?.Number)
            {
                updatingRoom = true;
                try
                {
                    listedRooms = current;
                    room.ItemsSource = current;
                    room.SelectedItem = choice;
                }
                finally { updatingRoom = false; }
            }
            ApplyRoom(choice);
        }

        async Task RefreshMembershipAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                do
                {
                    RefreshRooms(selected?.Number);
                    if (selected is { Ended: false, Sessions.Length: > 0 } current)
                    {
                        var statuses = await chat.CheckSessionsAsync(current.Sessions, closing.Token);
                        if (selected?.Number == current.Number && !closing.IsCancellationRequested)
                        {
                            readiness = statuses;
                            RefreshRooms(current.Number);
                        }
                    }
                } while (await timer.WaitForNextTickAsync(closing.Token));
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        }

        async Task InviteAsync(string kind)
        {
            if (selected is not { Ended: false } current) return;
            try
            {
                var generated = chat.Invite(current.Number, kind);
                RefreshRooms(current.Number);
                ClearInvitation();
                invitation = generated;
                var isCodex = kind == "ai";
                if (isCodex) setup.Visibility = Visibility.Visible;
                shareText.Header = isCodex ? "Codex 加入指令" : "人员邀请链接";
                shareText.Text = isCodex ? $"使用 $loch-channel 加入 Loch 频道：{generated.Url}" : generated.Url;
                copy.Content = isCodex ? "复制加入指令" : "复制邀请链接";
                expiry.Text = $"待使用 · {generated.Expires.ToLocalTime():HH:mm} 到期 · 一次有效";
                share.Visibility = Visibility.Visible;
                Report("");
                if (!isCodex)
                {
                    var image = await CreateQrAsync(generated.Url);
                    if (invitation?.Id == generated.Id)
                    {
                        qr.Source = image;
                        qr.Visibility = Visibility.Visible;
                    }
                }
            }
            catch (Exception error) { Report(error.Message); }
        }

        void Change(Action action)
        {
            try { action(); }
            catch (Exception error) { Report(error.Message); }
        }

        room.SelectionChanged += (_, _) =>
        {
            if (!updatingRoom) RefreshRooms((room.SelectedItem as ChatOverview)?.Number);
        };
        members.SelectionChanged += (_, _) => remove.IsEnabled = selected is { Ended: false } && members.SelectedItem is ChatChoice;
        invites.SelectionChanged += (_, _) => revoke.IsEnabled = selected is { Ended: false } && invites.SelectedItem is ChatChoice;
        ni.Click += async (_, _) => await InviteAsync("ni");
        ai.Click += async (_, _) => await InviteAsync("ai");
        copy.Click += (_, _) => Change(() =>
        {
            RefreshRooms(selected?.Number);
            if (invitation is not { } current) return;
            var data = new DataPackage();
            data.SetText(shareText.Text);
            Clipboard.SetContent(data);
            Report(current.Kind == "ai" ? "加入指令已复制。请粘贴到目标 Codex 会话。" : "人员邀请链接已复制。");
        });
        revoke.Click += (_, _) => Change(() =>
        {
            if (selected is { } current && invites.SelectedItem is ChatChoice item)
            { chat.Revoke(current.Number, item.Id); RefreshRooms(current.Number); Report("邀请已撤销。"); }
        });
        remove.Click += (_, _) => Change(() =>
        {
            if (selected is { } current && members.SelectedItem is ChatChoice item)
            { chat.Remove(current.Number, item.Id); RefreshRooms(current.Number); }
        });
        end.Click += (_, _) => Change(() =>
        {
            if (selected is { } current)
            { chat.End(current.Number); RefreshRooms(current.Number); Report($"频道 {current.Number} 已结束，记录保存在本机。"); }
        });
        clear.Click += (_, _) => Change(() =>
        {
            if (selected is not { Ended: true } current) return;
            if (pendingClear != current.Number)
            {
                pendingClear = current.Number;
                clear.Text = "确认清理归档";
                Report("清理本机频道记录。Codex 会话里的附件继续保留。");
                return;
            }
            chat.ClearArchive(current.Number);
            RefreshRooms(null);
            Report($"频道 {current.Number} 的归档已清理。");
        });
        history.Click += (_, _) => Change(() =>
        {
            if (selected is { } current && options is { } local)
                ShowChannelHistory(chat, current.Number, local.LocalToken);
        });

        RefreshRooms(IsLocalServiceSelected ? channelNumber ?? managedChatNumber : managedChatNumber);
        var refreshTask = RefreshMembershipAsync();
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            closing.Cancel();
            await refreshTask;
        }
    }

    private static void ReplaceChoices(Selector control, ChatChoice[] choices)
    {
        if (control.ItemsSource is ChatChoice[] previous && previous.SequenceEqual(choices)) return;
        var selected = control.SelectedItem as ChatChoice;
        control.ItemsSource = choices;
        control.SelectedItem = choices.FirstOrDefault(x => x.Id == selected?.Id);
    }

    private static string SessionAvailabilityText(ChatSessionAvailability status, bool configured, bool ended) =>
        ended ? "频道已结束" : !configured ? "Codex 接入未启用" : status switch
        {
            ChatSessionAvailability.Ready => "可接收图文",
            ChatSessionAvailability.Busy => "处理中 · 新消息等待",
            ChatSessionAvailability.Waiting => "等待 Codex 确认",
            ChatSessionAvailability.Offline => "离线 · 请打开会话",
            _ => "接收状态待确认"
        };

    private static void ShowChannelHistory(ChannelChat chat, string number, string token)
    {
        var records = chat.View(number, token, true).Messages;
        var window = new Window { Title = $"Loch · 频道 {number} 记录" };
        var list = new StackPanel { Padding = new Thickness(16), Spacing = 12 };
        if (records.Length == 0) list.Children.Add(new TextBlock { Text = "暂无消息。" });
        foreach (var item in records)
        {
            list.Children.Add(new TextBlock { Text = $"{item.Name} · {item.At.ToLocalTime():HH:mm}\n{item.Text}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            if (chat.ReadPhoto(number, item.Id, token, true, out _) is { } photo)
                list.Children.Add(new Image { MaxHeight = 220, HorizontalAlignment = HorizontalAlignment.Left,
                    Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(photo)) });
            foreach (var delivery in item.Deliveries)
                if (delivery.Reply is { } reply)
                    list.Children.Add(new TextBlock { Text = $"{delivery.Name}\n{reply}",
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }
        window.Content = new ScrollViewer { Content = list };
        window.Activate();
    }

    private sealed record ChatChoice(Guid Id, string Name);
}
