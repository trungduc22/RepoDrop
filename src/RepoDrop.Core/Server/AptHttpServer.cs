using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RepoDrop.Core.Ipa;
using RepoDrop.Core.Models;
using RepoDrop.Core.Network;
using RepoDrop.Core.Workspace;

namespace RepoDrop.Core.Server;

/// <summary>
/// Lightweight plain-HTTP APT server for iOS 12 Cydia and modern Sileo without requiring Windows URLACL admin privileges.
/// </summary>
public sealed class AptHttpServer : IAsyncDisposable
{
    private readonly RepoWorkspace workspace;
    private TcpListener? listener;
    private CancellationTokenSource? cts;
    private Task? acceptLoop;

    public bool IsRunning => listener is not null && cts is { IsCancellationRequested: false };
    public int BoundPort { get; private set; }
    public string BindAddress { get; private set; } = "0.0.0.0";
    public string LanIp { get; private set; } = "127.0.0.1";
    public string LanUrl => $"http://{LanIp}:{BoundPort}/";
    public string SileoUrl => $"sileo://source/{LanUrl}";

    public event Action<HttpAccessLog>? RequestLogged;

    public AptHttpServer(RepoWorkspace workspace)
    {
        this.workspace = workspace;
    }

    public Task StartAsync(string? bindAddress = null, int? port = null, CancellationToken ct = default)
    {
        if (IsRunning)
            return Task.CompletedTask;

        var manifest = workspace.Load();
        string effectiveBind = string.IsNullOrWhiteSpace(bindAddress) ? manifest.Config.BindAddress : bindAddress.Trim();
        int effectivePort = port ?? manifest.Config.Port;
        IPAddress ip = IPAddress.Parse(effectiveBind);

        LanIp = effectiveBind == "127.0.0.1" ? "127.0.0.1" : NetworkDiscovery.GetPreferredLanIp();

        var tcp = new TcpListener(ip, effectivePort);
        tcp.Start();
        BoundPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        BindAddress = effectiveBind;
        listener = tcp;
        cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        string advertisedBaseUrl = $"http://{LanIp}:{BoundPort}";
        workspace.Rebuild(advertisedBaseUrl);

        var loopToken = cts.Token;
        acceptLoop = Task.Run(() => AcceptConnectionsAsync(tcp, loopToken), loopToken);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var currentCts = cts;
        var currentListener = listener;
        var currentLoop = acceptLoop;

        cts = null;
        listener = null;
        acceptLoop = null;
        BoundPort = 0;

        try { currentCts?.Cancel(); } catch { }
        try { currentListener?.Stop(); } catch { }

        if (currentLoop is not null)
        {
            try { await currentLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }

        currentCts?.Dispose();
    }

    private async Task AcceptConnectionsAsync(TcpListener tcp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        client.ReceiveTimeout = 15000;
        client.SendTimeout = 30000;

        string remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        using NetworkStream stream = client.GetStream();

        string? requestLine = await ReadHeaderBlockAsync(stream, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(requestLine))
            return;

        string[] lines = requestLine.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return;

        string[] parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await SendTextResponseAsync(stream, 400, "Bad Request", "Bad Request", headOnly: false, ct).ConfigureAwait(false);
            return;
        }

        string method = parts[0].ToUpperInvariant();
        string rawTarget = parts[1];
        string? rangeHeader = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0 && lines[i][..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
            {
                rangeHeader = lines[i][(colon + 1)..].Trim();
                break;
            }
        }

        int qIdx = rawTarget.IndexOf('?');
        string pathOnly = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string decodedPath;
        try
        {
            decodedPath = Uri.UnescapeDataString(pathOnly);
        }
        catch
        {
            await SendTextResponseAsync(stream, 400, "Bad Request", "Invalid URI", method == "HEAD", ct).ConfigureAwait(false);
            Log(method, rawTarget, 400, 0, remote);
            return;
        }

        if (decodedPath.Contains("..", StringComparison.Ordinal) || decodedPath.Contains('\\', StringComparison.Ordinal))
        {
            await SendTextResponseAsync(stream, 404, "Not Found", "Not Found", method == "HEAD", ct).ConfigureAwait(false);
            Log(method, decodedPath, 404, 0, remote);
            return;
        }

        // Normalize APT/Cydia flat-repo prefixes such as /./Release, /./Packages.bz2, /./debs/foo.deb
        while (decodedPath.Contains("//", StringComparison.Ordinal))
            decodedPath = decodedPath.Replace("//", "/", StringComparison.Ordinal);
        while (decodedPath.StartsWith("/./", StringComparison.Ordinal))
            decodedPath = decodedPath[2..];
        decodedPath = decodedPath.Replace("/./", "/", StringComparison.Ordinal);
        if (decodedPath == "/.")
            decodedPath = "/";

        if (method is not ("GET" or "HEAD"))
        {
            await SendTextResponseAsync(stream, 405, "Method Not Allowed", "Method Not Allowed", headOnly: false, ct).ConfigureAwait(false);
            Log(method, decodedPath, 405, 0, remote);
            return;
        }

        bool headOnly = method == "HEAD";
        if (decodedPath.StartsWith("/hot-ipa/", StringComparison.Ordinal))
        {
            string slug = decodedPath["/hot-ipa/".Length..];
            if (!slug.Contains('/', StringComparison.Ordinal) && workspace.TryGetHotIpaTarget(slug, out var hotEntry) && hotEntry is not null)
            {
                var (hotStatus, hotSent) = await ProxyHotIpaAsync(stream, hotEntry, headOnly, ct).ConfigureAwait(false);
                Log(method, decodedPath, hotStatus, hotSent, remote);
                return;
            }
            await SendTextResponseAsync(stream, 404, "Not Found", "Not Found", headOnly, ct).ConfigureAwait(false);
            Log(method, decodedPath, 404, 0, remote);
            return;
        }

        (string? filePath, string contentType) = ResolveTargetFile(decodedPath);

        if (filePath is null || !File.Exists(filePath))
        {
            await SendTextResponseAsync(stream, 404, "Not Found", "Not Found", headOnly, ct).ConfigureAwait(false);
            Log(method, decodedPath, 404, 0, remote);
            return;
        }

        var (status, sent) = await SendFileResponseAsync(stream, filePath, contentType, rangeHeader, headOnly, ct).ConfigureAwait(false);
        Log(method, decodedPath, status, sent, remote);
    }

    private (string? FilePath, string ContentType) ResolveTargetFile(string path)
    {
        if (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
            return (Path.Combine(workspace.RootPath, "index.html"), "text/html; charset=utf-8");

        if (path == "/Release")
            return (Path.Combine(workspace.RootPath, "Release"), "text/plain; charset=utf-8");
        if (path == "/Packages")
            return (Path.Combine(workspace.RootPath, "Packages"), "text/plain; charset=utf-8");
        if (path == "/Packages.gz")
            return (Path.Combine(workspace.RootPath, "Packages.gz"), "application/gzip");
        if (path == "/Packages.bz2")
            return (Path.Combine(workspace.RootPath, "Packages.bz2"), "application/x-bzip2");
        if (path == "/Packages.zst")
            return (Path.Combine(workspace.RootPath, "Packages.zst"), "application/zstd");

        if (path.StartsWith("/debs/", StringComparison.Ordinal))
        {
            string fileName = path["/debs/".Length..];
            if (fileName.Contains('/', StringComparison.Ordinal) || !workspace.IsDebDownloadAllowed(fileName))
                return (null, "");

            string candidate = Path.GetFullPath(Path.Combine(workspace.DebsPath, fileName));
            if (!candidate.StartsWith(workspace.DebsPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (null, "");

            return (candidate, "application/vnd.debian.binary-package");
        }

        if (path.StartsWith("/ipas/", StringComparison.Ordinal))
        {
            string fileName = path["/ipas/".Length..];
            if (fileName.Contains('/', StringComparison.Ordinal) || !workspace.IsIpaDownloadAllowed(fileName))
                return (null, "");

            string candidate = Path.GetFullPath(Path.Combine(workspace.IpasPath, fileName));
            if (!candidate.StartsWith(workspace.IpasPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (null, "");

            return (candidate, "application/octet-stream");
        }

        if (path.StartsWith("/depictions/", StringComparison.Ordinal))
        {
            string fileName = path["/depictions/".Length..];
            if (fileName.Contains('/', StringComparison.Ordinal) || !workspace.IsDepictionAllowed(fileName))
                return (null, "");

            string candidate = Path.GetFullPath(Path.Combine(workspace.DepictionsPath, fileName));
            if (!candidate.StartsWith(workspace.DepictionsPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (null, "");

            return (candidate, "application/json; charset=utf-8");
        }

        return (null, "");
    }

    private static async Task<string?> ReadHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int total = 0;

        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
                return null;
            total += read;

            int end = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return Encoding.ASCII.GetString(buffer, 0, end);
        }

        return null;
    }

    private static async Task<(int StatusCode, long BytesSent)> SendFileResponseAsync(
        NetworkStream stream,
        string filePath,
        string contentType,
        string? rangeHeader,
        bool headOnly,
        CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        long totalLength = fi.Length;
        long start = 0;
        long end = totalLength - 1;
        bool isPartial = false;

        if (!string.IsNullOrWhiteSpace(rangeHeader)
            && totalLength > 0
            && TryParseRange(rangeHeader, totalLength, out long rStart, out long rEnd))
        {
            start = rStart;
            end = rEnd;
            isPartial = true;
        }
        else if (!string.IsNullOrWhiteSpace(rangeHeader) && totalLength > 0)
        {
            string errHeader = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{totalLength}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(errHeader), ct).ConfigureAwait(false);
            return (416, 0);
        }

        long contentLength = totalLength == 0 ? 0 : (end - start + 1);
        int statusCode = isPartial ? 206 : 200;
        string statusText = isPartial ? "Partial Content" : "OK";

        var hdr = new StringBuilder();
        hdr.Append($"HTTP/1.1 {statusCode} {statusText}\r\n");
        hdr.Append($"Content-Type: {contentType}\r\n");
        hdr.Append($"Content-Length: {contentLength.ToString(CultureInfo.InvariantCulture)}\r\n");
        hdr.Append("Accept-Ranges: bytes\r\n");
        hdr.Append("Cache-Control: no-cache\r\n");
        if (isPartial)
            hdr.Append($"Content-Range: bytes {start}-{end}/{totalLength}\r\n");
        hdr.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr.ToString()), ct).ConfigureAwait(false);

        if (headOnly || contentLength == 0)
            return (statusCode, 0);

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        if (start > 0)
            fs.Seek(start, SeekOrigin.Begin);

        byte[] copyBuf = new byte[65536];
        long remaining = contentLength;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(copyBuf.Length, remaining);
            int read = await fs.ReadAsync(copyBuf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            await stream.WriteAsync(copyBuf.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }

        return (statusCode, contentLength - remaining);
    }

    private static bool TryParseRange(string header, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;

        string spec = header["bytes=".Length..].Split(',')[0].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0)
            return false;

        string left = spec[..dash].Trim();
        string right = spec[(dash + 1)..].Trim();

        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0 || start >= totalLength)
            return false;

        if (right.Length == 0)
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out end) || end < start)
            return false;

        end = Math.Min(end, totalLength - 1);
        return true;
    }

    private static async Task SendTextResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string body,
        bool headOnly,
        CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        string header = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        if (!headOnly && payload.Length > 0)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    private async Task<(int StatusCode, long BytesSent)> ProxyHotIpaAsync(
        NetworkStream stream,
        RepoPackageEntry entry,
        bool headOnly,
        CancellationToken ct)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            CookieContainer = new CookieContainer(),
            UseCookies = true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RepoDrop/1.0");

        try
        {
            using var remote = await GoogleDriveUrlHelper.OpenRemoteIpaStreamAsync(http, entry.RemoteUrl!, ct).ConfigureAwait(false);
            string safeFile = $"{entry.Package}.ipa";
            var hdr = new StringBuilder();
            hdr.Append("HTTP/1.1 200 OK\r\n");
            hdr.Append("Content-Type: application/octet-stream\r\n");
            hdr.Append($"Content-Disposition: attachment; filename=\"{safeFile}\"\r\n");
            hdr.Append("Cache-Control: no-store\r\n");
            bool knownLen = remote.ContentLength is > 0;
            if (knownLen)
                hdr.Append($"Content-Length: {remote.ContentLength!.Value.ToString(CultureInfo.InvariantCulture)}\r\n");
            else
                hdr.Append("Transfer-Encoding: chunked\r\n");
            hdr.Append("Connection: close\r\n\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr.ToString()), ct).ConfigureAwait(false);
            if (headOnly)
                return (200, 0);

            byte[] buf = new byte[65536];
            long total = 0;
            while (true)
            {
                int read = await remote.Stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;

                if (knownLen)
                {
                    await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                else
                {
                    byte[] chunkPrefix = Encoding.ASCII.GetBytes($"{read:X}\r\n");
                    await stream.WriteAsync(chunkPrefix, ct).ConfigureAwait(false);
                    await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    await stream.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                }
                total += read;
            }

            if (!knownLen)
                await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);

            await stream.FlushAsync(ct).ConfigureAwait(false);
            return (200, total);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await SendTextResponseAsync(stream, 502, "Bad Gateway", $"Hot-IPA upstream error: {ex.Message}", headOnly, ct).ConfigureAwait(false);
            return (502, 0);
        }
    }

    private void Log(string method, string path, int status, long bytesSent, string remote)
        => RequestLogged?.Invoke(new HttpAccessLog(DateTimeOffset.UtcNow, method, path, status, bytesSent, remote));

    public ValueTask DisposeAsync()
        => new(StopAsync());
}
