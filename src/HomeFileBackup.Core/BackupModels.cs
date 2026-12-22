using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeFileBackup.Core;

public sealed record SourceDefinition
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public required string Path { get; init; }
    public List<string> ExcludePatterns { get; init; } = [];
}

public sealed record BackupConfiguration
{
    public int SchemaVersion { get; init; } = 1;
    public required string MachineId { get; init; }
    public required string RepositoryPath { get; init; }
    public List<SourceDefinition> Sources { get; init; } = [];
    public BackupEmailNotification? EmailNotification { get; init; }
    public int KeepFullSets { get; init; } = 2;
    public long MinimumFreeSpaceGiB { get; init; } = 0;
    public bool UseVssSnapshots { get; init; }
}

public sealed record BackupEmailNotification
{
    public bool Enabled { get; init; }
    public string Subject { get; init; } = "Home File Backup report";
    public List<string> Recipients { get; init; } = [];
}

public enum BackupKind
{
    Full,
    Differential,
    Incremental
}

public enum BackupProgressPhase
{
    Scanning,
    Hashing,
    Copying,
    Verifying,
    Publishing,
    Restoring
}

public sealed record BackupProgress(
    BackupProgressPhase Phase,
    string CurrentPath,
    int FilesProcessed,
    int TotalFiles,
    long BytesProcessed,
    long TotalBytes,
    TimeSpan Elapsed);

public sealed record BackupIoStatistics
{
    public long SourceBytesRead { get; init; }
    public TimeSpan SourceReadDuration { get; init; }
    public long RepositoryBytesWritten { get; init; }
    public TimeSpan RepositoryWriteDuration { get; init; }

    [JsonIgnore]
    public double? SourceReadMiBPerSecond => SourceReadDuration > TimeSpan.Zero
        ? SourceBytesRead / (1024d * 1024d) / SourceReadDuration.TotalSeconds
        : null;

    [JsonIgnore]
    public double? RepositoryWriteMiBPerSecond => RepositoryWriteDuration > TimeSpan.Zero
        ? RepositoryBytesWritten / (1024d * 1024d) / RepositoryWriteDuration.TotalSeconds
        : null;
}

/// <summary>A complete point-in-time namespace; objects hold the file content.</summary>
public sealed record BackupManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string RunId { get; init; }
    public required string MachineId { get; init; }
    public required BackupKind Kind { get; init; }
    public string? ParentRunId { get; init; }
    public string? BaseRunId { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public required DateTimeOffset CreatedUtc { get; init; }
    public bool Verified { get; init; }
    public bool IsComplete { get; init; }
    public List<ManifestSource> Sources { get; init; } = [];
    public List<ManifestFile> Files { get; init; } = [];
    public List<ScanIssue> Issues { get; init; } = [];
    public BackupIoStatistics IoStatistics { get; init; } = new();
}

public sealed record ManifestSource
{
    public required string SourceId { get; init; }
    public required string Name { get; init; }
    public required string OriginalPath { get; init; }
}

public sealed record ManifestFile
{
    public required string SourceId { get; init; }
    public required string RelativePath { get; init; }
    public required long Length { get; init; }
    public required DateTimeOffset LastWriteTimeUtc { get; init; }
    public required FileAttributes Attributes { get; init; }
    public required string Sha256 { get; init; }
    public required string ObjectPath { get; init; }
}

public static class BackupConfigurationStore
{
    public const string DefaultFileName = "backup.config.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task SaveAsync(
        BackupConfiguration configuration,
        string path,
        CancellationToken cancellationToken = default)
        => await SaveCoreAsync(configuration, path, overwrite: false, cancellationToken);

    public static async Task SaveReplacingAsync(
        BackupConfiguration configuration,
        string path,
        CancellationToken cancellationToken = default)
        => await SaveCoreAsync(configuration, path, overwrite: true, cancellationToken);

    private static async Task SaveCoreAsync(
        BackupConfiguration configuration,
        string path,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        Validate(configuration);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("Configuration path must include a directory.", nameof(path));
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, configuration, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, fullPath, overwrite);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public static async Task<BackupConfiguration> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var configuration = await JsonSerializer.DeserializeAsync<BackupConfiguration>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Configuration file is empty or invalid.");
        Validate(configuration);
        return configuration;
    }

    private static void Validate(BackupConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.SchemaVersion != 1)
        {
            throw new InvalidDataException($"Unsupported configuration schema version: {configuration.SchemaVersion}.");
        }

        if (configuration.KeepFullSets < 1)
            throw new InvalidDataException("KeepFullSets must be at least 1.");
        if (configuration.MinimumFreeSpaceGiB < 0)
            throw new InvalidDataException("MinimumFreeSpaceGiB cannot be negative.");

        if (!IsSafeSegment(configuration.MachineId))
        {
            throw new InvalidDataException("MachineId must be a non-empty directory-safe name.");
        }

        if (string.IsNullOrWhiteSpace(configuration.RepositoryPath) ||
            !Path.IsPathFullyQualified(configuration.RepositoryPath))
        {
            throw new InvalidDataException("RepositoryPath must be an absolute path (a UNC path is recommended).");
        }

        if (configuration.Sources.Count == 0)
        {
            throw new InvalidDataException("At least one source root must be configured.");
        }

        if (configuration.Sources.Any(source => !IsSafeSegment(source.Id) ||
                                                 string.IsNullOrWhiteSpace(source.Path) ||
                                                 !Path.IsPathFullyQualified(source.Path)))
        {
            throw new InvalidDataException("Each source needs a safe ID and an absolute path.");
        }

        if (configuration.Sources.Select(source => source.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
            configuration.Sources.Count)
        {
            throw new InvalidDataException("Source IDs must be unique.");
        }
    }

    internal static bool IsSafeSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value is not "." and not ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        value.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) < 0;
}
