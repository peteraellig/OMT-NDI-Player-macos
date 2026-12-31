using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OMTplay;

/// <summary>
/// The HTTP API (GET /api/?Function=...): a small HTTP/1.1 server of its own instead of ASP.NET on Windows, same answers.
/// Listens on all network interfaces.
/// </summary>
internal sealed class ApiServer : IDisposable
{
    private const int MaxHeader = 8192, MaxClients = 32;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _end = new();
    private readonly SemaphoreSlim _clients = new(MaxClients);
    private readonly Func<string, string, CancellationToken, Task<(int, string)>> _run;

    /// <param name="run">Function (lower case) and password -> answer.</param>
    public ApiServer(int port, Func<string, string, CancellationToken, Task<(int, string)>> run)
    {
        _run = run;
        _listener = new TcpListener(IPAddress.IPv6Any, port);
        _listener.Server.DualMode = true;   // IPv4 and IPv6 on one socket
        _listener.Start();                  // throws when the port is taken
        _ = Accept();
    }

    private async Task Accept()
    {
        while (!_end.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_end.Token); }
            catch (SocketException) when (!_end.IsCancellationRequested) { await Task.Delay(100); continue; }   // e.g. gone again before it was accepted
            catch { return; }
            if (!_clients.Wait(0)) { client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await Serve(client); }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                catch (Exception e) { AppLog.Error("API", e); }
                finally { client.Dispose(); _clients.Release(); }
            });
        }
    }

    private async Task Serve(TcpClient client)
    {
        client.NoDelay = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var stream = client.GetStream();
        var buffer = new byte[MaxHeader];
        int length = 0;
        while (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
        {
            if (length == buffer.Length) { await Answer(stream, 431, "Request too large.", limit.Token); return; }
            int n = await stream.ReadAsync(buffer.AsMemory(length), limit.Token);
            if (n == 0) return;
            length += n;
        }
        var line = Encoding.Latin1.GetString(buffer, 0, buffer.AsSpan(0, length).IndexOf((byte)'\r')).Split(' ');
        if (line.Length != 3 || !line[2].StartsWith("HTTP/1.")) { await Answer(stream, 400, "Bad request.", limit.Token); return; }
        int q = line[1].IndexOf('?');
        string path = q < 0 ? line[1] : line[1][..q];
        if (!path.TrimEnd('/').Equals("/api", StringComparison.OrdinalIgnoreCase)) { await Answer(stream, 404, "Not found. Use /api/?Function=next", limit.Token); return; }
        if (line[0] != "GET") { await Answer(stream, 405, "Use GET.", limit.Token); return; }
        var query = Query(q < 0 ? "" : line[1][(q + 1)..]);
        (int status, string text) = await _run(query.GetValueOrDefault("Function", "").ToLowerInvariant(), query.GetValueOrDefault("Password", ""), limit.Token);
        await Answer(stream, status, text, limit.Token);
    }

    private static Dictionary<string, string> Query(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int at = part.IndexOf('=');
            values.TryAdd(WebUtility.UrlDecode(at < 0 ? part : part[..at]), at < 0 ? "" : WebUtility.UrlDecode(part[(at + 1)..]));
        }
        return values;
    }

    private static async Task Answer(NetworkStream stream, int status, string text, CancellationToken ct)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict", 431 => "Request Header Fields Too Large", 500 => "Internal Server Error", _ => "Service Unavailable" };
        var body = Encoding.UTF8.GetBytes(text);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n{(status == 405 ? "Allow: GET\r\n" : "")}Connection: close\r\n\r\n");
        await stream.WriteAsync((byte[])[.. head, .. body], ct);
    }

    public void Dispose()
    {
        _end.Cancel();
        _listener.Stop();
    }
}
