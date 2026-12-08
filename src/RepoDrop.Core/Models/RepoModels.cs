using System.Text.Json.Serialization;

namespace RepoDrop.Core.Models;

public sealed class RepoManifest
{
    public int SchemaVersion { get; set; } = 1;
    public RepoConfig Config { get; set; } = new();
    public List<RepoPackageEntry> Packages { get; set; } = new();
}

public sealed class RepoConfig
{
    public string Origin { get; set; } = "RepoDrop Local";
    public string Label { get; set; } = "RepoDrop Local";
    public string Suite { get; set; } = "stable";
    public string Version { get; set; } = "1.0";
    public string Codename { get; set; } = "ios";
    public string Description { get; set; } = "Local Cydia & Sileo repository";
    public int Port { get; set; } = 8088;
    public string BindAddress { get; set; } = "0.0.0.0";
    public string? BaseUrlOverride { get; set; }
}

public sealed class RepoPackageEntry
{
    public string FileName { get; set; } = "";
    public string Package { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string Section { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Maintainer { get; set; } = "";
    public string Depends { get; set; } = "";
    public string InstalledSize { get; set; } = "";
    public long Size { get; set; }
    public string Md5 { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset AddedUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>deb | ipa | hot-ipa</summary>
    public string SourceKind { get; set; } = "deb";
    public string? RemoteUrl { get; set; }
    public string? LocalIpaFileName { get; set; }
    public string? AppFolderName { get; set; }
    public Dictionary<string, string>? ExtraFields { get; set; }
}

public sealed class DebControlMetadata
{
    public string FileName { get; set; } = "";
    public string Package { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string Section { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Maintainer { get; set; } = "";
    public string Depends { get; set; } = "";
    public string InstalledSize { get; set; } = "";
    public long Size { get; set; }
    public string Md5 { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public Dictionary<string, string> ExtraFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class IpaMetadata
{
    public string FileName { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "1.0";
    public string MinimumOSVersion { get; set; } = "12.0";
    public string ExecutableName { get; set; } = "";
    public string AppFolderName { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class WorkspacePointer
{
    public string DefaultRepoPath { get; set; } = "";
}

public sealed class SileoDepictionDocument
{
    public string minVersion { get; set; } = "0.1";
    public string headerImage { get; set; } = "";
    public string tintColor { get; set; } = "#2563EB";
    public string @class { get; set; } = "DepictionTabView";
    public List<SileoDepictionTab> tabs { get; set; } = new();
}

public sealed class SileoDepictionTab
{
    public string tabname { get; set; } = "Details";
    public string @class { get; set; } = "DepictionStackView";
    public List<SileoDepictionView> views { get; set; } = new();
}

public sealed class SileoDepictionView
{
    public string @class { get; set; } = "";
    public string? title { get; set; }
    public string? subtitle { get; set; }
    public string? markdown { get; set; }
    public string? text { get; set; }
    public bool? useBoldText { get; set; }
    public bool? useBottomMargin { get; set; }
    public bool? useSpacing { get; set; }
}

public sealed record AddDebResult(
    RepoPackageEntry Entry,
    bool ReplacedExisting);

public sealed record HttpAccessLog(
    DateTimeOffset TimestampUtc,
    string Method,
    string Path,
    int StatusCode,
    long BytesSent,
    string RemoteEndPoint);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RepoManifest))]
[JsonSerializable(typeof(RepoConfig))]
[JsonSerializable(typeof(RepoPackageEntry))]
[JsonSerializable(typeof(List<RepoPackageEntry>))]
[JsonSerializable(typeof(DebControlMetadata))]
[JsonSerializable(typeof(IpaMetadata))]
[JsonSerializable(typeof(WorkspacePointer))]
[JsonSerializable(typeof(SileoDepictionDocument))]
public sealed partial class RepoJsonContext : JsonSerializerContext
{
}
