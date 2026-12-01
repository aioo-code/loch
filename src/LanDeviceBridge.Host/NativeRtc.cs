using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace LanDeviceBridge.Host;

internal static class NativeRtc
{
    // The field order matches rtcConfiguration in libdatachannel v0.25.0.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Configuration
    {
        public IntPtr IceServers;
        public int IceServersCount;
        public IntPtr ProxyServer;
        [MarshalAs(UnmanagedType.LPUTF8Str)]
        public string BindAddress;
        public int CertificateType;
        public IntPtr CertificatePemFile;
        public IntPtr KeyPemFile;
        public IntPtr KeyPemPass;
        public int IceTransportPolicy;
        [MarshalAs(UnmanagedType.I1)]
        public bool EnableIceTcp;
        [MarshalAs(UnmanagedType.I1)]
        public bool EnableIceUdpMux;
        [MarshalAs(UnmanagedType.I1)]
        public bool DisableAutoNegotiation;
        [MarshalAs(UnmanagedType.I1)]
        public bool ForceMediaTransport;
        public ushort PortRangeBegin;
        public ushort PortRangeEnd;
        public int Mtu;
        public int MaxMessageSize;
        [MarshalAs(UnmanagedType.I1)]
        public bool DisableFingerprintVerification;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StateCallback(int peer, int state, IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void TrackCallback(int peer, int track, IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FrameCallback(int track, IntPtr data, int size, IntPtr info, IntPtr user);

    private const string Library = "datachannel";

    private static readonly Lazy<bool> Available = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "datachannel.dll");
        if (!NativeLibrary.TryLoad(path, out var handle))
            return false;
        try
        {
            return NativeLibrary.TryGetExport(handle, "rtcSetH264Depacketizer", out _) &&
                   NativeLibrary.TryGetExport(handle, "rtcSetFrameCallback", out _);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    });

    internal static bool IsAvailable => Available.Value;

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcCreatePeerConnection(in Configuration configuration);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcDeletePeerConnection(int peer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetGatheringStateChangeCallback(int peer, StateCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetTrackCallback(int peer, TrackCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetRemoteDescription(int peer,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetLocalDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcGetLocalDescription(int peer, [Out] byte[] sdp, int size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetH264Depacketizer(int track, int separator);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcChainRtcpReceivingSession(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcSetFrameCallback(int track, FrameCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcRequestKeyframe(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int rtcDeleteTrack(int track);
}
