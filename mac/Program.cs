namespace OMTplay;

internal static class Program
{
    private static int Main(string[] args)
    {
        MacWindow.Connect();
        if (args is ["--test"]) { AppLog.ToConsole = true; return Tests.Run(); }

        Directory.CreateDirectory(AppLog.Folder);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("UNHANDLED EXCEPTION (program ends): " + e.ExceptionObject);
        // only one player per user: two would fight over the settings and the API port. The lock ends with the program.
        FileStream single;
        try { single = new FileStream(Path.Combine(AppLog.Folder, "player.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { AppLog.Write("another player is running, this one ends"); return 0; }

        AppLog.Write($"{Form1.AppTitle} {Form1.Version} start (macOS {Environment.OSVersion.Version})");
        Settings.Load();
        var player = new Form1();
        // FVP_TEST_JS=FILE: tests of the page - whenever the file is there, its script runs in the page and the file is removed
        if (Environment.GetEnvironmentVariable("FVP_TEST_JS") is { Length: > 0 } script)
            new Thread(() => { for (; ; Thread.Sleep(100)) if (File.Exists(script)) { var js = File.ReadAllText(script); File.Delete(script); MacWindow.OnMain(() => Native.fv_script(js)); } }) { IsBackground = true }.Start();
        Native.fv_run(1);   // ends the process itself (Form1.OnQuit has closed everything)
        GC.KeepAlive(player);
        GC.KeepAlive(single);
        return 0;
    }
}
