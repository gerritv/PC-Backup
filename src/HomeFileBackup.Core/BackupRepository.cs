using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeFileBackup.Core;

public sealed class BackupRepository
{
    public BackupRepository(BackupConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        RootPath = Path.Combine(configuration.RepositoryPath, configuration.MachineId);
        ObjectsPath = Path.Combine(RootPath, "Objects");
        RunsPath = Path.Combine(RootPath, "Runs");
        StagingPath = Path.Combine(RootPath, "Staging");
    }

    public string RootPath { get; }
    public string ObjectsPath { get; }
    public string RunsPath { get; }
    public string StagingPath { get; }

    public string GetRunManifestPath(string runId)
    {
        if (!BackupConfigurationStore.IsSafeSegment(runId))
        {
            throw new ArgumentException("Run ID is not a safe path segment.", nameof(runId));
        }

        return Path.Combine(RunsPath, runId, "manifest.json");
    }

    public string GetObjectPath(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || sha256.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("Expected a 64-character SHA-256 hash.", nameof(sha256));
        }

        var normalized = sha256.ToLowerInvariant();
        return Path.Combine(ObjectsPath, normalized[..2], normalized);
    }

    public async Task<BackupManifest> ReadManifestAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(GetRunManifestPath(runId), FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Backup manifest is empty or invalid.");
        if (manifest.SchemaVersion != 1 || manifest.RunId != runId)
        {
            throw new InvalidDataException("Backup manifest schema or run ID is invalid.");
        }

        return manifest;
    }

    public async Task<IReadOnlyList<BackupManifest>> ListRunsAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(RunsPath))
        {
            return [];
        }

        var manifests = new List<BackupManifest>();
        foreach (var runDirectory in Directory.EnumerateDirectories(RunsPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(runDirectory, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            var runId = Path.GetFileName(runDirectory);
            manifests.Add(await ReadManifestAsync(runId, cancellationToken));
        }

        return manifests.OrderByDescending(manifest => manifest.CreatedUtc).ToArray();
    }

    public async Task ValidateChainAsync(BackupManifest manifest, CancellationToken cancellationToken = default)
    {
        if (manifest.Kind == BackupKind.Full)
        {
            if (manifest.ParentRunId is not null || manifest.BaseRunId is not null)
                throw new InvalidDataException("Full run must not reference a parent or base run.");
            return;
        }

        if (manifest.BaseRunId is null || manifest.ParentRunId is null ||
            !BackupConfigurationStore.IsSafeSegment(manifest.BaseRunId) ||
            !BackupConfigurationStore.IsSafeSegment(manifest.ParentRunId))
            throw new InvalidDataException("Differential or Incremental run has missing or invalid chain links.");

        var baseRun = await ReadManifestAsync(manifest.BaseRunId, cancellationToken);
        if (baseRun.Kind != BackupKind.Full || !baseRun.Verified || !baseRun.IsComplete)
            throw new InvalidDataException("Backup chain references a Full run that is not verified and complete.");

        if (manifest.Kind == BackupKind.Differential)
        {
            if (manifest.ParentRunId != manifest.BaseRunId)
                throw new InvalidDataException("Differential parent must be its Full base.");
            return;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = manifest;
        while (current.RunId != manifest.BaseRunId)
        {
            if (!visited.Add(current.RunId) || current.ParentRunId is null)
                throw new InvalidDataException("Incremental backup chain is cyclic or does not reach its Full base.");
            current = await ReadManifestAsync(current.ParentRunId, cancellationToken);
            if (!current.Verified || !current.IsComplete)
                throw new InvalidDataException("Incremental backup chain contains an incomplete run.");
            if (current.RunId == manifest.BaseRunId)
            {
                if (current.Kind != BackupKind.Full)
                    throw new InvalidDataException("Incremental backup chain base is not a Full run.");
            }
            else if (current.BaseRunId != manifest.BaseRunId)
            {
                throw new InvalidDataException("Incremental backup chain contains an incomplete run or a different base.");
            }
        }
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
