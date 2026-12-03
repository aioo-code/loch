using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LanDeviceBridge.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;
using Windows.Foundation;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private ChannelChat? composingChat;
    private string? composingChannel;
    private ChatMessage[] paintedMessages = [];
    private ChatTargetChoice[] targetChoices = [];
    private readonly Dictionary<Guid, BitmapImage> chatPhotos = [];
    private readonly List<WorkspaceAttachment> pendingAttachments = [];
    private TextBlock? chatDraftMeasure;
    private Guid chatDraftId;
    private bool selectingAttachments;
    private bool sendingWorkspaceMessage;
    private bool changingTargets;
    private string? remoteChatOrigin;
    private string? remoteChatNumber;
    private string[] remotePeople = [];
    private string[] remoteSessions = [];
    private Task? remoteChatInitialization;
    private bool switchingRemoteChannel;

    private void RefreshWorkspaceChat()
    {
        ApplyChannelPanes(ContentRoot.ActualWidth);
        if (remoteChatOrigin is not null)
        {
            NativeChatPanel.Visibility = Visibility.Collapsed;
            RemoteChatSurface.Visibility = Visibility.Visible;
            return;
        }
        RemoteChatSurface.Visibility = Visibility.Collapsed;
        NativeChatPanel.Visibility = Visibility.Visible;
        var current = workspaceRoom;
        var source = rosterSource;
        var local = options;
        if (current?.Number != composingChannel || source != composingChat)
        {
            composingChat = source;
            composingChannel = current?.Number;
            paintedMessages = [];
            targetChoices = [];
            ChannelMessages.ItemsSource = null;
            chatPhotos.Clear();
            ClearWorkspaceDraft();
            SetChatFeedback(string.Empty);
            ChatTarget.ItemsSource = null;
        }
        if (source is null || current is null || local is null)
        {
            ChatEmpty.Visibility = Visibility.Collapsed;
            ChatComposer.Visibility = Visibility.Collapsed;
            return;
        }

        var view = source.View(current.Number, local.LocalToken, true);
        UpdateWorkspaceTargets(view, source.CodexConfigured);
        ChatComposer.Visibility = view.Ended ? Visibility.Collapsed : Visibility.Visible;
        ChatEmpty.Text = view.Ended ? "频道已结束" : "暂无消息";
        ChatEmpty.Visibility = view.Messages.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (paintedMessages.SequenceEqual(view.Messages)) return;

        var scrollToEnd = paintedMessages.Length == 0 ||
            ChatHistoryScroll.ScrollableHeight - ChatHistoryScroll.VerticalOffset < 42;
        paintedMessages = view.Messages;
        ChannelMessages.ItemsSource = view.Messages.Select(message =>
        {
            BitmapImage? photo = null;
            if (message.PhotoType is not null && !chatPhotos.TryGetValue(message.Id, out photo) &&
                source.ReadPhoto(view.Number, message.Id, local.LocalToken, true, out _) is { } path)
            {
                photo = new BitmapImage { DecodePixelWidth = 560, UriSource = new Uri(path) };
                chatPhotos.Add(message.Id, photo);
            }
            var isOwn = message.Sender == view.Member;
            var attachments = new List<WorkspaceAttachment>();
            for (var i = 0; i < message.Attachments.Length; i++)
                if (source.ReadAttachment(view.Number, message.Id, i, local.LocalToken, true) is { } file)
                    attachments.Add(new(file.Name, file.Path));
            var original = photo?.UriSource is { IsFile: true } uri ? new WorkspaceAttachment("原始照片", uri.LocalPath) : null;
            return new WorkspaceMessage(
                $"{(isOwn ? "我" : message.Name)} · {message.At.ToLocalTime():HH:mm}", message.Text, photo, isOwn,
                original, attachments.ToArray(),
                message.Deliveries.Select(delivery => new WorkspaceReply(message.Id, delivery.Session,
                    delivery.Name, delivery.Reply, delivery.Error ?? DeliveryStatusText(delivery.Status),
                    source.CodexConfigured && !view.Ended && delivery.Status == "undelivered" &&
                        view.Sessions.Any(session => session.Id == delivery.Session)
                            ? Visibility.Visible : Visibility.Collapsed)).ToArray());
        }).ToArray();
        if (scrollToEnd) ScrollWorkspaceChat(view.Number);
    }

    private void UpdateWorkspaceTargets(ChatView view, bool configured)
    {
        var newChoices = new List<ChatTargetChoice> { new("channel", "仅频道") };
        if (configured && view.Sessions.Length > 0)
        {
            var previous = view.Previous.Select(id => view.Sessions.FirstOrDefault(session => session.Id == id)?.Name).ToArray();
            if (previous.Length > 0 && previous.All(name => name is not null))
                newChoices.Add(new("last", "沿用上次 · " + string.Join("、", previous)));
            newChoices.AddRange(view.Sessions.Select(session => new ChatTargetChoice(session.Id.ToString(), session.Name)));
            if (view.Sessions.Length > 1) newChoices.Add(new("all", "全部 Codex 会话"));
        }
        if (targetChoices.SequenceEqual(newChoices)) return;

        var selected = (ChatTarget.SelectedItem as ChatTargetChoice)?.Key;
        changingTargets = true;
        try
        {
            targetChoices = newChoices.ToArray();
            ChatTarget.ItemsSource = targetChoices;
            ChatTarget.SelectedItem = targetChoices.Length == 1 || selected is null ? targetChoices[0]
                : targetChoices.FirstOrDefault(choice => choice.Key == selected);
        }
        finally { changingTargets = false; }
        ChatTarget.Visibility = targetChoices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ChatInput.PlaceholderText = targetChoices.Length == 1 ? "发送到频道" : "输入消息";
        UpdateChatSendButton();
    }

    private void ChatDraftChanged(object sender, RoutedEventArgs args)
    {
        if (changingTargets || ChatSend is null) return;
        if (sender is TextBox input && input == ChatInput) UpdateChatInputLayout();
        chatDraftId = Guid.NewGuid();
        UpdateChatSendButton();
    }

    private void ChatInputRowSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.PreviousSize.Width != args.NewSize.Width) UpdateChatInputLayout();
    }

    private void UpdateChatInputLayout()
    {
        if (ChatInputRow.ActualWidth <= 0) return;
        var text = ChatInput.Text;
        var multiline = text.AsSpan().IndexOfAny('\r', '\n') >= 0;
        if (!multiline && text.Length > 0)
        {
            var measure = chatDraftMeasure ??= new TextBlock
            {
                FontFamily = ChatInput.FontFamily,
                FontSize = ChatInput.FontSize,
                FontWeight = ChatInput.FontWeight,
                FontStyle = ChatInput.FontStyle,
                FontStretch = ChatInput.FontStretch,
                CharacterSpacing = ChatInput.CharacterSpacing,
                IsTextScaleFactorEnabled = ChatInput.IsTextScaleFactorEnabled
            };
            measure.Text = text;
            measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // Test against the compact row so a wrap cannot undo the expansion that revealed more space.
            var compactTextWidth = ChatInputRow.ActualWidth - ChatAttach.Width - ChatSend.Width -
                2 * ChatInputRow.ColumnSpacing - ChatInput.Padding.Left - ChatInput.Padding.Right;
            multiline = measure.DesiredSize.Width > compactTextWidth;
        }
        if (multiline == (Grid.GetColumnSpan(ChatInput) == 3)) return;

        Grid.SetColumn(ChatInput, multiline ? 0 : 1);
        Grid.SetColumnSpan(ChatInput, multiline ? 3 : 1);
        Grid.SetRow(ChatAttach, multiline ? 1 : 0);
        Grid.SetRow(ChatSend, multiline ? 1 : 0);
        ChatInputRow.RowSpacing = multiline ? 4 : 0;
    }

    private void UpdateChatSendButton() => ChatSend.IsEnabled = !sendingWorkspaceMessage && !selectingAttachments &&
        composingChat is not null && ChatTarget.SelectedItem is ChatTargetChoice &&
        (!string.IsNullOrWhiteSpace(ChatInput.Text) || pendingAttachments.Count > 0);

    private void ClearWorkspaceDraft()
    {
        ChatInput.Text = "";
        pendingAttachments.Clear();
        RefreshWorkspaceAttachments();
    }

    private void RefreshWorkspaceAttachments()
    {
        ChatDraftAttachments.ItemsSource = pendingAttachments.ToArray();
        ChatAttachment.Visibility = pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        chatDraftId = Guid.NewGuid();
        UpdateChatSendButton();
    }

    private void SetChatFeedback(string message)
    {
        ChatFeedback.Text = message;
        ChatFeedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void AttachWorkspaceFiles(object sender, RoutedEventArgs args)
    {
        if (selectingAttachments || sendingWorkspaceMessage ||
            composingChat is not { } chat || composingChannel is not { } channel) return;
        selectingAttachments = true;
        ChatAttach.IsEnabled = false;
        UpdateChatSendButton();
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            foreach (var extension in ChatFiles.Policy.Extensions)
                picker.FileTypeFilter.Add(extension);
            var picked = await picker.PickMultipleFilesAsync();
            if (closed || composingChat != chat || composingChannel != channel || picked.Count == 0) return;
            var next = pendingAttachments.Concat(picked.Select(file =>
                new WorkspaceAttachment(ChatFiles.ValidateName(Path.GetFileName(file.Path)), file.Path, Received: false)))
                .DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            await Task.Run(() =>
            {
                var sizes = next.Select(file => new FileInfo(file.Path).Length).ToArray();
                ChatFiles.ValidateLimits(next.Length, sizes.DefaultIfEmpty().Max(), sizes.Sum());
            });
            if (closed || composingChat != chat || composingChannel != channel) return;
            pendingAttachments.Clear();
            pendingAttachments.AddRange(next);
            RefreshWorkspaceAttachments();
            SetChatFeedback(string.Empty);
        }
        catch (Exception error)
        {
            if (!closed && composingChat == chat && composingChannel == channel) SetChatFeedback(error.Message);
        }
        finally
        {
            selectingAttachments = false;
            if (!closed)
            {
                ChatAttach.IsEnabled = true;
                UpdateChatSendButton();
            }
        }
    }

    private void RemoveWorkspaceAttachment(object sender, RoutedEventArgs args)
    {
        if (sendingWorkspaceMessage || selectingAttachments || sender is not Button { Tag: WorkspaceAttachment file }) return;
        pendingAttachments.Remove(file);
        RefreshWorkspaceAttachments();
        SetChatFeedback(string.Empty);
    }

    private async void OpenWorkspaceAttachment(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: WorkspaceAttachment file }) return;
        try
        {
            var original = await Windows.Storage.StorageFile.GetFileFromPathAsync(file.Path);
            if (!closed && !await Windows.System.Launcher.LaunchFileAsync(original,
                    new Windows.System.LauncherOptions { TreatAsUntrusted = file.Received }))
                ShowWorkspaceError("系统未能打开附件。");
        }
        catch (Exception error)
        {
            if (!closed) ShowWorkspaceError(error.Message);
        }
    }

    private async void SendWorkspaceMessage(object sender, RoutedEventArgs args)
    {
        if (composingChat is not { } chat || composingChannel is not { } channel || options is not { } local ||
            ChatTarget.SelectedItem is not ChatTargetChoice target || !ChatSend.IsEnabled) return;
        var id = chatDraftId;
        var text = ChatInput.Text;
        var files = pendingAttachments.ToArray();
        sendingWorkspaceMessage = true;
        ChatAttach.IsEnabled = false;
        UpdateChatSendButton();
        try
        {
            var attachments = new List<ChatAttachmentUpload>();
            long total = 0;
            foreach (var item in files)
            {
                await using var file = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 8192, useAsync: true);
                var length = file.Length;
                total += length;
                ChatFiles.ValidateLimits(files.Length, length, total);
                var bytes = new byte[(int)length];
                await file.ReadExactlyAsync(bytes);
                if (closed || composingChat != chat || composingChannel != channel || id != chatDraftId) return;
                attachments.Add(new(item.Name, bytes));
            }
            chat.SubmitFromDesktop(channel, local.LocalToken, id, text, target.Key, null, attachments);
            ClearWorkspaceDraft();
            SetChatFeedback(string.Empty);
            RefreshWorkspaceChat();
            if (target.Key != "channel")
                ChatTarget.SelectedItem = targetChoices.FirstOrDefault(choice => choice.Key == "last");
            ScrollWorkspaceChat(channel);
        }
        catch (Exception error)
        {
            if (!closed && composingChat == chat && composingChannel == channel) SetChatFeedback(error.Message);
        }
        finally
        {
            sendingWorkspaceMessage = false;
            if (!closed)
            {
                ChatAttach.IsEnabled = true;
                UpdateChatSendButton();
            }
        }
    }

    private void RetryWorkspaceDelivery(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: WorkspaceReply reply } || composingChat is not { } chat ||
            composingChannel is not { } channel || options is not { } local) return;
        try
        {
            chat.RetryFromDesktop(channel, local.LocalToken, reply.Message, reply.Session);
            SetChatFeedback(string.Empty);
            RefreshWorkspaceChat();
        }
        catch (Exception error) { SetChatFeedback(error.Message); }
    }

    private void MaintainWorkspaceChatPosition(object sender, SizeChangedEventArgs args)
    {
        if (composingChannel is { } room && args.PreviousSize.Height != args.NewSize.Height &&
            ChatHistoryScroll.ExtentHeight - args.PreviousSize.Height - ChatHistoryScroll.VerticalOffset < 42)
            ScrollWorkspaceChat(room);
    }

    private void ScrollWorkspaceChat(string room) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!closed && composingChannel == room)
            ChatHistoryScroll.ChangeView(null, ChatHistoryScroll.ScrollableHeight, null, true);
    });

    private async Task ShowRemoteChatAsync(Uri destination)
    {
        var origin = destination.GetLeftPart(UriPartial.Authority);
        remoteChatOrigin = origin;
        remoteChatNumber = null;
        remotePeople = [];
        remoteSessions = [];
        if (selectedService?.Origin != origin) SelectChannel(null);
        ShowChannelPage();
        showCompactChat = true;
        ApplyWorkbenchLayout(ContentRoot.ActualWidth);
        RefreshWorkspaceChat();
        remoteChatInitialization ??= InitializeRemoteChatAsync();
        await remoteChatInitialization;
        if (closed || remoteChatOrigin != origin) return;
        var target = new UriBuilder(destination) { Query = "layout=panel" + (channelNumber is null ? "" : "&room=" + channelNumber) };
        RemoteChatSurface.Source = target.Uri;
    }

    private async Task InitializeRemoteChatAsync()
    {
        await RemoteChatSurface.EnsureCoreWebView2Async();
        if (closed) return;
        var core = RemoteChatSurface.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.NavigationStarting += (_, args) => args.Cancel = args.Uri != "about:blank" && !IsRemoteChatPage(args.Uri);
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.ServerCertificateErrorDetected += (_, error) =>
        {
            if (!IsRemoteChatPage(error.RequestUri)) return;
            var server = services.FirstOrDefault(peer => peer.Origin == remoteChatOrigin);
            if (server is null) return;
            using var leaf = X509Certificate2.CreateFromPem(error.ServerCertificate.ToPemEncoding());
            if (string.Equals(leaf.GetCertHashString(HashAlgorithmName.SHA256), server.Fingerprint,
                StringComparison.OrdinalIgnoreCase))
                error.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
        };
        core.WebMessageReceived += OnRemoteChatMessage;
        SyncRemoteChatTheme();
    }

    private bool IsRemoteChatPage(string url) =>
        remoteChatOrigin is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.GetLeftPart(UriPartial.Authority) == remoteChatOrigin && uri.AbsolutePath == "/codex";

    private void OnRemoteChatMessage(CoreWebView2 _, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsRemoteChatPage(args.Source)) return;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var item = document.RootElement;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("number", out var id) || id.ValueKind != JsonValueKind.String ||
                CollaborationChannels.NormalizeNumber(id.GetString()) is not { } number) return;
            if (type.GetString() == "loch-channel-selected")
            {
                if (remoteChatNumber != number)
                {
                    remotePeople = [];
                    remoteSessions = [];
                }
                remoteChatNumber = number;
                RefreshChannelWorkspace();
            }
            else if (type.GetString() == "loch-channel-roster" && number == remoteChatNumber)
            {
                remotePeople = ReadRemoteRosterNames(item, "people");
                remoteSessions = ReadRemoteRosterNames(item, "sessions");
                RefreshWorkspaceRoster();
            }
        }
        catch (JsonException) { }
    }

    private static string[] ReadRemoteRosterNames(JsonElement item, string key) =>
        item.TryGetProperty(key, out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String)
                .Select(entry => entry.GetString()!.Trim())
                .Where(name => name.Length is > 0 and <= 48 && !name.Any(char.IsControl)).ToArray()
            : [];

    private void ResolveRemoteWorkspaceChannel()
    {
        if (switchingRemoteChannel || remoteChatNumber is not { } number ||
            services.FirstOrDefault(peer => peer.Origin == remoteChatOrigin) is not { } service ||
            selectedService == service && channelNumber == number) return;
        switchingRemoteChannel = true;
        try
        {
            if (selectedService != service) JoinService(service);
            SelectChannel(number);
        }
        finally { switchingRemoteChannel = false; }
    }

    private void CloseRemoteChat()
    {
        if (remoteChatOrigin is null) return;
        remoteChatOrigin = null;
        remoteChatNumber = null;
        remotePeople = [];
        remoteSessions = [];
        if (RemoteChatSurface.CoreWebView2 is { } core) core.Navigate("about:blank");
        RefreshWorkspaceChat();
        RefreshWorkspaceRoster();
    }

    private void SyncRemoteChatTheme()
    {
        if (RemoteChatSurface?.CoreWebView2 is not { } core) return;
        core.Profile.PreferredColorScheme = ContentRoot.ActualTheme == ElementTheme.Dark
            ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
    }

    private static string DeliveryStatusText(string status) => status switch
    {
        "queued" => "排队中",
        "sending" => "发送中",
        "running" => "处理中",
        "approval" => "等待确认",
        "completed" => "已完成",
        "undelivered" => "未送达",
        "uncertain" => "待确认",
        _ => "处理失败"
    };

    private sealed record ChatTargetChoice(string Key, string Label);
    public sealed record WorkspaceReply(Guid Message, Guid Session, string Name, string? Reply, string Status, Visibility RetryVisibility)
    {
        public Visibility ReplyVisibility => Reply is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility StatusVisibility => Reply is null ? Visibility.Visible : Visibility.Collapsed;
    }

    public sealed record WorkspaceAttachment(string Name, string Path, bool Received = true)
    {
        public string OpenLabel => $"打开附件 {Name}";
        public string RemoveLabel => $"移除附件 {Name}";
    }

    public sealed record WorkspaceMessage(string Header, string Text, BitmapImage? Photo, bool IsOwn,
        WorkspaceAttachment? OriginalPhoto, WorkspaceAttachment[] Attachments, WorkspaceReply[] Replies)
    {
        public HorizontalAlignment Alignment => IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        public Thickness Indent => IsOwn ? new Thickness(24, 0, 0, 0) : new Thickness(0, 0, 24, 0);
        public Thickness BodyPadding => IsOwn ? new Thickness(10, 6, 10, 6) : new Thickness(0);
        public Visibility BubbleVisibility => IsOwn ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TextVisibility => Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility PhotoVisibility => Photo is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AttachmentVisibility => Attachments.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
