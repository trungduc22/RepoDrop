using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RepoDrop.Core.Ipa;

public sealed record RemoteIpaStreamResult(
    HttpResponseMessage Response,
    Stream Stream,
    long? ContentLength,
    string? SuggestedFileName) : IDisposable
{
    public void Dispose()
    {
        try { Stream.Dispose(); } catch { }
        try { Response.Dispose(); } catch { }
    }
}

/// <summary>
/// Resolves Google Drive sharing URLs and direct HTTPS/HTTP .ipa links, bypassing Google Drive's large-file HTML warning page.
/// </summary>
public static partial class GoogleDriveUrlHelper
{
    [GeneratedRegex(@"^https?://drive\.google\.com/(?:file/d/|uc\?.*?\bid=|open\?.*?\bid=|a/[^/]+/file/d/)([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex DriveUrlPattern();

    [GeneratedRegex(@"[?&]id=([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex DriveIdQueryPattern();

    [GeneratedRegex(@"<form[^>]+action=[""']([^""']+)[""'][^>]*>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlFormPattern();

    [GeneratedRegex(@"<input[^>]+type=[""']hidden[""'][^>]*name=[""']([^""']+)[""'][^>]*value=[""']([^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInputNameFirstPattern();

    [GeneratedRegex(@"<input[^>]+value=[""']([^""']*)[""'][^>]*name=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInputValueFirstPattern();

    public static bool TryExtractDriveFileId(string? url, out string fileId)
    {
        fileId = "";
        if (string.IsNullOrWhiteSpace(url))
            return false;

        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Host.Contains("drive.google.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Contains("drive.usercontent.google.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var m1 = DriveUrlPattern().Match(trimmed);
        if (m1.Success)
        {
            fileId = m1.Groups[1].Value;
            return true;
        }

        var m2 = DriveIdQueryPattern().Match(uri.Query);
        if (m2.Success)
        {
            fileId = m2.Groups[1].Value;
            return true;
        }

        return false;
    }

    public static string NormalizeDownloadUrl(string rawUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawUrl);
        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("URL phải bắt đầu bằng http:// hoặc https://");
        }

        if (TryExtractDriveFileId(trimmed, out string fileId))
            return $"https://drive.usercontent.google.com/download?id={Uri.EscapeDataString(fileId)}&export=download&confirm=t";

        return trimmed;
    }

    public static bool IsGoogleDriveUrl(string? url)
        => TryExtractDriveFileId(url, out _);

    public static async Task<RemoteIpaStreamResult> OpenRemoteIpaStreamAsync(
        HttpClient http,
        string url,
        CancellationToken ct)
    {
        string normalized = NormalizeDownloadUrl(url);
        var resp = await http.GetAsync(normalized, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            resp.Dispose();
            throw new HttpRequestException($"Remote server returned HTTP {(int)resp.StatusCode} for {normalized}");
        }

        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            resp.Dispose();

            string? confirmUrl = ExtractConfirmUrlFromHtml(html, normalized);
            if (confirmUrl is null)
                throw new InvalidDataException("Google Drive hoặc server trả về trang HTML thay vì tệp .ipa (kiểm tra quyền chia sẻ Công khai).");

            resp = await http.GetAsync(confirmUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                throw new HttpRequestException($"Confirmed download failed with HTTP {(int)resp.StatusCode}");
            }
        }

        long? len = resp.Content.Headers.ContentLength;
        string? suggestedName = resp.Content.Headers.ContentDisposition?.FileNameStar
            ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new RemoteIpaStreamResult(resp, stream, len, suggestedName);
    }

    public static string? ExtractConfirmUrlFromHtml(string html, string originalUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var formMatch = HtmlFormPattern().Match(html);
        if (!formMatch.Success)
        {
            // Fallback: scan confirm token link in anchor
            int confirmIdx = html.IndexOf("confirm=", StringComparison.OrdinalIgnoreCase);
            if (confirmIdx > 0 && TryExtractDriveFileId(originalUrl, out string fid))
            {
                int amp = html.IndexOfAny(['&', '"', '\''], confirmIdx);
                string token = amp > confirmIdx + 8 ? html[(confirmIdx + 8)..amp] : "t";
                return $"https://drive.usercontent.google.com/download?id={Uri.EscapeDataString(fid)}&export=download&confirm={Uri.EscapeDataString(WebUtility.HtmlDecode(token))}";
            }
            return null;
        }

        string action = WebUtility.HtmlDecode(formMatch.Groups[1].Value);
        string body = formMatch.Groups[2].Value;
        var pairs = new List<string>();

        foreach (Match m in HiddenInputNameFirstPattern().Matches(body))
        {
            string k = WebUtility.HtmlDecode(m.Groups[1].Value);
            string v = WebUtility.HtmlDecode(m.Groups[2].Value);
            pairs.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");
        }
        foreach (Match m in HiddenInputValueFirstPattern().Matches(body))
        {
            string v = WebUtility.HtmlDecode(m.Groups[1].Value);
            string k = WebUtility.HtmlDecode(m.Groups[2].Value);
            string encoded = $"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}";
            if (!pairs.Contains(encoded))
                pairs.Add(encoded);
        }

        if (pairs.Count == 0)
            return null;

        if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out var baseUri))
            return null;
        if (!Uri.TryCreate(baseUri, action, out var targetUri))
            return null;

        string sep = string.IsNullOrEmpty(targetUri.Query) ? "?" : "&";
        return targetUri.ToString() + sep + string.Join("&", pairs);
    }

    public static async Task<string?> TryProbeSuggestedFileNameAsync(string url, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            string normalized = NormalizeDownloadUrl(url);
            using var req = new HttpRequestMessage(HttpMethod.Get, normalized);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            string? cd = resp.Content.Headers.ContentDisposition?.FileNameStar
                ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            if (!string.IsNullOrWhiteSpace(cd))
                return cd;
            string? media = resp.Content.Headers.ContentType?.MediaType;
            if (media is not null && media.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var titleMatch = Regex.Match(html, @"<a[^>]+>([^<]+\.ipa)</a>", RegexOptions.IgnoreCase);
                if (titleMatch.Success)
                    return WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim();
            }
        }
        catch { }
        return null;
    }
}
