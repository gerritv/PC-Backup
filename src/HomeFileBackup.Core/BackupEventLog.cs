using System.Text.Json;

namespace HomeFileBackup.Core;

public sealed record BackupEventRecord(
    DateTimeOffset OccurredUtc,
    string RunId,
    string Status,
    string BackupType,
    string RepositoryPath,
    string Details);

/// <summary>Stores non-successful backup outcomes in a local append-only JSONL log.</summary>
public sealed class BackupEventLog
{
    public string LogPath
    {
        get
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localData))
                localData = Path.GetTempPath();
            return Path.Combine(localData, "HomeFileBackup", "Logs", "backup-events.jsonl");
        }
    }

    public async Task AppendAsync(
        string runId,
        string status,
        string backupType,
        string repositoryPath,
        string details,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        var record = new BackupEventRecord(DateTimeOffset.UtcNow, runId, status, backupType, repositoryPath, details);
        var line = JsonSerializer.Serialize(record) + Environment.NewLine;
        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
        await using var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public async Task<int> RecordInterruptedRunsAsync(
        BackupConfiguration configuration,
        IReadOnlyList<StagingRunReport> stagingRuns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(stagingRuns);
        if (stagingRuns.Count == 0)
            return 0;

        var recordedRunIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(LogPath))
        {
            foreach (var line in await File.ReadAllLinesAsync(LogPath, cancellationToken))
            {
                try
                {
                    var existing = JsonSerializer.Deserialize<BackupEventRecord>(line);
                    if (!string.IsNullOrWhiteSpace(existing?.RunId))
                        recordedRunIds.Add(existing.RunId);
                }
                catch (JsonException)
                {
                    // Ignore malformed entries so one damaged line does not block future logging.
                }
            }
        }

        var repository = new BackupRepository(configuration);
        var recorded = 0;
        foreach (var stagingRun in stagingRuns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!recordedRunIds.Add(stagingRun.RunId))
                continue;

            await AppendAsync(stagingRun.RunId, "Interrupted", "Unknown", repository.RootPath,
                $"Recovery found staging data ({stagingRun.Files} files, {stagingRun.Bytes} bytes; manifest {(stagingRun.HasManifest ? "present" : "absent")}).",
                cancellationToken);
            recorded++;
        }

        return recorded;
    }
}
