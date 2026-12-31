namespace OMTplay;

/// <summary>
/// Plays on the default device of the Mac and stays on it: when the device disappears, another one becomes the default or none
/// existed at first, it is opened again (every 2 s until it works). The buffer that evens out the two clocks is in native/audio.mm.
/// Write comes from the receive thread; Close only after that thread has ended.
/// </summary>
internal sealed unsafe class AudioOutput
{
    private IntPtr _device;
    private int _rate, _changes;
    private long _retryAt, _reopenAt = long.MaxValue, _checkAt;
    private string _problem = "";

    /// <summary>Name of the device, or what is wrong; empty before the first sound.</summary>
    public volatile string State = "";
    public volatile bool Failed;

    public AudioOutput() => _changes = Native.fv_audio_changes();

    public void Write(float[] stereo, int sampleRate)
    {
        long now = Environment.TickCount64;
        int changes = Native.fv_audio_changes();
        if (changes != _changes) { _changes = changes; _reopenAt = now + 300; }
        if (_device != IntPtr.Zero && now >= _checkAt)
        {
            _checkAt = now + 500;
            if (Native.fv_audio_status(_device, out _, out _, out _) > 2000) { AppLog.Write("audio device stopped"); _reopenAt = now; }
        }
        if (now >= _reopenAt || sampleRate != _rate || (_device == IntPtr.Zero && now >= _retryAt)) Open(sampleRate);
        if (_device != IntPtr.Zero) fixed (float* p = stereo) Native.fv_audio_write(_device, p, stereo.Length / 2);
    }

    private void Open(int sampleRate)
    {
        Close();
        _reopenAt = long.MaxValue;
        _rate = sampleRate;
        _device = Native.fv_audio_open(sampleRate, out var text);
        string name = Native.Take(text) ?? "";
        long now = Environment.TickCount64;
        _checkAt = now + 2000;
        if (_device != IntPtr.Zero)
        {
            if (_problem.Length > 0 || State != name) AppLog.Write($"audio output: {name}, {sampleRate} Hz");
            _problem = "";
            State = name;
            Failed = false;
            return;
        }
        _retryAt = now + 2000;
        if (_problem != name) AppLog.Write("audio output not available, trying again every 2 s: " + name);
        _problem = name;
        State = "no audio device";
        Failed = true;
    }

    /// <summary>Delay, times it ran empty, surpluses skipped - for the tests.</summary>
    public (double ms, int underruns, int skips) Status()
    {
        if (_device == IntPtr.Zero) return default;
        Native.fv_audio_status(_device, out double ms, out int u, out int s);
        return (ms, u, s);
    }

    /// <summary>Stops playing; the next Write opens the device again.</summary>
    public void Close()
    {
        var device = _device;
        _device = IntPtr.Zero;
        _retryAt = 0;
        if (device != IntPtr.Zero) Native.fv_audio_close(device);
    }
}
