using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OMTplay;

/// <summary>The functions of libfvmac.dylib (native/*.mm) and where the libraries are.</summary>
internal static unsafe class Native
{
    private const string Lib = "fvmac";

    /// <summary>OMT and libfvmac: Contents/Frameworks in the app; while developing (bin/run) next to the program.</summary>
    public static string LibFolder { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../Frameworks")) is var f && Directory.Exists(f) ? f : AppContext.BaseDirectory;

    [ModuleInitializer]
    internal static void Init() => NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) =>
    {
        if (name == "Processing.NDI.Lib.x64.dll") return Ndi();
        var file = Path.Combine(LibFolder, name switch { Lib => "libfvmac.dylib", "libomt" => "libomt.dylib", _ => name });
        return File.Exists(file) ? NativeLibrary.Load(file) : IntPtr.Zero;
    });

    // NDI Tools for macOS installs no shared runtime: each of its programs carries its own copy.
    private static IntPtr _ndi;
    private static IntPtr Ndi()
    {
        if (_ndi != IntPtr.Zero) return _ndi;
        string[] candidates =
        [
            Path.Combine(Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V6") ?? "/usr/local/lib", "libndi.dylib"),
            "/usr/local/lib/libndi.dylib",
            "/Library/NDI SDK for Apple/lib/macOS/libndi.dylib",
            "/Applications/NDI Scan Converter.app/Contents/Frameworks/libndi.dylib",
            "/Applications/NDI Video Monitor.app/Contents/Frameworks/libndi_advanced.dylib",
            "/Applications/NDI Test Patterns.app/Contents/Frameworks/libndi_advanced.dylib",
            "/Applications/NDI Discovery.app/Contents/Frameworks/libndi_advanced.dylib",
        ];
        foreach (var path in candidates.Where(File.Exists))
            if (NativeLibrary.TryLoad(path, out var lib)) { AppLog.Write("NDI runtime: " + path); return _ndi = lib; }
        throw new DllNotFoundException("NDI is not installed on this Mac (NDI Tools from https://ndi.video)");
    }

    [DllImport(Lib)] private static extern void fv_free(IntPtr p);
    public static string? Take(IntPtr p) { if (p == IntPtr.Zero) return null; var s = Marshal.PtrToStringUTF8(p); fv_free(p); return s; }

    private const UnmanagedType U8 = UnmanagedType.LPUTF8Str;
    [DllImport(Lib)] public static extern void fv_init(delegate* unmanaged<IntPtr, void> message, delegate* unmanaged<IntPtr, void> log,
        delegate* unmanaged<int> mayQuit, delegate* unmanaged<IntPtr, byte**, long*, byte**, int> serve, delegate* unmanaged<IntPtr, void> run);
    [DllImport(Lib)] public static extern void fv_run(int withWindow);
    [DllImport(Lib)] public static extern void fv_quit();
    [DllImport(Lib)] public static extern void fv_main(IntPtr context);
    [DllImport(Lib)] public static extern void fv_post([MarshalAs(U8)] string json);
    [DllImport(Lib)] public static extern void fv_script([MarshalAs(U8)] string text);
    [DllImport(Lib)] public static extern int fv_ask([MarshalAs(U8)] string text, [MarshalAs(U8)] string buttons, int def, int warning);
    [DllImport(Lib)] public static extern void fv_open_url([MarshalAs(U8)] string url);
    [DllImport(Lib)] public static extern void fv_open_file([MarshalAs(U8)] string path);
    [DllImport(Lib)] public static extern void fv_awake(int on);
    [DllImport(Lib)] public static extern void fv_thread_high();

    [DllImport(Lib)] public static extern void fv_hole(double x, double y, double w, double h);
    [DllImport(Lib)] public static extern void fv_fullscreen(int on);
    [DllImport(Lib)] public static extern void fv_video_submit(IntPtr data, int w, int h, int stride, int rateN, int rateD, int interlaced);
    [DllImport(Lib)] public static extern void fv_video_clear();
    [DllImport(Lib)] public static extern void fv_video_stats(delegate* unmanaged<IntPtr, void> log);
    [DllImport(Lib)] public static extern void fv_video_counts(out double hz, out long presented, out long repeated, out long dropped);
    [DllImport(Lib)] public static extern uint fv_video_center();

    [DllImport(Lib)] public static extern int fv_audio_changes();
    [DllImport(Lib)] public static extern IntPtr fv_audio_open(int rate, out IntPtr text);
    [DllImport(Lib)] public static extern void fv_audio_write(IntPtr h, float* stereo, int frames);
    [DllImport(Lib)] public static extern int fv_audio_status(IntPtr h, out double levelMs, out int underruns, out int skips);
    [DllImport(Lib)] public static extern void fv_audio_close(IntPtr h);

    [DllImport(Lib)] public static extern IntPtr fv_ring_create(int rate);
    [DllImport(Lib)] public static extern void fv_ring_put(IntPtr r, float* s, int n);
    [DllImport(Lib)] public static extern void fv_ring_get(IntPtr r, float* s, int n);
    [DllImport(Lib)] public static extern double fv_ring_state(IntPtr r, out int underruns, out int skips);
    [DllImport(Lib)] public static extern void fv_ring_free(IntPtr r);
}
