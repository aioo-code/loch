using LanDeviceBridge.Host;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LanDeviceBridge_Desktop;

internal sealed class WindowsAudio(Action<bool, string> reportError) : IAsyncDisposable
{
    private readonly SemaphoreSlim changes = new(1);
    private WasapiRecorder? recorder;
    private AudioChannels? recordedSound;
    private readonly Dictionary<Guid, VoiceMonitor> monitors = [];
    private bool disposed;

    internal bool IsMonitoring(Guid device) =>
        monitors.TryGetValue(device, out var monitor) && !monitor.Playback.IsCompleted;

    internal async Task StopMonitoringAsync(Guid device)
    {
        await changes.WaitAsync();
        try
        {
            await StopVoiceAsync(device);
        }
        finally
        {
            changes.Release();
        }
    }

    internal async Task StartMonitoringAsync(AudioChannels audio, Guid device)
    {
        await changes.WaitAsync();
        try
        {
            if (disposed || IsMonitoring(device) || !audio.HasVoice(device)) return;
            await StopVoiceAsync(device);
            var lifetime = new CancellationTokenSource();
            monitors.Add(device, new(lifetime, PlayVoiceAsync(audio, device, lifetime)));
        }
        finally
        {
            changes.Release();
        }
    }

    private async Task PlayVoiceAsync(AudioChannels audio, Guid device, CancellationTokenSource lifetime)
    {
        var cancellation = lifetime.Token;
        try
        {
            var buffer = new BufferedWaveProvider(new WaveFormat(AudioChannels.SampleRate, 16, 1),
                TimeSpan.FromMilliseconds(160)) { DiscardOnBufferOverflow = true };
            await using var player = new WasapiPlayerBuilder().WithLatency(60).Build();
            void PlaybackStopped(object? sender, StoppedEventArgs args)
            {
                if (args.Exception is { } error)
                    reportError(true, error.Message);
                if (!cancellation.IsCancellationRequested)
                    lifetime.Cancel();
            }

            player.PlaybackStopped += PlaybackStopped;
            try
            {
                player.Init(buffer);
                player.Play();
                await foreach (var packet in audio.ReadVoiceAsync(device, cancellation).ConfigureAwait(false))
                {
                    if (buffer.BufferedBytes >= AudioChannels.VoicePacketBytes * 6)
                        buffer.ClearBuffer();
                    buffer.AddSamples(packet);
                }
            }
            finally
            {
                player.PlaybackStopped -= PlaybackStopped;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            reportError(true, error.Message);
        }
    }

    internal async Task<bool> SetSoundAsync(BridgeHost host, Guid device, bool enabled, Func<bool>? isCurrent = null)
    {
        await changes.WaitAsync();
        try
        {
            if (disposed || (isCurrent is not null && !isCurrent())) return false;
            var audio = host.Audio;
            if (!enabled)
            {
                audio.SetSoundAllowed(device, false);
                if (!audio.HasSoundGrants)
                    await StopSoundCaptureAsync();
                return true;
            }
            if (!IsOnline(host, device)) return false;

            if (recorder?.CaptureState == CaptureState.Stopped)
                await StopSoundCaptureAsync();
            if (recorder is null)
                await StartSoundCaptureAsync(audio);

            if (!disposed && IsOnline(host, device) && (isCurrent?.Invoke() ?? true))
            {
                audio.SetSoundAllowed(device, true);
                if (recorder?.CaptureState == CaptureState.Stopped || !IsOnline(host, device))
                    audio.SetSoundAllowed(device, false);
            }
            if (!audio.HasSoundGrants)
                await StopSoundCaptureAsync();
            return audio.IsSoundAllowed(device);
        }
        finally
        {
            changes.Release();
        }
    }

    private static bool IsOnline(BridgeHost host, Guid device) =>
        host.Devices.Snapshot().Any(item => item.Id == device && item.Online);

    private async Task StartSoundCaptureAsync(AudioChannels audio)
    {
        // Exclude our microphone monitor from the Windows mix sent back to the phone.
        var next = await new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
            .WithFormat(new WaveFormat(AudioChannels.SampleRate, 16, 2))
            .BuildAsync();
        var packet = new byte[AudioChannels.SoundPacketBytes];
        var offset = 0;
        next.DataAvailable += (data, _, _, _) =>
        {
            while (!data.IsEmpty)
            {
                var length = Math.Min(packet.Length - offset, data.Length);
                data[..length].CopyTo(packet.AsSpan(offset));
                offset += length;
                data = data[length..];
                if (offset != packet.Length) continue;
                audio.PublishSound(packet);
                packet = new byte[AudioChannels.SoundPacketBytes];
                offset = 0;
            }
        };
        next.RecordingStopped += (_, args) =>
        {
            if (args.Exception is not { } error) return;
            audio.StopSound();
            reportError(false, error.Message);
        };
        try
        {
            next.StartRecording();
            recorder = next;
            recordedSound = audio;
        }
        catch
        {
            await next.DisposeAsync();
            throw;
        }
    }

    internal async Task ReleaseUnusedAudioAsync()
    {
        if (recordedSound?.HasSoundGrants != false && !monitors.Values.Any(monitor => monitor.Playback.IsCompleted))
            return;
        await changes.WaitAsync();
        try
        {
            if (recordedSound?.HasSoundGrants == false)
                await StopSoundCaptureAsync();
            foreach (var (device, monitor) in monitors.ToArray())
            {
                if (monitor.Playback.IsCompleted)
                    await StopVoiceAsync(device);
            }
        }
        finally
        {
            changes.Release();
        }
    }

    private async Task StopSoundCaptureAsync()
    {
        var previous = recorder;
        recorder = null;
        recordedSound = null;
        if (previous is not null)
            await previous.DisposeAsync();
    }

    private async Task StopVoiceAsync(Guid device)
    {
        if (!monitors.Remove(device, out var monitor)) return;
        await monitor.Lifetime.CancelAsync();
        await monitor.Playback;
        monitor.Lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await changes.WaitAsync();
        try
        {
            recordedSound?.StopSound();
            foreach (var device in monitors.Keys.ToArray())
                await StopVoiceAsync(device);
            await StopSoundCaptureAsync();
        }
        finally
        {
            changes.Release();
        }
    }

    private sealed record VoiceMonitor(CancellationTokenSource Lifetime, Task Playback);
}
