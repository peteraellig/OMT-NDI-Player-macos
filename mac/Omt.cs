using System.Runtime.InteropServices;

// The names of libomtnet (the .NET library of the Windows version) that this program uses, on top of libomt.dylib.
// Struct layout: libomt.h.
namespace libomtnet;

[Flags] public enum OMTFrameType { None = 0, Metadata = 1, Video = 2, Audio = 4 }
[Flags] public enum OMTVideoFlags { None = 0, Interlaced = 1 }
public enum OMTPreferredVideoFormat { BGRA = 2 }
public enum OMTQuality { Default = 0, Low = 1, Medium = 50, High = 100 }

[StructLayout(LayoutKind.Sequential)]
public struct OMTMediaFrame
{
    public OMTFrameType Type;
    public long Timestamp;
    public int Codec, Width, Height, Stride;
    public OMTVideoFlags Flags;
    public int FrameRateN, FrameRateD;
    public float AspectRatio;
    public int ColorSpace, SampleRate, Channels, SamplesPerChannel;
    public IntPtr Data;
    public int DataLength;
    public IntPtr CompressedData;
    public int CompressedLength;
    public IntPtr FrameMetadata;
    public int FrameMetadataLength;
}

internal static class OmtNative
{
    private const string Dll = "libomt";
    [DllImport(Dll)] public static extern IntPtr omt_discovery_getaddresses(out int count);
    [DllImport(Dll)] public static extern IntPtr omt_receive_create([MarshalAs(UnmanagedType.LPUTF8Str)] string address, int frameTypes, int format, int flags);
    [DllImport(Dll)] public static extern void omt_receive_destroy(IntPtr instance);
    [DllImport(Dll)] public static extern IntPtr omt_receive(IntPtr instance, int frameTypes, int timeoutMilliseconds);
    [DllImport(Dll)] public static extern void omt_receive_setsuggestedquality(IntPtr instance, int quality);
    [DllImport(Dll)] public static extern void omt_receive_getvideostatistics(IntPtr instance, long[] stats);   // OMTStatistics: 16 x int64, [1] = bytes received
    [DllImport(Dll)] public static extern void omt_receive_getaudiostatistics(IntPtr instance, long[] stats);
}

public static class OMTDiscovery
{
    /// <summary>The names found so far; the first call starts the search. The strings belong to libomt until the next call.</summary>
    public static string[] GetAddresses()
    {
        var list = OmtNative.omt_discovery_getaddresses(out int count);
        var names = new List<string>();
        for (int i = 0; list != IntPtr.Zero && i < count; i++)
            if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list, i * IntPtr.Size)) is { Length: > 0 } name) names.Add(name);
        return names.ToArray();
    }
}

public sealed class OMTReceive : IDisposable
{
    private IntPtr _handle;
    private readonly long[] _stats = new long[16];

    public OMTReceive(string address, OMTFrameType types, OMTPreferredVideoFormat format)
    {
        _handle = OmtNative.omt_receive_create(address, (int)types, (int)format, 0);
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("Cannot create OMT receiver.");
    }

    /// <summary>The data stays valid until the next call for the same kind of frame.</summary>
    public bool Receive(OMTFrameType type, int timeoutMs, ref OMTMediaFrame frame)
    {
        var p = OmtNative.omt_receive(_handle, (int)type, timeoutMs);
        if (p == IntPtr.Zero) return false;
        frame = Marshal.PtrToStructure<OMTMediaFrame>(p);
        return true;
    }

    public void SetSuggestedQuality(OMTQuality quality) => OmtNative.omt_receive_setsuggestedquality(_handle, (int)quality);

    /// <summary>Video and sound since the connection was made.</summary>
    public long BytesReceived()
    {
        OmtNative.omt_receive_getvideostatistics(_handle, _stats);
        long bytes = _stats[1];
        OmtNative.omt_receive_getaudiostatistics(_handle, _stats);
        return bytes + _stats[1];
    }

    /// <summary>Only after the receive thread has ended.</summary>
    public void Dispose()
    {
        if (_handle != IntPtr.Zero) { OmtNative.omt_receive_destroy(_handle); _handle = IntPtr.Zero; }
    }
}
