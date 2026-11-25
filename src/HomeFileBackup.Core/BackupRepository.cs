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

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
