using System.Text.Json;

namespace OMTplay;

/// <summary>
/// Short event log, omtplay.log: start, connections, signal lost/back, audio device, errors. No periodic entries
/// (those are in video-stats.log). Below ~1 MB, one old file. Same as on Windows, in the Mac's folder for it.
/// </summary>
internal static class AppLog
{
    /// <summary>Settings and logs. FVP_DATA: another folder, for tests.</summary>
    public static readonly string Folder = Environment.GetEnvironmentVariable("FVP_DATA") is { Length: > 0 } f ? f
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Application Support/FastVideo OMT Player");
    private static readonly object Sync = new();
    private static string _lastError = "";
    public static bool ToConsole;

    public static void Write(string line) => Append("omtplay.log", line);

    /// <summary>The same error over and over (a loop that keeps trying) is written once.</summary>
    public static void Error(string where, Exception ex)
    {
        string text = $"{where}: {ex.GetType().Name}: {ex.Message}";
        lock (Sync)
        {
            if (text == _lastError) return;
            _lastError = text;
        }
        Write("ERROR " + text);
    }

    public static void Append(string file, string line)
    {
        try
        {
            string path = Path.Combine(Folder, file);
            lock (Sync)
            {
                if (ToConsole) Console.WriteLine(line);
                Directory.CreateDirectory(Folder);
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 1_000_000) File.Move(path, path + ".old", true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch { /* a log that cannot be written must never stop the player */ }
    }
}

/// <summary>User settings (settings.json). The names are those of the Windows version.</summary>
internal sealed class Settings
{
    public int OmtQualityPreference { get; set; }
    public bool NdiLowBandwidth { get; set; }
    public string ApiPassword { get; set; } = "";
    public bool ApiEnabled { get; set; }
    public int ApiPort { get; set; } = 25901;
    public string StartSourceName { get; set; } = "";
    public int AudioSelection { get; set; }
    public bool StartFullscreen { get; set; }
    public int SelectedSource { get; set; } = 1;

    public static Settings Default { get; private set; } = new();
    private static string FileName => Path.Combine(AppLog.Folder, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>A damaged file is put aside and does not stop the start.</summary>
    public static void Load()
    {
        if (!File.Exists(FileName)) return;
        try
        {
            Default = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName)) ?? new();
            Default.StartSourceName ??= "";
            Default.ApiPassword ??= "";
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", ex);
            try { File.Move(FileName, FileName + ".damaged", true); } catch (Exception move) { AppLog.Error("Settings", move); }
        }
    }

    /// <summary>Written beside the old file and then put in its place: power lost while saving leaves one of the two.</summary>
    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppLog.Folder);
            string temp = FileName + ".tmp";
            using (var s = new FileStream(temp, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                JsonSerializer.Serialize(s, Default, Options);
                s.Flush(true);
            }
            File.Move(temp, FileName, true);
        }
        catch (Exception ex) { AppLog.Error("Settings", ex); }
    }
}
