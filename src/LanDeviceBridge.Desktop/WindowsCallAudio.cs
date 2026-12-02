using System.Threading.Channels;
using LanDeviceBridge.Host;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LanDeviceBridge_Desktop;

internal sealed class WindowsCallAudio(Guid id, CancellationToken connectionLifetime)
{
    private static readonly WaveFormat Format = new(AudioChannels.SampleRate, 16, 1);
    private readonly BufferedWaveProvider playback = new(Format, TimeSpan.FromMilliseconds(160))
    {
        DiscardOnBufferOverflow = true,
    };
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
    });
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionLifetime);
    private volatile bool muted;

    internal bool Muted { get => muted; set => muted = value; }
    internal Guid Id { get; } = id;
    internal void Stop()
    {
        try { lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void Receive(byte[] packet)
    {
        if (lifetime.IsCancellationRequested) return;
        if (playback.BufferedBytes >= AudioChannels.VoicePacketBytes * 6)
            playback.ClearBuffer();
        playback.AddSamples(packet);
    }

    internal async Task RunAsync(ChannelCallConnection connection, Task previous)
    {
        using (lifetime)
        {
            var cancellation = lifetime.Token;
            await previous.ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            using var enumerator = new MMDeviceEnumerator();
            using var speaker = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications);
            using var microphone = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            await using var player = new WasapiPlayerBuilder().WithDevice(speaker).WithLatency(60)
                .WithCategory(AudioStreamCategory.Communications).Build();
            await using var recorder = await new WasapiRecorderBuilder().WithDevice(microphone)
                .WithCommunicationsMode().WithFormat(Format).BuildAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            var packet = new byte[AudioChannels.VoicePacketBytes];
            var offset = 0;
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Stopped(object? _, StoppedEventArgs args) =>
                stopped.TrySetException(args.Exception ?? new InvalidOperationException("Windows 通话音频已停止。"));
            player.PlaybackStopped += Stopped;
            recorder.RecordingStopped += Stopped;
            recorder.DataAvailable += (data, _, _, _) =>
            {
                if (muted || cancellation.IsCancellationRequested)
                {
                    offset = 0;
                    return;
                }
                while (!data.IsEmpty)
                {
                    var length = Math.Min(packet.Length - offset, data.Length);
                    data[..length].CopyTo(packet.AsSpan(offset));
                    data = data[length..];
                    offset += length;
                    if (offset != packet.Length) continue;
                    outgoing.Writer.TryWrite(packet);
                    packet = new byte[AudioChannels.VoicePacketBytes];
                    offset = 0;
                }
            };
            try
            {
                player.Init(playback);
                player.Play();
                recorder.StartRecording();
                while (true)
                {
                    var pending = outgoing.Reader.ReadAsync(cancellation).AsTask();
                    if (await Task.WhenAny(pending, stopped.Task).ConfigureAwait(false) == stopped.Task)
                    {
                        lifetime.Cancel();
                        await stopped.Task.ConfigureAwait(false);
                    }
                    var next = await pending.ConfigureAwait(false);
                    if (!muted) await connection.AudioAsync(Id, next, cancellation).ConfigureAwait(false);
                }
            }
            finally
            {
                player.PlaybackStopped -= Stopped;
                recorder.RecordingStopped -= Stopped;
            }
        }
    }
}
