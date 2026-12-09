using RepoDrop.Core.Models;
using RepoDrop.Core.Workspace;

namespace RepoDrop.Core.Sync;

public sealed class RepoSyncEngine : IDisposable
{
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly GitHubSyncClient github;
    private readonly GoogleDriveSyncClient gdrive;

    public RepoSyncEngine(HttpClient? httpClient = null)
    {
        ownsHttp = httpClient is null;
        http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        github = new GitHubSyncClient(http);
        gdrive = new GoogleDriveSyncClient(http);
    }

    public async Task<SyncRunResult> SyncAsync(
        RepoWorkspace workspace,
        string? selector = null,
        string? baseUrl = null,
        CancellationToken ct = default)
    {
        var result = new SyncRunResult { StartedUtc = DateTimeOffset.UtcNow };
        var allSources = workspace.GetSyncSources();

        List<SyncSourceConfig> targets;
        if (string.IsNullOrWhiteSpace(selector))
        {
            targets = allSources.Where(s => s.Enabled).ToList();
        }
        else
        {
            string clean = selector.Trim();
            targets = allSources.Where(s =>
                string.Equals(s.Id, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Repository, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.DriveFolderId, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.DriveFileId, clean, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        foreach (var source in targets)
        {
            ct.ThrowIfCancellationRequested();
            result.SourcesProcessed++;
            try
            {
                (List<SyncItemOutcome> items, string? tagOrMarker) = source.Kind.ToLowerInvariant() switch
                {
                    "github" => await github.SyncAsync(workspace, source, baseUrl, ct).ConfigureAwait(false),
                    "gdrive" => await gdrive.SyncAsync(workspace, source, baseUrl, ct).ConfigureAwait(false),
                    _ => throw new InvalidDataException($"Unsupported sync source kind '{source.Kind}'.")
                };

                result.Items.AddRange(items);
                int added = items.Count(i => i.Action == "Added");
                int updated = items.Count(i => i.Action == "Updated");
                int skipped = items.Count(i => i.Action == "Skipped");
                int failed = items.Count(i => i.Action == "Failed");

                result.AddedCount += added;
                result.UpdatedCount += updated;
                result.SkippedCount += skipped;
                result.FailedCount += failed;

                string summary = $"+{added} / ~{updated} / ={skipped}" +
                    (string.IsNullOrWhiteSpace(tagOrMarker) ? "" : $" ({tagOrMarker})");
                workspace.UpdateSyncSourceStatus(source.Id, tagOrMarker, summary);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.FailedCount++;
                string err = $"{source.Name}: {ex.Message}";
                result.Errors.Add(err);
                result.Items.Add(new SyncItemOutcome
                {
                    SourceId = source.Id,
                    SourceName = source.Name,
                    AssetName = source.Repository ?? source.DriveFolderId ?? source.DriveFileId ?? source.Name,
                    Action = "Failed",
                    Message = ex.Message
                });
                workspace.UpdateSyncSourceStatus(source.Id, null, $"Error: {ex.Message}");
            }
        }

        result.FinishedUtc = DateTimeOffset.UtcNow;
        return result;
    }

    public void Dispose()
    {
        if (ownsHttp)
            http.Dispose();
    }
}
