using System.Text.Json.Serialization;

namespace RepoDrop.Core.Models;

public sealed class RepoManifest
{
    public int SchemaVersion { get; set; } = 2;
    public RepoConfig Config { get; set; } = new();
    public List<RepoPackageEntry> Packages { get; set; } = new();
    public List<SyncSourceConfig> SyncSources { get; set; } = new();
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
    public string? SyncSourceId { get; set; }
    public string? SourceAssetId { get; set; }
    public string? SourceMd5 { get; set; }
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

public sealed class SyncSourceConfig
{
    public string Id { get; set; } = "";
    /// <summary>github | gdrive</summary>
    public string Kind { get; set; } = "github";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    // GitHub fields
    public string? Repository { get; set; }
    public string? GitHubToken { get; set; }
    public bool IncludeActionsArtifacts { get; set; }
    public bool IncludePrereleases { get; set; }

    // Google Drive fields
    public string? DriveApiKey { get; set; }
    public string? DriveOAuthToken { get; set; }
    public string? DriveFolderId { get; set; }
    public string? DriveFileId { get; set; }

    // Selection & packaging options
    /// <summary>deb | ipa | all</summary>
    public string PreferKind { get; set; } = "deb";
    public string? AssetPattern { get; set; }
    public string DefaultArchitecture { get; set; } = "iphoneos-arm";

    // Tracking
    public DateTimeOffset? LastSyncedUtc { get; set; }
    public string? LastSyncTagOrEtag { get; set; }
    public string? LastSyncSummary { get; set; }
}

public sealed class SyncItemOutcome
{
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string AssetName { get; set; } = "";
    /// <summary>Added | Updated | Skipped | Failed</summary>
    public string Action { get; set; } = "Skipped";
    public string PackageId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class SyncRunResult
{
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int SourcesProcessed { get; set; }
    public int AddedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public List<SyncItemOutcome> Items { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

public sealed class RepoStatusSummary
{
    public string RepoPath { get; set; } = "";
    public string Origin { get; set; } = "";
    public string Label { get; set; } = "";
    public int Port { get; set; }
    public string LanIp { get; set; } = "";
    public string LanUrl { get; set; } = "";
    public string SileoUrl { get; set; } = "";
    public int PackageCount { get; set; }
    public int EnabledPackageCount { get; set; }
    public int SyncSourceCount { get; set; }
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAssetDto>? Assets { get; set; }
}

public sealed class GitHubReleaseAssetDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }
}

public sealed class GitHubWorkflowRunsResponseDto
{
    [JsonPropertyName("workflow_runs")]
    public List<GitHubWorkflowRunDto>? WorkflowRuns { get; set; }
}

public sealed class GitHubWorkflowRunDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("head_sha")]
    public string? HeadSha { get; set; }

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }
}

public sealed class GitHubArtifactsResponseDto
{
    [JsonPropertyName("artifacts")]
    public List<GitHubArtifactDto>? Artifacts { get; set; }
}

public sealed class GitHubArtifactDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size_in_bytes")]
    public long SizeInBytes { get; set; }

    [JsonPropertyName("expired")]
    public bool Expired { get; set; }

    [JsonPropertyName("archive_download_url")]
    public string? ArchiveDownloadUrl { get; set; }
}

public sealed class GoogleDriveFileListDto
{
    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }

    [JsonPropertyName("files")]
    public List<GoogleDriveFileDto>? Files { get; set; }
}

public sealed class GoogleDriveFileDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("size")]
    public string? Size { get; set; }

    [JsonPropertyName("md5Checksum")]
    public string? Md5Checksum { get; set; }

    [JsonPropertyName("modifiedTime")]
    public string? ModifiedTime { get; set; }
}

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
[JsonSerializable(typeof(SyncSourceConfig))]
[JsonSerializable(typeof(List<SyncSourceConfig>))]
[JsonSerializable(typeof(SyncItemOutcome))]
[JsonSerializable(typeof(SyncRunResult))]
[JsonSerializable(typeof(RepoStatusSummary))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(List<GitHubReleaseDto>))]
[JsonSerializable(typeof(GitHubReleaseAssetDto))]
[JsonSerializable(typeof(GitHubWorkflowRunsResponseDto))]
[JsonSerializable(typeof(GitHubWorkflowRunDto))]
[JsonSerializable(typeof(GitHubArtifactsResponseDto))]
[JsonSerializable(typeof(GitHubArtifactDto))]
[JsonSerializable(typeof(GoogleDriveFileListDto))]
[JsonSerializable(typeof(GoogleDriveFileDto))]
public sealed partial class RepoJsonContext : JsonSerializerContext
{
}
