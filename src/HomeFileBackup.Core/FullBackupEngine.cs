using System.Security.Cryptography;
using System.Text.Json;

namespace HomeFileBackup.Core;
public sealed class FullBackupEngine
{
    private const int BufferSize = 1024 * 1024;

    public async Task<BackupManifest> CreateAsync(
        BackupConfiguration configuration,
        BackupKind kind = BackupKind.Full,
        Action<BackupProgress>? reportProgress = null,
        CancellationToken cancellationToken = default,
        Action<string>? runIdCreated = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (configuration.UseVssSnapshots)
        {
            await using var snapshots = await VssSnapshotSet.CreateAsync(configuration.Sources, cancellationToken);
            var snapshotConfiguration = snapshots.MapSources(configuration) with { UseVssSnapshots = false };
            return await CreateAsync(snapshotConfiguration, kind, reportProgress, cancellationToken, runIdCreated);
        }
        var startedUtc = DateTimeOffset.UtcNow;
        var runId = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        runIdCreated?.Invoke(runId);
        var repository = new BackupRepository(configuration);
        if (configuration.MinimumFreeSpaceGiB > 0)
        {
            var available = RepositorySpace.GetAvailableBytes(repository.RootPath);
            var threshold = checked(configuration.MinimumFreeSpaceGiB * 1024L * 1024 * 1024);
            if (available < threshold)
                throw new IOException($"Backup stopped: repository has {available / (1024d * 1024 * 1024):N1} GiB free, below the configured {configuration.MinimumFreeSpaceGiB:N0} GiB minimum.");
        }
        string? parentRunId = null;
        string? baseRunId = null;
        if (kind != BackupKind.Full)
        {
            var runs = await repository.ListRunsAsync(cancellationToken);
            var latestFull = runs.FirstOrDefault(run => run.Kind == BackupKind.Full && run.Verified && run.IsComplete);
            if (latestFull is null)
            {
                throw new InvalidOperationException("A verified, complete Full run is required before Differential or Incremental backups.");
            }

            baseRunId = latestFull.RunId;
            if (kind == BackupKind.Differential)
            {
                parentRunId = baseRunId;
            }
            else
            {
                var latest = runs.FirstOrDefault(run => run.Verified && run.IsComplete);
                if (latest is null || !IsInChain(latest, baseRunId, runs))
                {
                    throw new InvalidOperationException("The latest complete run is not part of the current Full backup chain; create a new Full backup first.");
                }
                parentRunId = latest.RunId;
            }
        }
        foreach (var source in configuration.Sources)
        {
            if (PathsOverlap(repository.RootPath, source.Path))
            {
                throw new InvalidOperationException($"Backup repository overlaps source root {source.Path}; choose a separate destination.");
            }
        }
        var stagingRunPath = Path.Combine(repository.StagingPath, runId);
        var finalRunPath = Path.Combine(repository.RunsPath, runId);
        Directory.CreateDirectory(repository.RootPath);
        await using var runLock = new FileStream(Path.Combine(repository.RootPath, ".backup.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(repository.ObjectsPath);
        Directory.CreateDirectory(repository.RunsPath);
        Directory.CreateDirectory(stagingRunPath);

        var issues = new List<ScanIssue>();
        var sources = new List<ManifestSource>();
        var scannedFiles = new List<(SourceDefinition Source, ScannedFile File)>();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var scanner = new SourceScanner();

        try
        {
            foreach (var source in configuration.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sources.Add(new ManifestSource
                {
                    SourceId = source.Id,
                    Name = source.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(source.Path)),
                    OriginalPath = source.Path
                });

                var scan = scanner.Scan(
                    source.Path,
                    progress => reportProgress?.Invoke(new BackupProgress(
                        BackupProgressPhase.Scanning, progress.CurrentPath, progress.FilesInspected, 0,
                        0, 0, elapsed.Elapsed)),
                    cancellationToken,
                    source.ExcludePatterns,
                    probeReadAccess: false);
                scannedFiles.AddRange(scan.LocalFiles.Select(file => (source, file)));
                issues.AddRange(scan.Issues);
            }

            var totalBytes = scannedFiles.Sum(item => item.File.Length);
            long bytesProcessed = 0;
            long sourceBytesRead = 0;
            long sourceReadTicks = 0;
            long repositoryBytesWritten = 0;
            long repositoryWriteTicks = 0;
            var filesProcessed = 0;
            var manifestFiles = new List<ManifestFile>(scannedFiles.Count);
            var verifiedObjects = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (source, file) in scannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Hashing, file.FullPath,
                    filesProcessed, scannedFiles.Count, bytesProcessed, totalBytes, elapsed.Elapsed));

                string? temporaryObjectPath = null;
                try
                {
                    var before = new FileInfo(file.FullPath);
                    before.Refresh();
                    var expectedLength = before.Length;
                    var expectedWriteTime = before.LastWriteTimeUtc;
                    string hash;
                    long sourceLength;
                    using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        await using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, BufferSize,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        var buffer = new byte[BufferSize];
                        sourceLength = 0;
                        int read;
                        while (true)
                        {
                            var readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                            read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                            sourceReadTicks += System.Diagnostics.Stopwatch.GetElapsedTime(readStarted).Ticks;
                            if (read == 0)
                                break;
                            sourceBytesRead += read;
                            hasher.AppendData(buffer, 0, read);
                            sourceLength += read;
                            bytesProcessed += read;
                        }
                        hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    }

                    var afterHash = new FileInfo(file.FullPath);
                    afterHash.Refresh();
                    if (sourceLength != expectedLength || afterHash.Length != expectedLength ||
                        afterHash.LastWriteTimeUtc != expectedWriteTime)
                    {
                        issues.Add(new ScanIssue(file.FullPath, ScanIssueKind.ChangedDuringRead,
                            "File size or write time changed while its content was being hashed; it was omitted from this run."));
                        continue;
                    }

                    var objectPath = repository.GetObjectPath(hash);
                    Directory.CreateDirectory(Path.GetDirectoryName(objectPath)!);
                    if (File.Exists(objectPath))
                    {
                        if (verifiedObjects.Add(hash))
                        {
                            var existingHash = await HashFileAsync(objectPath, cancellationToken);
                            if (!string.Equals(existingHash, hash, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"An existing content object failed its SHA-256 check and was not replaced. " +
                                    $"Source file: {file.FullPath}. Repository object: {objectPath}. " +
                                    $"Expected SHA-256: {hash}. Actual SHA-256: {existingHash}.");
                            }
                        }
                    }
                    else
                    {
                        temporaryObjectPath = Path.Combine(stagingRunPath, $"object-{Guid.NewGuid():N}.tmp");
                        reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Copying, file.FullPath,
                            filesProcessed, scannedFiles.Count, bytesProcessed, totalBytes, elapsed.Elapsed));
                        string copiedHash;
                        long copiedLength;
                        using (var copyHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                        {
                            await using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete, BufferSize,
                                FileOptions.Asynchronous | FileOptions.SequentialScan);
                            await using var output = new FileStream(temporaryObjectPath, FileMode.CreateNew, FileAccess.Write,
                                FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
                            var buffer = new byte[BufferSize];
                            copiedLength = 0;
                            int read;
                            while (true)
                            {
                                var readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                                read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                                sourceReadTicks += System.Diagnostics.Stopwatch.GetElapsedTime(readStarted).Ticks;
                                if (read == 0)
                                    break;
                                sourceBytesRead += read;
                                var writeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                                repositoryWriteTicks += System.Diagnostics.Stopwatch.GetElapsedTime(writeStarted).Ticks;
                                repositoryBytesWritten += read;
                                copyHasher.AppendData(buffer, 0, read);
                                copiedLength += read;
                            }
                            var flushStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                            await output.FlushAsync(cancellationToken);
                            repositoryWriteTicks += System.Diagnostics.Stopwatch.GetElapsedTime(flushStarted).Ticks;
                            copiedHash = Convert.ToHexString(copyHasher.GetHashAndReset()).ToLowerInvariant();
                        }

                        var afterCopy = new FileInfo(file.FullPath);
                        afterCopy.Refresh();
                        if (copiedLength != sourceLength || !string.Equals(copiedHash, hash, StringComparison.Ordinal) ||
                            afterCopy.Length != expectedLength || afterCopy.LastWriteTimeUtc != expectedWriteTime)
                        {
                            File.Delete(temporaryObjectPath);
                            temporaryObjectPath = null;
                            issues.Add(new ScanIssue(file.FullPath, ScanIssueKind.ChangedDuringRead,
                                "File content changed between hashing and object storage; it was omitted from this run."));
                            continue;
                        }

                        File.Move(temporaryObjectPath, objectPath);
                        temporaryObjectPath = null;
                        reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Verifying, file.FullPath,
                            filesProcessed, scannedFiles.Count, bytesProcessed, totalBytes, elapsed.Elapsed));
                        var storedHash = await HashFileAsync(objectPath, cancellationToken);
                        if (!string.Equals(storedHash, hash, StringComparison.Ordinal))
                        {
                            File.Delete(objectPath);
                            issues.Add(new ScanIssue(file.FullPath, ScanIssueKind.Unreadable,
                                "Stored object did not match its SHA-256 after writing; it was omitted from this run."));
                            continue;
                        }
                        verifiedObjects.Add(hash);
                    }

                    manifestFiles.Add(new ManifestFile
                    {
                        SourceId = source.Id,
                        RelativePath = file.RelativePath,
                        Length = sourceLength,
                        LastWriteTimeUtc = new DateTimeOffset(afterHash.LastWriteTimeUtc, TimeSpan.Zero),
                        Attributes = file.Attributes,
                        Sha256 = hash,
                        ObjectPath = Path.GetRelativePath(repository.RootPath, objectPath).Replace('\\', '/')
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    issues.Add(new ScanIssue(file.FullPath, ScanIssueKind.Unreadable, exception.Message));
                }
                finally
                {
                    if (temporaryObjectPath is not null && File.Exists(temporaryObjectPath))
                    {
                        File.Delete(temporaryObjectPath);
                    }
                    filesProcessed++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var manifest = new BackupManifest
            {
                RunId = runId,
                MachineId = configuration.MachineId,
                Kind = kind,
                ParentRunId = parentRunId,
                BaseRunId = baseRunId,
                StartedUtc = startedUtc,
                CreatedUtc = DateTimeOffset.UtcNow,
                Verified = true,
                IsComplete = issues.All(issue => issue.Kind == ScanIssueKind.ReparsePointSkipped),
                Sources = sources,
                Files = manifestFiles,
                Issues = issues,
                IoStatistics = new BackupIoStatistics
                {
                    SourceBytesRead = sourceBytesRead,
                    SourceReadDuration = TimeSpan.FromTicks(sourceReadTicks),
                    RepositoryBytesWritten = repositoryBytesWritten,
                    RepositoryWriteDuration = TimeSpan.FromTicks(repositoryWriteTicks)
                }
            };

            reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Publishing, finalRunPath,
                filesProcessed, scannedFiles.Count, bytesProcessed, totalBytes, elapsed.Elapsed));
            var manifestPath = Path.Combine(stagingRunPath, "manifest.json");
            await using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, BackupRepository.JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            Directory.Move(stagingRunPath, finalRunPath);
            return manifest;
        }
        catch
        {
            // Leave the staging directory for diagnosis/recovery. It is never listed as a completed run.
            throw;
        }
    }

    private static bool IsInChain(BackupManifest run, string baseRunId, IReadOnlyList<BackupManifest> runs)
    {
        var byId = runs.ToDictionary(item => item.RunId, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = run;
        while (seen.Add(current.RunId))
        {
            if (current.RunId == baseRunId) return true;
            if (current.ParentRunId is null || !byId.TryGetValue(current.ParentRunId, out var parent)) return false;
            current = parent;
        }
        return false;
    }

    private static bool PathsOverlap(string firstPath, string secondPath)
    {
        var first = Path.TrimEndingDirectorySeparator(Path.GetFullPath(firstPath));
        var second = Path.TrimEndingDirectorySeparator(Path.GetFullPath(secondPath));
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var separator = Path.DirectorySeparatorChar.ToString();
        return first.StartsWith(second + separator, StringComparison.OrdinalIgnoreCase) ||
               second.StartsWith(first + separator, StringComparison.OrdinalIgnoreCase);
    }
    internal static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
