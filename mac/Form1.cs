using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using libomtnet;

namespace OMTplay;

/// <summary>
/// The player: sources, connection, receive thread, state for the page. Follows Form1*.cs of the Windows version method by method
/// (same names, same texts, same times), with the page (ui/index.html) in place of the Windows Forms controls.
/// Everything here runs on the main thread, except what says receive thread.
/// </summary>
internal sealed class Form1 : MacWindow
{
    public const string AppTitle = "FastVideo OMT Player";
    private const string OmtPrefix = "[OMT] ", NdiPrefix = "[NDI] ";
    private const int SignalTimeoutMs = 2000;

    // the source field: list, chosen line (-1: none), text (an address can be typed)
    private string[] _items = [];
    private string[] _foundNow = [];        // without a connected source that is off
    private int _selected = -1;
    private string _text = "";

    private NdiDiscovery? _ndiDiscovery;
    private bool _omt;
    private Dictionary<string, NdiSource> _ndiSources = [];
    private OMTReceive? _receiver;
    private NdiReceiver? _ndiReceiver;
    private Thread? _rxThread;
    private CancellationTokenSource? _cts;
    private string? _connectedAddress;
    private readonly AudioOutput _audio = new();
    private volatile int _audioSelection;
    private bool _isFullscreen, _closing;
    private bool _autoConnectPending;
    private long _sourcesChangedAt;
    private string _notice = "";            // startup problem, shown beside the source count

    // receive thread -> window
    private readonly object _frameLock = new(), _meterLock = new();
    private string _resolution = "-", _timestamp = "-";
    private readonly float[] _inputPeaks = new float[8];
    private int _meterChannels;
    private volatile int _receivedChannels;
    private long _lastFrameTick;

    // Signal watch: both libraries connect again by themselves when a source comes back;
    // meanwhile the last picture stays and the state line says so.
    private long _connectedAt;
    private bool _hadSignal, _signalLost;

    private string _status = "searching sources...", _state = "\u25A0 DISCONNECTED", _bandwidth = "-";
    private bool _warning;

    private ApiServer? _api;
    private int _apiPort;
    private bool _executingApi;
    private volatile string _apiPassword = "";

    private readonly Timer _displayTimer, _discoveryTimer;
    private int _displayPending, _discoveryPending;

    private bool IsConnected => _receiver != null || _ndiReceiver != null;
    private string? Selected => _selected >= 0 && _selected < _items.Length ? _items[_selected] : null;

    public static string Version { get; } = typeof(Form1).Assembly.GetName().Version?.ToString() ?? "";

    public Form1()
    {
        _audioSelection = Math.Clamp(Settings.Default.AudioSelection, 0, 11);
        _displayTimer = new Timer(_ => Once(ref _displayPending, () => { _displayPending = 0; ShowNow(); }));
        _discoveryTimer = new Timer(_ => Once(ref _discoveryPending, () => { _discoveryPending = 0; RefreshSources(); }));
        OnMain(Load);
    }

    // A busy window gets no pile of timer calls.
    private static void Once(ref int pending, Action a) { if (Interlocked.Exchange(ref pending, 1) == 0) OnMain(a); }

    private void Load()
    {
        unsafe { Native.fv_video_stats(&VideoStats); }
        _autoConnectPending = Settings.Default.StartFullscreen;
        // Problems at the start are written into the window: a message box would keep an
        // unattended player waiting for a click.
        try { OMTDiscovery.GetAddresses(); _omt = true; }
        catch (Exception ex) { AddNotice("OMT not available", ex); }
        try { _ndiDiscovery = new NdiDiscovery(); }
        catch (Exception ex) { AddNotice(ex is DllNotFoundException ? "NDI not installed" : "NDI not available", ex); }
        _sourcesChangedAt = Environment.TickCount64;
        RefreshSources();
        _discoveryTimer.Change(1000, 1000);
        _displayTimer.Change(33, 33);
        ConfigureApi(Settings.Default.ApiEnabled, Settings.Default.ApiPort, Settings.Default.ApiPassword, quiet: true);
    }

    private void AddNotice(string text, Exception ex)
    {
        AppLog.Error(text, ex);
        _notice += "   \u26A0 " + text;
    }

    // ------------------------------------------------------------------ the page

    protected override void OnMessage(string json)
    {
        using var d = JsonDocument.Parse(json);
        var m = d.RootElement;
        string S(string name) => m.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        double N(string name) => m.GetProperty(name).GetDouble();
        switch (S("cmd"))
        {
            case "ready": Post(new { type = "init", title = AppTitle, version = $"version {Version} | Peter Aellig" }); break;
            case "hole": Native.fv_hole(N("x"), N("y"), N("w"), N("h")); break;
            case "text":
                _text = S("value");
                _selected = Array.IndexOf(_items, _text);
                break;
            case "refresh": RefreshSources(); break;
            case "connect": ConnectSelected(); break;
            case "disconnect": Disconnect(); break;
            case "next": ChangeSource(1); break;
            case "prev": ChangeSource(-1); break;
            case "fullscreen": ToggleFullscreen(); break;
            case "audio":
                Settings.Default.AudioSelection = _audioSelection = Math.Clamp((int)N("index"), 0, 11);
                Settings.Save();
                break;
            case "settings": if (!_isFullscreen) ShowSettings(); break;
            case "saveSettings": SaveSettings(m); break;
            case "help": Post(new { type = "help", text = ApiHelp.Text(m.TryGetProperty("port", out var p) ? p.GetInt32() : Settings.Default.ApiPort) }); break;
            case "exit": ExitWithConfirmation(); break;
            case "license": Native.fv_open_file(LicenseFile("OMT-LICENSE.txt")); break;
            case "ndi": Native.fv_open_url("https://ndi.video/"); break;
        }
    }

    private static string LicenseFile(string name) =>
        new[] { Path.Combine(AppContext.BaseDirectory, "../Resources/licenses", name), Path.Combine(AppContext.BaseDirectory, "licenses", name) }.Select(Path.GetFullPath).First(f => File.Exists(f) || !f.Contains("/Resources/"));

    private static void Post(object message) => Native.fv_post(JsonSerializer.Serialize(message));

    private void ShowNow()
    {
        if (_closing) return;
        UpdateSignal();
        UpdateBandwidth();
        var peaks = new float[8];
        int channels;
        lock (_meterLock)
        {
            _inputPeaks.CopyTo(peaks, 0);
            channels = _meterChannels;
            Array.Clear(_inputPeaks);
        }
        if (_isFullscreen) return;   // the window is not on the screen
        string resolution, timestamp;
        lock (_frameLock) { resolution = _resolution; timestamp = _timestamp; }
        string output = _audio.State;
        Post(new
        {
            type = "state", items = _items, text = _text, connected = IsConnected, status = _status, state = _state, warning = _warning,
            resolution, timestamp, bandwidth = _bandwidth, bandwidthTip = _ndiReceiver != null ? "The NDI SDK does not expose received network byte counts."
                : "Received video + audio data rate in Mbit/s (OMT SDK statistics; excludes network overhead).",
            received = _receivedChannels is var c && c > 0 ? c == 1 ? "1 channel received" : $"{c} channels received" : "",
            output = _audio.Failed ? "\u26A0 " + output : "Output: " + (output.Length > 0 ? output : "default device of the Mac"), audio = _audioSelection,
            autoStart = "Automatic start: " + (Settings.Default.StartFullscreen ? "on" : "off"),
            clock = DateTime.Now.ToString("ddd, d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture), channels, peaks,
        });
    }

    private static bool Ask(string text, string buttons) => Native.fv_ask(text, buttons, 0, 0) == 0;
    private static void Tell(string text, bool error = false) => Native.fv_ask(text, "OK", 0, error ? 1 : 0);

    private void ExitWithConfirmation() { if (Ask("Are you sure you want to exit?", "Yes|No")) Native.fv_quit(); }

    protected override bool OnQuit()
    {
        _closing = true;
        var api = _api;
        _api = null;
        _discoveryTimer.Dispose();
        _displayTimer.Dispose();
        Disconnect();
        _ndiDiscovery?.Dispose();
        api?.Dispose();
        AppLog.Write("exit");
        return true;
    }

    // ------------------------------------------------------------------ fullscreen, keys

    private void ToggleFullscreen()
    {
        if (!IsConnected && !_isFullscreen) return;
        _isFullscreen = !_isFullscreen;
        Native.fv_fullscreen(_isFullscreen ? 1 : 0);
        if (!_isFullscreen) ShowNow();
    }

    private void ChangeSource(int direction)
    {
        _autoConnectPending = false;
        int count = _items.Length;
        if (count == 0) return;
        int current = _connectedAddress == null ? _selected : Array.IndexOf(_items, _connectedAddress);
        int next = current < 0 ? (direction > 0 ? 0 : count - 1) : (current + direction + count) % count;
        Select(next);
        if (IsConnected && _items[next] == _connectedAddress) return;
        ConnectSelected();
    }

    private void Select(int index)
    {
        _selected = index;
        _text = index >= 0 ? _items[index] : "";
    }

    // ------------------------------------------------------------------ sources

    // OMT first, then NDI, each by name. A source that is connected stays in the list while it is off.
    private static string[] SortSources(IEnumerable<string> names) => names.Distinct()
        .OrderBy(x => x.StartsWith(NdiPrefix) ? 1 : 0).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    private void RefreshSources()
    {
        if (_closing) return;
        try
        {
            var ndi = _ndiDiscovery?.GetSources() ?? [];
            _ndiSources = ndi.GroupBy(x => NdiPrefix + x.Name).ToDictionary(g => g.Key, g => g.First());
            var found = SortSources((_omt ? OMTDiscovery.GetAddresses() : []).Select(x => OmtPrefix + x).Concat(_ndiSources.Keys));
            _foundNow = found;
            ShowSources(found);
            _status = (found.Length == 1 ? "1 source found" : $"{found.Length} sources found") + _notice;
            TryAutoConnect(found);
        }
        catch (Exception ex)
        {
            AppLog.Error("Discovery", ex);
            _status = "\u26A0 Discovery error: " + ex.Message;
        }
    }

    private void ShowSources(string[] found)
    {
        var addresses = _connectedAddress == null ? found : SortSources(found.Append(_connectedAddress));
        if (_items.SequenceEqual(addresses)) return;
        _sourcesChangedAt = Environment.TickCount64;
        string? selected = Selected;
        bool typing = selected == null && _text.StartsWith("omt:", StringComparison.OrdinalIgnoreCase);
        _items = addresses;
        int index = Array.IndexOf(addresses, selected ?? _text);
        if (index < 0 && !typing && addresses.Length > 0) index = 0;
        _selected = index;
        if (index >= 0) _text = addresses[index];
        else if (!typing) _text = "";
    }

    // Automatic start: by name as soon as this source appears. By number only after the list has been
    // quiet for 3 s - sources are found one after the other.
    private void TryAutoConnect(string[] found)
    {
        if (!_autoConnectPending) return;
        string name = Settings.Default.StartSourceName;
        int index = Math.Max(1, Settings.Default.SelectedSource) - 1;
        if (name.Length > 0)
        {
            index = Array.IndexOf(found, name);
            if (index < 0) { _status += "   \u00B7   waiting for " + name; return; }
        }
        else if (index >= found.Length || Environment.TickCount64 - _sourcesChangedAt < 3000)
        {
            _status += $"   \u00B7   automatic start with number {index + 1}";
            return;
        }
        _autoConnectPending = false;
        Select(Array.IndexOf(_items, found[index]));
        ConnectSelected(quiet: true);
        if (IsConnected && !_isFullscreen) ToggleFullscreen();
    }

    // ------------------------------------------------------------------ connection

    private void ConnectSelected() => ConnectSelected(quiet: _executingApi || _isFullscreen);

    /// <param name="quiet">No message box (automatic start, API, fullscreen).</param>
    private void ConnectSelected(bool quiet)
    {
        string address = Selected ?? _text.Trim();
        if (string.IsNullOrWhiteSpace(address) || (Selected == null && !address.StartsWith("omt://", StringComparison.OrdinalIgnoreCase)))
        {
            if (!quiet) Tell("Please select a source.");
            return;
        }
        try
        {
            DisconnectCore(preserveFullscreen: true);

            // An NDI source that is off right now: its name is enough, NDI finds it when it is back.
            if (address.StartsWith(NdiPrefix))
                _ndiReceiver = new NdiReceiver(_ndiSources.GetValueOrDefault(address) ?? new NdiSource(address[NdiPrefix.Length..], ""), Settings.Default.NdiLowBandwidth);
            else _receiver = OpenOmt(address);

            _hadSignal = _signalLost = false;
            _connectedAt = Environment.TickCount64;
            Interlocked.Exchange(ref _lastFrameTick, 0);
            StartReceiving();
            _connectedAddress = address;
            ResetBandwidth();
            UpdateBandwidth();
            _state = "\u25CF CONNECTING   " + address;
            _warning = false;
            Native.fv_awake(1);
            AppLog.Write("connect " + address);
        }
        catch (Exception ex)
        {
            AppLog.Error("Connect " + address, ex);
            Disconnect();
            _state = "\u26A0 CONNECT ERROR   " + ex.Message;
            _warning = true;
            if (!quiet) Tell("Connect error: " + ex.Message, error: true);
        }
    }

    private static OMTReceive OpenOmt(string address)
    {
        var receiver = new OMTReceive(address.StartsWith(OmtPrefix) ? address[OmtPrefix.Length..] : address, OMTFrameType.Video | OMTFrameType.Audio, OMTPreferredVideoFormat.BGRA);
        receiver.SetSuggestedQuality(Settings.Default.OmtQualityPreference switch { 1 => OMTQuality.Low, 50 => OMTQuality.Medium, 100 => OMTQuality.High, _ => OMTQuality.Default });
        return receiver;
    }

    private void StartReceiving()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var receiver = _receiver;
        var ndiReceiver = _ndiReceiver;
        _rxThread = new Thread(() =>
        {
            Native.fv_thread_high();
            if (ndiReceiver != null) ReceiveNdiLoop(ndiReceiver, token); else ReceiveLoop(receiver!, token);
        }) { IsBackground = true, Name = "Receive" };
        _rxThread.Start();
    }

    // The receive calls have short timeouts and the thread never waits for the window.
    private void StopReceiving()
    {
        _cts?.Cancel();
        if (_rxThread is { IsAlive: true }) _rxThread.Join();
        _rxThread = null;
        _cts?.Dispose();
        _cts = null;
    }

    // libomt for macOS does not find a source again that was off and came back (measured 2026-12-30; on Windows it does):
    // while there is no signal the receiver is made anew every 3 s. Picture, state and fullscreen stay as they are.
    private const int OmtRetryMs = 3000;
    private long _omtRetryAt;
    private void RetryOmt(long now)
    {
        if (_receiver == null || now < _omtRetryAt) return;
        _omtRetryAt = now + OmtRetryMs;
        if (_connectedAddress!.StartsWith(OmtPrefix) && !_foundNow.Contains(_connectedAddress)) return;   // still off
        StopReceiving();
        _receiver.Dispose();
        _receiver = null;
        try
        {
            _receiver = OpenOmt(_connectedAddress);
            ResetBandwidth();
            StartReceiving();
        }
        catch (Exception ex)
        {
            string address = _connectedAddress;
            AppLog.Error("Connect again " + address, ex);
            Disconnect();
            _state = "\u26A0 CONNECT ERROR   " + ex.Message;
            _warning = true;
        }
    }

    private void Disconnect() => DisconnectCore(preserveFullscreen: false);

    private void DisconnectCore(bool preserveFullscreen)
    {
        _autoConnectPending = false;
        if (IsConnected) AppLog.Write("disconnect " + _connectedAddress);
        if (_isFullscreen && !preserveFullscreen) ToggleFullscreen();
        StopReceiving();
        _receiver?.Dispose();
        _receiver = null;
        _ndiReceiver?.Dispose();
        _ndiReceiver = null;
        _connectedAddress = null;
        _audio.Close();

        lock (_frameLock) _resolution = _timestamp = "-";
        _receivedChannels = 0;
        lock (_meterLock) { Array.Clear(_inputPeaks); _meterChannels = 0; }
        Native.fv_video_clear();
        _state = "\u25A0 DISCONNECTED";
        _warning = false;
        ResetBandwidth();
        if (!preserveFullscreen) Native.fv_awake(0);
    }

    // Signal there or not. NDI reports its connections (a source with a still picture may send
    // nothing for a while); OMT: neither picture nor sound for 2 s.
    private void UpdateSignal()
    {
        if (!IsConnected) return;
        long now = Environment.TickCount64, last = Interlocked.Read(ref _lastFrameTick);
        bool recent = last != 0 && now - last < SignalTimeoutMs;
        bool signal = recent || last != 0 && _ndiReceiver?.HasConnection == true;
        if (signal)
        {
            if (_hadSignal && !_signalLost) return;
            AppLog.Write((_signalLost ? "signal back " : "signal ") + _connectedAddress);
            _hadSignal = true;
            _signalLost = false;
            _state = "\u25CF CONNECTED   " + _connectedAddress;
            _warning = false;
        }
        else if (!_signalLost && now - Math.Max(last, _connectedAt) >= SignalTimeoutMs)
        {
            AppLog.Write("no signal " + _connectedAddress);
            _signalLost = true;
            _receivedChannels = 0;
            _state = "\u26A0 NO SIGNAL   " + _connectedAddress;
            _warning = true;
            _omtRetryAt = 0;
        }
        else if (_signalLost) RetryOmt(now);
    }

    private long _bandwidthTimestamp, _bandwidthBytes;

    private void ResetBandwidth()
    {
        _bandwidthTimestamp = Stopwatch.GetTimestamp();
        _bandwidthBytes = 0;
        _bandwidth = "-";
    }

    private void UpdateBandwidth()
    {
        if (_ndiReceiver != null) { _bandwidth = "n/a"; return; }
        if (_receiver == null) return;
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(_bandwidthTimestamp, now).TotalSeconds;
        if (seconds < 1) return;
        long bytes = _receiver.BytesReceived(), delta = Math.Max(0, bytes - _bandwidthBytes);
        _bandwidth = (delta * 8d / seconds / 1_000_000).ToString("F1", CultureInfo.InvariantCulture) + " Mbit/s";
        _bandwidthBytes = bytes;
        _bandwidthTimestamp = now;
    }

    // ------------------------------------------------------------------ receive thread

    private void ReceiveLoop(OMTReceive receiver, CancellationToken ct)
    {
        var frame = new OMTMediaFrame();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Keep draining audio even if the machine has no audio output device.
                for (int i = 0; i < 32 && !ct.IsCancellationRequested && receiver.Receive(OMTFrameType.Audio, 0, ref frame); i++)
                {
                    try { ProcessAudio(frame); }
                    catch (Exception ex) { AppLog.Error("Audio", ex); }
                }
                if (ct.IsCancellationRequested) break;
                if (receiver.Receive(OMTFrameType.Video, 20, ref frame)) QueueVideoFrame(frame);
            }
            catch (Exception ex)
            {
                // Keep trying: the state line shows NO SIGNAL, playback goes on when it works again.
                AppLog.Error("OMT receive", ex);
                ct.WaitHandle.WaitOne(500);
            }
        }
    }

    private void ReceiveNdiLoop(NdiReceiver receiver, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                receiver.Capture(QueueVideoFrame, (data, rate, channels, samples) =>
                {
                    try { ProcessPlanarAudio(data, rate, channels, samples); }
                    catch (Exception ex) { AppLog.Error("Audio", ex); }
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("NDI receive", ex);
                ct.WaitHandle.WaitOne(500);
            }
        }
    }

    // Pictures go straight into the monitor-paced view (copied there, native/video.mm).
    private void QueueVideoFrame(OMTMediaFrame frame)
    {
        if (frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0) return;
        if (frame.DataLength < (long)Math.Abs(frame.Stride) * frame.Height) return;
        Native.fv_video_submit(frame.Data, frame.Width, frame.Height, frame.Stride, frame.FrameRateN, frame.FrameRateD, IsInterlaced(frame) ? 1 : 0);
        Interlocked.Exchange(ref _lastFrameTick, Environment.TickCount64);
        string resolution = FormatResolution(frame), timestamp = FormatTimestamp(frame.Timestamp, frame.FrameRateN, frame.FrameRateD);
        lock (_frameLock) { _resolution = resolution; _timestamp = timestamp; }
    }

    private void ProcessAudio(OMTMediaFrame frame)
    {
        if (frame.Data == IntPtr.Zero || frame.Channels < 1 || frame.Channels > 32 ||
            frame.SampleRate < 8000 || frame.SampleRate > 192000 || frame.SamplesPerChannel <= 0) return;
        int count = checked(frame.Channels * frame.SamplesPerChannel);
        if (frame.DataLength < checked(count * sizeof(float))) return;
        float[] planar = new float[count];
        Marshal.Copy(frame.Data, planar, 0, count);
        ProcessPlanarAudio(planar, frame.SampleRate, frame.Channels, frame.SamplesPerChannel);
    }

    private void ProcessPlanarAudio(float[] planar, int sampleRate, int channels, int samples)
    {
        _receivedChannels = channels;
        // Meter the original input channels, independent of the listening selection/device.
        lock (_meterLock)
        {
            int count = Math.Min(8, channels);
            if (_meterChannels != count) Array.Clear(_inputPeaks);
            _meterChannels = count;
            for (int channel = 0; channel < count; channel++)
                for (int sample = 0; sample < samples; sample++)
                {
                    float value = planar[channel * samples + sample];
                    if (float.IsFinite(value)) _inputPeaks[channel] = Math.Max(_inputPeaks[channel], Math.Abs(value));
                }
        }
        // The selection is taken once per packet, so L and R change together.
        _audio.Write(RouteAudio(planar, channels, samples, _audioSelection), sampleRate);
        Interlocked.Exchange(ref _lastFrameTick, Environment.TickCount64);
    }

    /// <summary>0-3: stereo pairs, 4-11: one channel to both sides. Missing channels are silent.</summary>
    internal static float[] RouteAudio(float[] planar, int channels, int samplesPerChannel, int selection)
    {
        if (selection < 0 || selection > 11) throw new ArgumentOutOfRangeException(nameof(selection));
        bool mono = selection >= 4;
        int left = mono ? selection - 4 : selection * 2;
        int right = mono ? left : left + 1;
        var result = new float[checked(samplesPerChannel * 2)];
        for (int i = 0; i < samplesPerChannel; i++)
        {
            float l = left < channels ? planar[left * samplesPerChannel + i] : 0;
            float r = right < channels ? planar[right * samplesPerChannel + i] : 0;
            result[i * 2] = float.IsFinite(l) ? l : 0;
            result[i * 2 + 1] = float.IsFinite(r) ? r : 0;
        }
        return result;
    }

    internal static bool IsInterlaced(OMTMediaFrame frame) => (frame.Flags & OMTVideoFlags.Interlaced) != 0;

    internal static string FormatTimestamp(long timestamp, int frameRateN, int frameRateD)
    {
        long totalSeconds = timestamp / 10_000_000, remainder = timestamp % 10_000_000;
        // NDI counts from 1970 when the sender sets no timecode: show the time of day.
        double frameRate = frameRateD != 0 ? (double)frameRateN / frameRateD : 25.0;
        return $"{totalSeconds / 3600 % 24:D2}:{totalSeconds % 3600 / 60:D2}:{totalSeconds % 60:D2}:{(int)(remainder * frameRate / 10_000_000):D2}";
    }

    internal static string FormatResolution(OMTMediaFrame frame)
    {
        double fps = frame.FrameRateD != 0 ? (double)frame.FrameRateN / frame.FrameRateD : 0;
        // Interlaced is named by its field rate: 25 frames/s = 1080i50.
        bool interlaced = IsInterlaced(frame);
        if (interlaced) fps *= 2;
        return $"{frame.Height}{(interlaced ? "i" : "p")}{(fps > 0 ? $"{Math.Round(fps)}" : "?")}";
    }

    // ------------------------------------------------------------------ settings

    private void ShowSettings()
    {
        var s = Settings.Default;
        Post(new
        {
            type = "settings", sources = _items.Append(s.StartSourceName).Where(x => x.Length > 0).Distinct(), s.StartFullscreen, s.StartSourceName, s.SelectedSource,
            s.ApiEnabled, s.ApiPort, s.ApiPassword, quality = s.OmtQualityPreference switch { 1 => 1, 50 => 2, 100 => 3, _ => 0 }, s.NdiLowBandwidth,
        });
    }

    private void SaveSettings(JsonElement m)
    {
        bool enabled = m.GetProperty("ApiEnabled").GetBoolean();
        int port = Math.Clamp(m.GetProperty("ApiPort").GetInt32(), 1, 65535);
        string password = m.GetProperty("ApiPassword").GetString() ?? "";
        if (!ConfigureApi(enabled, port, password)) return;   // the settings stay open
        var s = Settings.Default;
        s.ApiEnabled = enabled;
        s.ApiPort = port;
        s.ApiPassword = password;
        s.StartFullscreen = m.GetProperty("StartFullscreen").GetBoolean();
        s.StartSourceName = m.GetProperty("StartSourceName").GetString() ?? "";
        s.SelectedSource = Math.Clamp(m.GetProperty("SelectedSource").GetInt32(), 1, 9999);
        s.OmtQualityPreference = m.GetProperty("quality").GetInt32() switch { 1 => 1, 2 => 50, 3 => 100, _ => 0 };
        s.NdiLowBandwidth = m.GetProperty("NdiLowBandwidth").GetBoolean();
        Settings.Save();
        Post(new { type = "saved" });
    }

    // ------------------------------------------------------------------ API

    private bool ConfigureApi(bool enabled, int port, string password, bool quiet = false)
    {
        if (enabled && _api != null && _apiPort == port) { _apiPassword = password; return true; }
        ApiServer? replacement = null;
        if (enabled)
        {
            try
            {
                ApiServer? self = null;
                self = replacement = new ApiServer(port, (function, given, ct) => ApiRequest(() => self, function, given, ct));
            }
            catch (Exception ex)
            {
                if (quiet) AddNotice($"API could not start on port {port}", ex);
                else Tell($"API could not start on port {port}:\n{ex.Message}", error: true);
                return false;
            }
        }
        var previous = _api;
        _apiPassword = password;
        _api = replacement;
        _apiPort = enabled ? port : 0;
        previous?.Dispose();
        return true;
    }

    // pool thread; the function itself runs on the main thread
    private async Task<(int, string)> ApiRequest(Func<ApiServer?> server, string function, string given, CancellationToken ct)
    {
        bool PasswordMatches() => _apiPassword is var expected && (expected.Length == 0 || string.Equals(given, expected, StringComparison.Ordinal));
        if (!PasswordMatches()) return (401, "Invalid or missing password.");
        if (function is not ("prev" or "next" or "fullon" or "fulloff" or "connect")) return (400, "Unknown Function. Use prev, next, fullOn, fullOFF or connect.");
        var result = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnMain(() =>
        {
            if (_closing || _api != server() || ct.IsCancellationRequested) { result.TrySetResult((503, "API stopped.")); return; }
            if (!PasswordMatches()) { result.TrySetResult((401, "Invalid or missing password.")); return; }
            try { _executingApi = true; result.TrySetResult(ExecuteApiFunction(function)); }
            catch (Exception ex) { result.TrySetResult((500, ex.Message)); }
            finally { _executingApi = false; }
        });
        return await result.Task.WaitAsync(ct);
    }

    private (int, string) ExecuteApiFunction(string function)
    {
        switch (function)
        {
            case "prev":
            case "next":
                if (_items.Length == 0) return (409, "No sources available.");
                ChangeSource(function == "next" ? 1 : -1);
                return IsConnected ? (200, "OK") : (409, "Connection failed.");
            case "connect":
                if (Selected == null) return (409, "No source selected.");
                if (!IsConnected || _connectedAddress != Selected) ConnectSelected();
                return IsConnected ? (200, "OK") : (409, "Connection failed.");
            case "fullon":
                if (!IsConnected) return (409, "Connect a source first.");
                if (!_isFullscreen) ToggleFullscreen();
                break;
            case "fulloff":
                if (_isFullscreen) ToggleFullscreen();
                break;
        }
        return (200, "OK");
    }
}
