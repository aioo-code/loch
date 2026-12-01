using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace LanDeviceBridge.Host;

internal sealed class VideoPeer : IDisposable
{
    private static readonly ConcurrentDictionary<int, VideoPeer> Peers = new();
    private static readonly ConcurrentDictionary<int, VideoPeer> Tracks = new();
    private static readonly NativeRtc.StateCallback Gathering = OnGathering;
    private static readonly NativeRtc.TrackCallback TrackOpened = OnTrack;
    private static readonly NativeRtc.FrameCallback FrameReceived = OnFrame;

    private readonly VideoStream stream;
    private readonly object state = new();
    private readonly int peer;
    private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int track = -1;
    private bool closed;

    internal VideoPeer(IPAddress address, VideoStream stream)
    {
        this.stream = stream;
        peer = Check(NativeRtc.rtcCreatePeerConnection(new NativeRtc.Configuration
        {
            BindAddress = address.ToString(),
            DisableAutoNegotiation = true,
        }), "create peer");
        Peers[peer] = this;
        try
        {
            Check(NativeRtc.rtcSetGatheringStateChangeCallback(peer, Gathering), "observe ICE");
            Check(NativeRtc.rtcSetTrackCallback(peer, TrackOpened), "observe tracks");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal async Task<string> AnswerAsync(string offer, CancellationToken cancellation)
    {
        Check(NativeRtc.rtcSetRemoteDescription(peer, LanVideoOffer(offer), "offer"), "set offer");
        Check(NativeRtc.rtcSetLocalDescription(peer, "answer"), "set answer");
        await gathered.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellation);

        var buffer = new byte[32768];
        var length = Check(NativeRtc.rtcGetLocalDescription(peer, buffer, buffer.Length), "read answer");
        if (length <= 1)
            throw new InvalidOperationException("WebRTC produced an empty answer.");

        return Encoding.UTF8.GetString(buffer, 0, length - 1);
    }

    internal void RequestKeyframe()
    {
        var current = Volatile.Read(ref track);
        if (current >= 0)
            NativeRtc.rtcRequestKeyframe(current);
    }

    private static string LanVideoOffer(string offer)
    {
        var lines = offer.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var media = lines.Where(line => line.StartsWith("m=", StringComparison.Ordinal)).ToArray();
        if (media.Length != 1 || !media[0].StartsWith("m=video ", StringComparison.Ordinal) ||
            !lines.Contains("a=sendonly") ||
            !lines.Any(line => line.StartsWith("a=rtpmap:", StringComparison.Ordinal) &&
                               line.EndsWith(" H264/90000", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Expected a send-only H.264 video offer.");

        // Keep local IPv4 host candidates. ICE can also learn a peer-reflexive candidate
        // from the browser's checks when it masks its host address with mDNS.
        // libdatachannel 0.25.0's receiving session emits receiver reports and REMB.
        // Mirroring transport-cc would make the browser expect feedback this receive chain never sends.
        return string.Join("\r\n", lines.Where(line =>
            !line.EndsWith(" transport-cc", StringComparison.Ordinal) &&
            !(line.StartsWith("a=extmap:", StringComparison.Ordinal) &&
              line.Contains("transport-wide-cc-extensions", StringComparison.Ordinal)) &&
            (!line.StartsWith("a=candidate:", StringComparison.Ordinal) || IsLanUdpCandidate(line)))) + "\r\n";
    }

    private static bool IsLanUdpCandidate(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 8 && fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) &&
               fields[6] == "typ" && fields[7] == "host" &&
               IPAddress.TryParse(fields[4], out var address) && BridgeOptions.IsLanAddress(address);
    }

    private static void OnGathering(int id, int value, IntPtr user)
    {
        const int gatheringComplete = 2;
        if (value == gatheringComplete && Peers.TryGetValue(id, out var owner))
            owner.gathered.TrySetResult();
    }

    private static void OnTrack(int id, int incoming, IntPtr user)
    {
        if (Peers.TryGetValue(id, out var owner) && owner.Attach(incoming))
            return;

        NativeRtc.rtcDeleteTrack(incoming);
    }

    private bool Attach(int incoming)
    {
        lock (state)
        {
            if (closed || track >= 0)
                return false;

            const int annexBStartCode = 1;
            try
            {
                Check(NativeRtc.rtcSetH264Depacketizer(incoming, annexBStartCode), "prepare H.264 track");
                Check(NativeRtc.rtcChainRtcpReceivingSession(incoming), "prepare RTCP");
                Tracks[incoming] = this;
                Check(NativeRtc.rtcSetFrameCallback(incoming, FrameReceived), "observe H.264 frames");
                Volatile.Write(ref track, incoming);
                return true;
            }
            catch (InvalidOperationException error)
            {
                Tracks.TryRemove(incoming, out _);
                gathered.TrySetException(error);
                return false;
            }
        }
    }

    private static void OnFrame(int id, IntPtr data, int size, IntPtr info, IntPtr user)
    {
        if (size is <= 0 or > 2 * 1024 * 1024 || !Tracks.TryGetValue(id, out var owner))
            return;

        var frame = new byte[size];
        Marshal.Copy(data, frame, 0, size);
        owner.stream.Publish(frame);
    }

    private static int Check(int result, string step) => result >= 0
        ? result
        : throw new InvalidOperationException($"WebRTC could not {step} ({result}).");

    public void Dispose()
    {
        int previous;
        lock (state)
        {
            if (closed)
                return;

            closed = true;
            previous = track;
            Volatile.Write(ref track, -1);
        }

        Peers.TryRemove(peer, out _);
        if (previous >= 0)
            Tracks.TryRemove(previous, out _);

        NativeRtc.rtcDeletePeerConnection(peer);
        if (previous >= 0)
            NativeRtc.rtcDeleteTrack(previous);
    }
}
