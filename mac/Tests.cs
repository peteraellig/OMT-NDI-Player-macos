using System.Net.Http;
using libomtnet;

namespace OMTplay;

/// <summary>--test: the parts that need neither a window nor a source (from OMTplay.SmokeTests of the Windows version).</summary>
internal static class Tests
{
    private static int _failed;
    private static void Check(bool ok, string what) { Console.WriteLine((ok ? "ok      " : "FAILED  ") + what); if (!ok) _failed++; }

    public static int Run()
    {
        Routing();
        Texts();
        Ring(0, 0, "same clock");
        Ring(+300e-6, 0, "sender 300 ppm fast");
        Ring(-300e-6, 0, "sender 300 ppm slow");
        Ring(0, 40, "packets up to 40 ms late");
        Http().GetAwaiter().GetResult();
        Console.WriteLine(_failed == 0 ? "all tests passed" : $"{_failed} tests FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Routing()
    {
        const int channels = 8, n = 4;
        var planar = new float[channels * n];
        for (int c = 0; c < channels; c++) for (int i = 0; i < n; i++) planar[c * n + i] = (c + 1) / 10f;
        bool ok = true;
        for (int s = 0; s < 12; s++)
        {
            var r = Form1.RouteAudio(planar, channels, n, s);
            float l = (s < 4 ? s * 2 + 1 : s - 3) / 10f, rr = s < 4 ? l + 0.1f : l;
            for (int i = 0; i < n; i++) ok &= Math.Abs(r[i * 2] - l) < 1e-6 && Math.Abs(r[i * 2 + 1] - rr) < 1e-6;
        }
        Check(ok, "sound: 4 pairs and 8 single channels");
        Check(Form1.RouteAudio(planar, 2, n, 1).All(x => x == 0), "sound: missing channels are silent");
        planar[0] = float.NaN;
        Check(Form1.RouteAudio(planar, 2, n, 0)[0] == 0, "sound: no invalid numbers");
    }

    private static void Texts()
    {
        var f = new OMTMediaFrame { Height = 1080, FrameRateN = 25, FrameRateD = 1, Flags = OMTVideoFlags.Interlaced };
        Check(Form1.FormatResolution(f) == "1080i50", "1080i50");
        Check(Form1.FormatResolution(f with { Flags = 0, FrameRateN = 60000, FrameRateD = 1001 }) == "1080p60", "1080p59.94 = 1080p60");
        Check(Form1.FormatTimestamp((3600L * 25 + 61) * 10_000_000 + 9_800_000, 50, 1) == "01:01:01:49", "time, modulo 24 h");
        Check(ApiHelp.Text(1234).Contains("http://127.0.0.1:1234/api/?Function=next") && !ApiHelp.Text(1).Contains("PC"), "help text");
    }

    // Two minutes of a 1 kHz tone: sender with a clock of its own (and late packets) against a device of 512 samples.
    private static unsafe void Ring(double ppm, int lateMs, string what)
    {
        const int rate = 48000, packet = 960, block = 512;
        var ring = Native.fv_ring_create(rate);
        var random = new Random(1);
        var tone = new float[packet * 2];
        var outp = new float[block * 2];
        long sent = 0;
        double worst = 0, maxLevel = 0;
        int u20 = 0, underruns = 0, skips = 0;
        double nextArrival = 0;
        float last = 0;
        for (long played = 0; played < rate * 120L; played += block)
        {
            double now = (double)played / rate;
            while (nextArrival <= now)
            {
                for (int i = 0; i < packet; i++) tone[i * 2] = tone[i * 2 + 1] = 0.5f * (float)Math.Sin(2 * Math.PI * 1000 * (sent + i) / rate);
                fixed (float* p = tone) Native.fv_ring_put(ring, p, packet);
                sent += packet;
                nextArrival = Math.Max(nextArrival, sent / (rate * (1 + ppm)) + random.NextDouble() * lateMs / 1000);
            }
            fixed (float* p = outp) Native.fv_ring_get(ring, p, block);
            double level = Native.fv_ring_state(ring, out underruns, out skips);
            if (now < 20) { u20 = underruns; last = outp[^1]; continue; }
            maxLevel = Math.Max(maxLevel, level);
            for (int i = 0; i < block; i++) { worst = Math.Max(worst, Math.Abs(outp[i * 2] - last)); last = outp[i * 2]; }   // a jump would be a click; the tone itself moves 0.065
        }
        Native.fv_ring_free(ring);
        Check(underruns == u20 && skips == 0 && worst < 0.08 && maxLevel < 160, $"sound buffer, {what}: ran empty {underruns} (after 20 s: {underruns - u20}), skipped {skips}, highest level {maxLevel:F0} ms, largest step {worst:F3}");
    }

    private static async Task Http()
    {
        int port = 25999;
        string got = "";
        using (var api = new ApiServer(port, (f, p, _) => { got = f + "|" + p; return Task.FromResult((f == "next" ? 200 : 400, "x")); }))
        using (var http = new HttpClient())
        {
            async Task<int> Get(string path) => (int)(await http.GetAsync($"http://127.0.0.1:{port}{path}")).StatusCode;
            Check(await Get("/api/?Function=NEXT&password=a%26b%2B+c") == 200 && got == "next|a&b+ c", "API: function, password, case");
            Check(await Get("/api?function=x") == 400 && got == "x|", "API: 400");
            Check(await Get("/other") == 404, "API: 404");
            Check((int)(await http.PostAsync($"http://127.0.0.1:{port}/api/?Function=next", null)).StatusCode == 405, "API: 405");
            Check((int)(await http.GetAsync($"http://[::1]:{port}/api/?Function=next")).StatusCode == 200, "API: IPv6");
            bool taken = false;
            try { using var second = new ApiServer(port, null!); } catch { taken = true; }
            Check(taken, "API: a port in use is refused");
        }
        try { using var again = new ApiServer(port, null!); Check(true, "API: the port is free again at once"); }
        catch (Exception e) { Check(false, "API: the port is free again at once: " + e.Message); }
    }
}
