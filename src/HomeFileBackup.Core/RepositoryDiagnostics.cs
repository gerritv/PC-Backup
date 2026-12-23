using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomeFileBackup.Core;

public sealed record RepositoryDiagnosticIssue(string Code, string Location, string Message);

public sealed record RepositoryVerificationReport(
    int RunDirectories,
    int ManifestsRead,
    int FilesChecked,
    int ObjectsChecked,
    long ObjectBytesChecked,
    IReadOnlyList<RepositoryDiagnosticIssue> Issues)
{
    public bool IsHealthy => Issues.Count == 0;
}

public sealed record StagingRunReport(
    string RunId,
    DateTimeOffset LastModifiedUtc,
    int Files,
    long Bytes,
    bool HasManifest);

public sealed record RepositoryRecoveryReport(
    int CompletedRunsFound,
    IReadOnlyList<StagingRunReport> StagingRuns,
    int UnreferencedObjectCandidates,
    long UnreferencedObjectBytes,
    IReadOnlyList<RepositoryDiagnosticIssue> Warnings);

public sealed record RetentionSetPreview(
    string FullRunId,
    DateTimeOffset CreatedUtc,
    bool WouldRetain,
    int RunCount,
    long LogicalFileBytes);

public sealed record RetentionProtectedRun(string RunId, BackupKind Kind, DateTimeOffset CreatedUtc);

public sealed record RepositoryRetentionPreview(
    int KeepFullSets,
    long? AvailableBytes,
    string? AvailableSpaceError,
    IReadOnlyList<RetentionSetPreview> Sets,
    IReadOnlyList<RetentionProtectedRun> ProtectedRuns);

public sealed record RepositoryRetentionResult(int DeletedRuns, int DeletedObjects, long ReclaimedBytes);

/// <summary>Integrity and conservative interrupted-run diagnostics for a backup repository.</summary>
public sealed class RepositoryDiagnostics
{
    private const int BufferSize = 1024 * 1024;

    public async Task<RepositoryRetentionPreview> PreviewRetentionAsync(
        BackupRepository repository,
        int? keepFullSets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var keepCount = keepFullSets ?? 2;
        if (keepCount < 1)
            throw new ArgumentOutOfRangeException(nameof(keepFullSets), "At least one Full set must be retained.");
        if (!Directory.Exists(repository.RootPath))
            return new RepositoryRetentionPreview(keepCount, null, "Repository directory does not exist.", [], []);

        await using (AcquireRepositoryLock(repository))
        {
            var runs = await repository.ListRunsAsync(cancellationToken);
            var fullRuns = runs
                .Where(run => run.Kind == BackupKind.Full && run.Verified && run.IsComplete)
                .OrderByDescending(run => run.CreatedUtc)
                .ToArray();
            var retainedIds = fullRuns.Take(keepCount)
                .Select(run => run.RunId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var assignedRunIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sets = new List<RetentionSetPreview>(fullRuns.Length);

            foreach (var fullRun in fullRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var setRuns = runs.Where(run =>
                    string.Equals(run.RunId, fullRun.RunId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(run.BaseRunId, fullRun.RunId, StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var run in setRuns)
                    assignedRunIds.Add(run.RunId);

                long logicalBytes = 0;
                foreach (var run in setRuns)
                foreach (var file in run.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    logicalBytes = checked(logicalBytes + file.Length);
                }

                sets.Add(new RetentionSetPreview(fullRun.RunId, fullRun.CreatedUtc,
                    retainedIds.Contains(fullRun.RunId), setRuns.Length, logicalBytes));
            }

            long? availableBytes = null;
            string? availableSpaceError = null;
            try
            {
                var repositoryPath = Path.GetFullPath(repository.RootPath);
                availableBytes = GetAvailableFreeBytes(repositoryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                availableSpaceError = exception.Message;
            }

            var protectedRuns = runs
                .Where(run => !assignedRunIds.Contains(run.RunId))
                .Select(run => new RetentionProtectedRun(run.RunId, run.Kind, run.CreatedUtc))
                .ToArray();
            return new RepositoryRetentionPreview(keepCount, availableBytes, availableSpaceError, sets, protectedRuns);
        }
    }

    public async Task<RepositoryRetentionResult> ApplyRetentionAsync(
        BackupRepository repository,
        int keepFullSets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (keepFullSets < 1) throw new ArgumentOutOfRangeException(nameof(keepFullSets));
        if (!Directory.Exists(repository.RootPath)) throw new DirectoryNotFoundException(repository.RootPath);
        await using var repositoryLock = AcquireRepositoryLock(repository);
        var runs = await repository.ListRunsAsync(cancellationToken);
        var fullRuns = runs.Where(run => run.Kind == BackupKind.Full && run.Verified && run.IsComplete)
            .OrderByDescending(run => run.CreatedUtc).ToArray();
        var retained = fullRuns.Take(keepFullSets).Select(run => run.RunId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var full in fullRuns)
        {
            var setRuns = runs.Where(run => run.RunId.Equals(full.RunId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(run.BaseRunId, full.RunId, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var run in setRuns)
            {
                if (!retained.Contains(full.RunId)) candidates.Add(run.RunId);
            }
        }

        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs.Where(run => !candidates.Contains(run.RunId)))
        foreach (var file in run.Files)
        {
            if (!IsValidSha256(file.Sha256)) throw new InvalidDataException($"Cannot safely prune: run {run.RunId} has an invalid object hash.");
            refs.Add(file.Sha256);
        }
        // Validate all protected runs before deleting any run data.
        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetFullPath(Path.Combine(repository.RunsPath, id));
            var runsRoot = Path.GetFullPath(repository.RunsPath) + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(runsRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe run directory encountered during retention.");
        }

        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Delete(Path.Combine(repository.RunsPath, id), recursive: true);
        }

        int deletedObjects = 0;
        long reclaimed = 0;
        // Interrupted staging may reference objects without a published run manifest.
        // Keep all objects until recovery has accounted for that staging data.
        if (Directory.Exists(repository.ObjectsPath) &&
            (!Directory.Exists(repository.StagingPath) || !Directory.EnumerateFileSystemEntries(repository.StagingPath).Any()))
        foreach (var objectFile in Directory.EnumerateFiles(repository.ObjectsPath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = Path.GetFileName(objectFile);
            if (!IsValidSha256(hash) || refs.Contains(hash)) continue;
            var info = new FileInfo(objectFile);
            reclaimed = checked(reclaimed + info.Length);
            info.Delete();
            deletedObjects++;
        }
        return new RepositoryRetentionResult(candidates.Count, deletedObjects, reclaimed);
    }

    public async Task<RepositoryRetentionResult> DeleteFullSetsAsync(
        BackupRepository repository,
        IReadOnlyCollection<string> fullRunIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(fullRunIds);
        if (!Directory.Exists(repository.RootPath)) throw new DirectoryNotFoundException(repository.RootPath);
        if (fullRunIds.Count == 0) return new RepositoryRetentionResult(0, 0, 0);
        await using var repositoryLock = AcquireRepositoryLock(repository);
        var runs = await repository.ListRunsAsync(cancellationToken);
        var requested = fullRunIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fullRuns = runs.Where(run => run.Kind == BackupKind.Full && run.Verified && run.IsComplete).ToArray();
        var selected = fullRuns.Where(run => requested.Contains(run.RunId)).ToArray();
        if (selected.Length != requested.Count)
            throw new InvalidDataException("One or more selected backup sets are missing or are not verified Full sets.");
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var full in selected)
        foreach (var run in runs.Where(run => run.RunId.Equals(full.RunId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(run.BaseRunId, full.RunId, StringComparison.OrdinalIgnoreCase)))
            candidates.Add(run.RunId);

        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs.Where(run => !candidates.Contains(run.RunId)))
        foreach (var file in run.Files)
        {
            if (!IsValidSha256(file.Sha256)) throw new InvalidDataException($"Cannot safely prune: run {run.RunId} has an invalid object hash.");
            refs.Add(file.Sha256);
        }
        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetFullPath(Path.Combine(repository.RunsPath, id));
            var runsRoot = Path.GetFullPath(repository.RunsPath) + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(runsRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe run directory encountered during cleanup.");
        }
        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Delete(Path.Combine(repository.RunsPath, id), recursive: true);
        }
        var deletedObjects = 0;
        long reclaimed = 0;
        if (Directory.Exists(repository.ObjectsPath) &&
            (!Directory.Exists(repository.StagingPath) || !Directory.EnumerateFileSystemEntries(repository.StagingPath).Any()))
        foreach (var objectFile in Directory.EnumerateFiles(repository.ObjectsPath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = Path.GetFileName(objectFile);
            if (!IsValidSha256(hash) || refs.Contains(hash)) continue;
            var info = new FileInfo(objectFile);
            reclaimed = checked(reclaimed + info.Length);
            info.Delete();
            deletedObjects++;
        }
        return new RepositoryRetentionResult(candidates.Count, deletedObjects, reclaimed);
    }

    private static long GetAvailableFreeBytes(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Repository free-space reporting requires Windows.");
        if (!GetDiskFreeSpaceEx(path, out var availableBytes, out _, out _))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException($"Could not query free space for '{path}': {error.Message}", error);
        }

        return checked((long)availableBytes);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string directoryName,
        out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    public async Task<RepositoryVerificationReport> VerifyAsync(
        BackupRepository repository,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var issues = new List<RepositoryDiagnosticIssue>();
        if (!Directory.Exists(repository.RootPath))
        {
            issues.Add(new RepositoryDiagnosticIssue("RepositoryMissing", repository.RootPath,
                "The repository directory does not exist."));
            return new RepositoryVerificationReport(0, 0, 0, 0, 0, issues);
        }

        await using var repositoryLock = AcquireRepositoryLock(repository);

        var runDirectories = Directory.Exists(repository.RunsPath)
            ? Directory.EnumerateDirectories(repository.RunsPath).ToArray()
            : [];
        var manifests = new List<(string RunId, BackupManifest Manifest)>();
        foreach (var runDirectory in runDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runId = Path.GetFileName(runDirectory);
            if (!BackupConfigurationStore.IsSafeSegment(runId))
            {
                issues.Add(new RepositoryDiagnosticIssue("InvalidRunDirectory", runDirectory,
                    "Run directory name is not a safe path segment."));
                continue;
            }

            if (!File.Exists(Path.Combine(runDirectory, "manifest.json")))
            {
                issues.Add(new RepositoryDiagnosticIssue("ManifestMissing", runDirectory,
                    "Published run directory has no manifest."));
                continue;
            }

            try
            {
                manifests.Add((runId, await repository.ReadManifestAsync(runId, cancellationToken)));
            }
            catch (Exception exception) when (IsRepositoryReadError(exception))
            {
                issues.Add(new RepositoryDiagnosticIssue("ManifestInvalid", runDirectory, exception.Message));
            }
        }

        var validHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (runId, manifest) in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!manifest.Verified)
                issues.Add(new RepositoryDiagnosticIssue("RunNotVerified", runId, "Run manifest is not marked verified."));
            if (!manifest.IsComplete)
                issues.Add(new RepositoryDiagnosticIssue("RunIncomplete", runId, "Run manifest records skipped or unreadable source files."));

            if (!Enum.IsDefined(manifest.Kind))
            {
                issues.Add(new RepositoryDiagnosticIssue("RunKindInvalid", runId, "Run manifest has an unknown backup type."));
            }
            else
            {
                try
                {
                    await repository.ValidateChainAsync(manifest, cancellationToken);
                }
                catch (Exception exception) when (IsRepositoryReadError(exception))
                {
                    issues.Add(new RepositoryDiagnosticIssue("ChainInvalid", runId, exception.Message));
                }
            }

            var sourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in manifest.Sources ?? [])
            {
                if (source is null)
                {
                    issues.Add(new RepositoryDiagnosticIssue("SourceInvalid", runId, "Manifest contains a null source entry."));
                    continue;
                }

                if (!BackupConfigurationStore.IsSafeSegment(source.SourceId) || !sourceIds.Add(source.SourceId))
                    issues.Add(new RepositoryDiagnosticIssue("SourceInvalid", runId,
                        "Manifest contains an unsafe or duplicate source ID."));
            }

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file is null)
                {
                    issues.Add(new RepositoryDiagnosticIssue("FileEntryInvalid", runId, "Manifest contains a null file entry."));
                    continue;
                }

                if (file.Length < 0 || !sourceIds.Contains(file.SourceId) || !IsSafeRelativePath(file.RelativePath))
                {
                    issues.Add(new RepositoryDiagnosticIssue("FileEntryInvalid", runId,
                        $"Manifest file entry is invalid: {file.RelativePath}"));
                    continue;
                }

                if (!seenPaths.Add($"{file.SourceId}/{file.RelativePath.Replace('\\', '/') }"))
                    issues.Add(new RepositoryDiagnosticIssue("DuplicateFilePath", runId,
                        $"Manifest contains a duplicate path: {file.RelativePath}"));

                string expectedObjectPath;
                string normalizedHash;
                try
                {
                    expectedObjectPath = Path.GetRelativePath(repository.RootPath, repository.GetObjectPath(file.Sha256))
                        .Replace('\\', '/');
                    normalizedHash = file.Sha256.ToLowerInvariant();
                }
                catch (Exception exception) when (exception is ArgumentException or NullReferenceException)
                {
                    issues.Add(new RepositoryDiagnosticIssue("ObjectReferenceInvalid", runId,
                        $"Manifest contains an invalid SHA-256 for {file.RelativePath}."));
                    continue;
                }

                validHashes.Add(normalizedHash);
                if (!string.Equals(expectedObjectPath, file.ObjectPath, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new RepositoryDiagnosticIssue("ObjectPathInvalid", runId,
                        $"Object path does not match SHA-256 for {file.RelativePath}."));
                }
            }
        }

        var checkedObjects = new Dictionary<string, (bool Valid, long Length)>(StringComparer.OrdinalIgnoreCase);
        var filesChecked = 0;
        long bytesChecked = 0;
        foreach (var (runId, manifest) in manifests)
        {
            foreach (var file in manifest.Files ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file is null)
                    continue;
                if (file.Length < 0 || !IsValidSha256(file.Sha256) || !validHashes.Contains(file.Sha256))
                    continue;

                var hash = file.Sha256.ToLowerInvariant();
                if (!checkedObjects.TryGetValue(hash, out var objectState))
                {
                    var objectPath = repository.GetObjectPath(hash);
                    if (!File.Exists(objectPath))
                    {
                        issues.Add(new RepositoryDiagnosticIssue("ObjectMissing", objectPath,
                            $"Object referenced by run {runId} is missing."));
                        objectState = (false, -1);
                    }
                    else
                    {
                        try
                        {
                            var (actualHash, actualLength) = await HashFileAsync(objectPath, cancellationToken);
                            bytesChecked += actualLength;
                            objectState = (string.Equals(actualHash, hash, StringComparison.Ordinal), actualLength);
                            if (!objectState.Valid)
                                issues.Add(new RepositoryDiagnosticIssue("ObjectHashMismatch", objectPath,
                                    "Stored object content does not match its SHA-256 name."));
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception) when (IsRepositoryReadError(exception))
                        {
                            issues.Add(new RepositoryDiagnosticIssue("ObjectUnreadable", objectPath, exception.Message));
                            objectState = (false, -1);
                        }
                    }

                    checkedObjects.Add(hash, objectState);
                }

                filesChecked++;
                if (objectState.Valid && objectState.Length != file.Length)
                    issues.Add(new RepositoryDiagnosticIssue("ObjectLengthMismatch", runId,
                        $"Stored object length does not match manifest entry: {file.RelativePath}"));
            }
        }

        return new RepositoryVerificationReport(
            runDirectories.Length,
            manifests.Count,
            filesChecked,
            checkedObjects.Count,
            bytesChecked,
            issues);
    }

    public async Task<RepositoryRecoveryReport> InspectRecoveryAsync(
        BackupRepository repository,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (!Directory.Exists(repository.RootPath))
            return new RepositoryRecoveryReport(0, [], 0, 0, []);

        await using (AcquireRepositoryLock(repository))
        {
            var warnings = new List<RepositoryDiagnosticIssue>();
            var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completedRuns = Directory.Exists(repository.RunsPath)
                ? Directory.EnumerateDirectories(repository.RunsPath).ToArray()
                : [];
            foreach (var runDirectory in completedRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var runId = Path.GetFileName(runDirectory);
                var manifestPath = Path.Combine(runDirectory, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    warnings.Add(new RepositoryDiagnosticIssue("PublishedRunWithoutManifest", runDirectory,
                        "This directory cannot be listed or restored as a run."));
                    continue;
                }

                await AddManifestReferencesAsync(manifestPath, runId, referencedHashes, warnings, cancellationToken);
            }

            var stagingRuns = new List<StagingRunReport>();
            if (Directory.Exists(repository.StagingPath))
            {
                foreach (var stagingDirectory in Directory.EnumerateDirectories(repository.StagingPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var runId = Path.GetFileName(stagingDirectory);
                    var manifestPath = Path.Combine(stagingDirectory, "manifest.json");
                    var files = Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.AllDirectories).ToArray();
                    long bytes = 0;
                    foreach (var file in files)
                    {
                        try { bytes += new FileInfo(file).Length; }
                        catch (IOException) { }
                    }

                    var hasManifest = File.Exists(manifestPath);
                    stagingRuns.Add(new StagingRunReport(runId,
                        new DateTimeOffset(Directory.GetLastWriteTimeUtc(stagingDirectory), TimeSpan.Zero),
                        files.Length, bytes, hasManifest));
                    if (hasManifest)
                        await AddManifestReferencesAsync(manifestPath, runId, referencedHashes, warnings, cancellationToken);
                }
            }

            var objectCandidates = 0;
            long candidateBytes = 0;
            if (Directory.Exists(repository.ObjectsPath))
            {
                foreach (var objectFile in Directory.EnumerateFiles(repository.ObjectsPath, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var hash = Path.GetFileName(objectFile);
                    var prefix = Path.GetFileName(Path.GetDirectoryName(objectFile));
                    if (!IsValidSha256(hash) || !string.Equals(prefix, hash[..2], StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add(new RepositoryDiagnosticIssue("UnexpectedObjectFile", objectFile,
                            "File does not use the repository's SHA-256 object layout."));
                        continue;
                    }

                    if (referencedHashes.Contains(hash))
                        continue;

                    objectCandidates++;
                    try { candidateBytes += new FileInfo(objectFile).Length; }
                    catch (IOException exception)
                    {
                        warnings.Add(new RepositoryDiagnosticIssue("ObjectSizeUnavailable", objectFile, exception.Message));
                    }
                }
            }

            return new RepositoryRecoveryReport(completedRuns.Length, stagingRuns, objectCandidates, candidateBytes, warnings);
        }
    }

    private static async Task AddManifestReferencesAsync(
        string manifestPath,
        string runId,
        ISet<string> referencedHashes,
        ICollection<RepositoryDiagnosticIssue> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, BackupRepository.JsonOptions, cancellationToken);
            if (manifest is null || manifest.SchemaVersion != 1 || manifest.RunId != runId)
            {
                warnings.Add(new RepositoryDiagnosticIssue("RecoveryManifestInvalid", manifestPath,
                    "Manifest schema or run ID is invalid; orphan-object assessment may be incomplete."));
                return;
            }

            foreach (var file in manifest.Files ?? [])
            {
                if (file is null)
                {
                    warnings.Add(new RepositoryDiagnosticIssue("RecoveryFileEntryInvalid", manifestPath,
                        "Manifest contains a null file entry; orphan-object assessment may be incomplete."));
                    continue;
                }

                if (IsValidSha256(file.Sha256))
                    referencedHashes.Add(file.Sha256);
                else
                    warnings.Add(new RepositoryDiagnosticIssue("RecoveryHashInvalid", manifestPath,
                        "Manifest contains an invalid object hash; orphan-object assessment may be incomplete."));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsRepositoryReadError(exception))
        {
            warnings.Add(new RepositoryDiagnosticIssue("RecoveryManifestUnreadable", manifestPath,
                $"{exception.Message} Orphan-object assessment may be incomplete."));
        }
    }

    private static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            return false;
        var segments = path.Replace('\\', '/').Split('/');
        return segments.All(segment => !string.IsNullOrWhiteSpace(segment) && segment is not "." and not ".." &&
            segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    private static bool IsValidSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static bool IsRepositoryReadError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            InvalidDataException or JsonException;

    private static FileStream AcquireRepositoryLock(BackupRepository repository)
    {
        try
        {
            return new FileStream(Path.Combine(repository.RootPath, ".backup.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                "Could not acquire the repository lock. A backup or another diagnostic may be running; retry when it finishes.", exception);
        }
    }

    private static async Task<(string Hash, long Length)> HashFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            length += read;
        }

        return (Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), length);
    }
}
