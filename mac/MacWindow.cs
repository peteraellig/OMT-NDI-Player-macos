using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace OMTplay;

/// <summary>The program's window (native/app.mm). One per process; all On... methods run on the main thread.</summary>
internal abstract unsafe class MacWindow
{
    private static MacWindow? _one;
    private static readonly ConcurrentDictionary<string, (byte[] data, byte[] mime)> Pages = new();
    [ThreadStatic] private static byte* _served;

    /// <summary>For every mode, also the tests without a window (the native side logs and uses the main thread).</summary>
    public static void Connect() => Native.fv_init(&Message, &NativeLog, &MayQuit, &Serve, &RunAction);

    protected MacWindow() => _one = this;

    public static void OnMain(Action a) => Native.fv_main(GCHandle.ToIntPtr(GCHandle.Alloc(a)));

    protected abstract void OnMessage(string json);
    /// <summary>Ends everything; false = the program stays.</summary>
    protected abstract bool OnQuit();

    [UnmanagedCallersOnly] private static void RunAction(IntPtr c)
    {
        var h = GCHandle.FromIntPtr(c);
        var a = (Action)h.Target!;
        h.Free();
        try { a(); } catch (Exception e) { AppLog.Write("window: " + e); }
    }
    [UnmanagedCallersOnly] private static void Message(IntPtr s) { try { _one?.OnMessage(Marshal.PtrToStringUTF8(s)!); } catch (Exception e) { AppLog.Write("message: " + e); } }
    [UnmanagedCallersOnly] private static void NativeLog(IntPtr s) => AppLog.Write(Marshal.PtrToStringUTF8(s) ?? "");
    [UnmanagedCallersOnly] private static int MayQuit() { try { return _one?.OnQuit() != false ? 1 : 0; } catch (Exception e) { AppLog.Write("quit: " + e); return 1; } }
    /// <summary>Not written on the display thread: a slow disk must not cost a refresh.</summary>
    [UnmanagedCallersOnly] public static void VideoStats(IntPtr s) =>
        ThreadPool.UnsafeQueueUserWorkItem(static text => AppLog.Append("video-stats.log", text), Marshal.PtrToStringUTF8(s) ?? "", false);

    [UnmanagedCallersOnly] private static int Serve(IntPtr path, byte** data, long* length, byte** mime)
    {
        try
        {
            if (Page(Marshal.PtrToStringUTF8(path)!.TrimStart('/')) is not { } x) return 0;
            // the native side copies at once; the memory is kept until the next answer of this thread
            NativeMemory.Free(_served);
            _served = (byte*)NativeMemory.Alloc((nuint)(x.data.Length + x.mime.Length));
            x.data.CopyTo(new Span<byte>(_served, x.data.Length));
            x.mime.CopyTo(new Span<byte>(_served + x.data.Length, x.mime.Length));
            *data = _served; *length = x.data.Length; *mime = _served + x.data.Length;
            return 1;
        }
        catch (Exception e) { AppLog.Write("page: " + e.Message); return 0; }
    }

    private static (byte[] data, byte[] mime)? Page(string name)
    {
        if (Pages.TryGetValue(name, out var known)) return known;
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui/" + name);
        if (s == null) return null;
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return Pages[name] = (b, Encoding.UTF8.GetBytes((Path.GetExtension(name) switch { ".html" => "text/html; charset=utf-8", ".png" => "image/png", _ => "application/octet-stream" }) + "\0"));
    }
}
