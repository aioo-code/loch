using System.Net.WebSockets;
using System.Text.Json;
using LanDeviceBridge.Host;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace LanDeviceBridge_Desktop;

public sealed partial class MainWindow
{
    private CallLink? callLink;
    private ChannelCallSignal? activeCall;
    private string? callStatus;
    private bool sendingCall;

    private void RefreshCallConnection()
    {
        if (selectedService is not { } service || channelNumber is not { } number)
        {
            CloseCallLink();
            return;
        }
        if (callLink is { } previous && previous.Service == service && previous.Number == number) return;
        CloseCallLink();
        var link = new CallLink(service, number);
        callLink = link;
        link.Worker = WatchCallLinkAsync(link);
    }

    private async Task WatchCallLinkAsync(CallLink link)
    {
        try
        {
            using var connection = await ChannelCallConnection.OpenAsync(link.Service, link.Number,
                Environment.MachineName, link.Lifetime.Token);
            link.Connection = connection;
            await foreach (var frame in connection.ReadAsync(link.Lifetime.Token).ConfigureAwait(false))
            {
                if (frame.Audio is { } packet)
                {
                    var audio = Volatile.Read(ref link.Audio);
                    if (audio is not null && audio.Id == frame.CallId) audio.Receive(packet);
                }
                else if (frame.Signal is { } signal)
                    DispatcherQueue.TryEnqueue(() => OnCallSignal(link, signal));
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException or
            JsonException or ObjectDisposedException) { }
        finally
        {
            link.Cancel();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (callLink != link) return;
                var interrupted = activeCall is not null;
                CloseCallLink();
                if (interrupted) callStatus = "通话连接已断开。";
                if (!closed) RefreshCallControls();
            });
            StopAudio(link);
            await link.MediaWorker;
            link.Lifetime.Dispose();
        }
    }

    private void CloseCallLink()
    {
        var prior = callLink;
        if (prior is null) return;
        callLink = null;
        prior.Cancel();
        activeCall = null;
        callStatus = null;
        sendingCall = false;
    }

    private void OnCallSignal(CallLink link, ChannelCallSignal signal)
    {
        if (closed || callLink != link || link.Lifetime.IsCancellationRequested) return;
        sendingCall = false;
        switch (signal.Type)
        {
            case "ready":
                link.Ready = true;
                break;
            case "ringing":
                activeCall = signal;
                callStatus = null;
                break;
            case "incoming":
                activeCall = signal;
                callStatus = null;
                if (!AppWindow.IsVisible || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                    tray?.NotifyCall(signal.Name);
                break;
            case "active":
                if (signal.Id is not { } id || activeCall?.Id != id || link.Connection is not { } connection) break;
                activeCall = signal;
                var audio = new WindowsCallAudio(id, link.Lifetime.Token);
                Volatile.Write(ref link.Audio, audio);
                link.MediaWorker = PumpCallAudioAsync(link, audio, connection, link.MediaWorker, id);
                break;
            case "ended":
                if (signal.Id is not null && activeCall?.Id != signal.Id) break;
                StopAudio(link);
                activeCall = null;
                callStatus = signal.Reason switch
                {
                    "unavailable" => "现场暂时无法接听。",
                    "busy" => "对方正在通话。",
                    "declined" => "来电已拒绝。",
                    "timeout" => "无人接听。",
                    "disconnected" => "对方已断开。",
                    "cancelled" => "呼叫已取消。",
                    _ => callStatus ?? "通话已结束。",
                };
                break;
        }
        RefreshCallControls();
    }

    private async Task PumpCallAudioAsync(CallLink link, WindowsCallAudio audio, ChannelCallConnection connection,
        Task previous, Guid? id)
    {
        try { await audio.RunAsync(connection, previous).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (closed || callLink != link || activeCall?.Id != id) return;
                callStatus = $"无法使用通话音频：{error.Message}";
                await SendCallAsync(new ChannelCallSignal("end", id));
            });
        }
    }

    private static void StopAudio(CallLink link) => Interlocked.Exchange(ref link.Audio, null)?.Stop();

    private async Task SendCallAsync(ChannelCallSignal signal)
    {
        if (callLink is not { Ready: true, Connection: { } connection } link || sendingCall) return;
        sendingCall = true;
        RefreshCallControls();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(link.Lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            await connection.SignalAsync(signal, deadline.Token);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (callLink != link) return;
            CloseCallLink();
            callStatus = "无法发送通话操作，正在重连。";
            RefreshCallControls();
        }
    }

    private async void DialCall(object sender, RoutedEventArgs args)
    {
        if (activeCall is not null || Devices.SelectedItem is not DeviceItem { CallAvailable: true } item) return;
        callStatus = null;
        await SendCallAsync(new ChannelCallSignal("dial", Target: item.Device.Id));
    }

    private async void AnswerCall(object sender, RoutedEventArgs args)
    {
        if (activeCall is { Type: "incoming" } incoming)
            await SendCallAsync(new ChannelCallSignal("accept", incoming.Id));
    }

    private async void EndCall(object sender, RoutedEventArgs args)
    {
        if (activeCall is not { } current || callLink is not { } link) return;
        StopAudio(link);
        await SendCallAsync(new ChannelCallSignal("end", current.Id));
    }

    private void MuteCall(object sender, RoutedEventArgs args)
    {
        if (callLink?.Audio is not { } audio) return;
        audio.Muted = !audio.Muted;
        RefreshCallControls();
    }

    private void RefreshCallControls()
    {
        var target = Devices.SelectedItem as DeviceItem;
        var phase = activeCall?.Type;
        var canCall = channelNumber is not null && target?.CallAvailable == true;
        CallActions.Visibility = phase is not null || canCall ? Visibility.Visible : Visibility.Collapsed;
        CallTitle.Text = phase switch
        {
            "incoming" => "现场来电",
            "ringing" => "等待接听",
            "active" => "通话中",
            _ => string.Empty,
        };
        CallTitle.Visibility = phase is not null ? Visibility.Visible : Visibility.Collapsed;
        CallDetails.Text = activeCall is { } current
            ? callStatus ?? current.Name ?? string.Empty
            : callStatus ?? (canCall && callLink?.Ready != true ? "正在连接频道通话" : string.Empty);
        CallDetails.Visibility = CallDetails.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CallInfo.Visibility = phase is not null || CallDetails.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CallStart.Visibility = phase is null && canCall ? Visibility.Visible : Visibility.Collapsed;
        CallStart.IsEnabled = callLink?.Ready == true && !sendingCall && canCall;
        CallAnswer.Visibility = phase == "incoming" ? Visibility.Visible : Visibility.Collapsed;
        CallAnswer.IsEnabled = !sendingCall;
        CallEnd.Visibility = phase is null ? Visibility.Collapsed : Visibility.Visible;
        CallEndLabel.Text = phase switch { "incoming" => "拒绝", "ringing" => "取消呼叫", _ => "挂断" };
        CallEnd.IsEnabled = !sendingCall;
        CallMute.Visibility = phase == "active" ? Visibility.Visible : Visibility.Collapsed;
        CallMute.IsEnabled = callLink?.Audio is not null && !sendingCall;
        var microphoneMuted = callLink?.Audio?.Muted == true;
        CallMuteLabel.Text = microphoneMuted ? "打开麦克风" : "静音麦克风";
        CallMuteIcon.Glyph = microphoneMuted ? "\uE720" : "\uEC54";
        UpdateVideoOverlay();
    }

    private sealed class CallLink(ChannelPeer service, string number)
    {
        public ChannelPeer Service { get; } = service;
        public string Number { get; } = number;
        public CancellationTokenSource Lifetime { get; } = new();
        public ChannelCallConnection? Connection { get; set; }
        public bool Ready { get; set; }
        public WindowsCallAudio? Audio;
        public Task MediaWorker { get; set; } = Task.CompletedTask;
        public Task Worker { get; set; } = Task.CompletedTask;

        public void Cancel()
        {
            try { Lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
            StopAudio(this);
        }
    }
}
