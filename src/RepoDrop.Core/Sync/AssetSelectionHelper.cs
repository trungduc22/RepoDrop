using System.Text.RegularExpressions;

namespace RepoDrop.Core.Sync;

public sealed record SyncAssetCandidate(
    string Id,
    string Name,
    string DownloadUrl,
    long Size,
    string? Sha256 = null,
    string? Md5 = null);

public static class AssetSelectionHelper
{
    public static IReadOnlyList<SyncAssetCandidate> SelectAssets(
        IEnumerable<SyncAssetCandidate> candidates,
        string? preferKind,
        string? pattern)
    {
        var matching = candidates
            .Where(c => IsSupportedPackageFile(c.Name))
            .Where(c => string.IsNullOrWhiteSpace(pattern) || MatchesWildcard(c.Name, pattern!))
            .ToList();

        if (matching.Count == 0)
            return matching;

        var debs = matching.Where(c => c.Name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)).ToList();
        var ipas = matching.Where(c => c.Name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)).ToList();

        string mode = string.IsNullOrWhiteSpace(preferKind) ? "deb" : preferKind.Trim().ToLowerInvariant();
        return mode switch
        {
            "all" => matching,
            "ipa" => ipas.Count > 0 ? ipas : debs,
            _ => debs.Count > 0 ? debs : ipas
        };
    }

    public static bool IsSupportedPackageFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        return fileName.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesWildcard(string input, string pattern)
    {
        string trimmed = pattern.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "*")
            return true;

        string regexPattern = "^" + Regex.Escape(trimmed)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static string InferArchitectureFromFileName(string fileName, string fallbackArch = "iphoneos-arm")
    {
        string lower = fileName.ToLowerInvariant();
        if (lower.Contains("rootless", StringComparison.Ordinal) ||
            lower.Contains("arm64", StringComparison.Ordinal) && !lower.Contains("iphoneos-arm.", StringComparison.Ordinal))
        {
            if (lower.Contains("rootless", StringComparison.Ordinal) || lower.Contains("iphoneos-arm64", StringComparison.Ordinal))
                return "iphoneos-arm64";
        }
        if (lower.Contains("rootful", StringComparison.Ordinal) || lower.Contains("iphoneos-arm", StringComparison.Ordinal))
            return "iphoneos-arm";
        return string.IsNullOrWhiteSpace(fallbackArch) ? "iphoneos-arm" : fallbackArch.Trim();
    }

    public static string? NormalizeSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;
        string clean = digest.Trim();
        if (clean.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            clean = clean[7..];
        return clean.Length == 64 ? clean.ToLowerInvariant() : null;
    }
}
