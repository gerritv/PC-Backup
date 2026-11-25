using System.Security.Cryptography;
using System.Text.Json;

namespace HomeFileBackup.Core;

public sealed class FullBackupEngine
{
    private const int BufferSize = 1024 * 1024;

    public async Task<BackupManifest> CreateAsync(
        BackupConfiguration configuration,
        Action<BackupProgress>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var repository = new BackupRepository(configuration);
        foreach (var source in configuration.Sources)
        {
            if (PathsOverlap(repository.RootPath, source.Path))
            {
                throw new InvalidOperationException($"Backup repository overlaps source root {source.Path}; choose a separate destination.");
            }
        }
        var runId = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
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
            var filesProcessed = 0;
            var manifestFiles = new List<ManifestFile>(scannedFiles.Count);

            foreach (var (source, file) in scannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Copying, file.FullPath,
                    filesProcessed, scannedFiles.Count, bytesProcessed, totalBytes, elapsed.Elapsed));

                string? temporaryObjectPath = null;
                try
                {
                    var before = new FileInfo(file.FullPath);
                    before.Refresh();
                    var expectedLength = before.Length;
                    var expectedWriteTime = before.LastWriteTimeUtc;
                    temporaryObjectPath = Path.Combine(stagingRunPath, $"object-{Guid.NewGuid():N}.tmp");
                    string hash;
                    long copiedLength;

                    try
                    {
                        await using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, BufferSize,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var output = new FileStream(temporaryObjectPath, FileMode.CreateNew, FileAccess.Write,
                            FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[BufferSize];
                        copiedLength = 0;
                        int read;
                        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            hasher.AppendData(buffer, 0, read);
                            copiedLength += read;
                            bytesProcessed += read;
                        }

                        await output.FlushAsync(cancellationToken);
                        hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    }
                    catch
                    {
                        if (File.Exists(temporaryObjectPath))
                        {
                            File.Delete(temporaryObjectPath);
                        }

                        throw;
                    }

                    var after = new FileInfo(file.FullPath);
                    after.Refresh();
                    if (copiedLength != expectedLength || after.Length != expectedLength ||
                        after.LastWriteTimeUtc != expectedWriteTime)
                    {
                        File.Delete(temporaryObjectPath);
                        issues.Add(new ScanIssue(file.FullPath, ScanIssueKind.ChangedDuringRead,
                            "File size or write time changed while it was being copied; it was omitted from this run."));
                        continue;
                    }

                    var objectPath = repository.GetObjectPath(hash);
                    Directory.CreateDirectory(Path.GetDirectoryName(objectPath)!);
                    if (File.Exists(objectPath))
                    {
                        File.Delete(temporaryObjectPath);
                    }
                    else
                    {
                        File.Move(temporaryObjectPath, objectPath);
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
                    }

                    manifestFiles.Add(new ManifestFile
                    {
                        SourceId = source.Id,
                        RelativePath = file.RelativePath,
                        Length = copiedLength,
                        LastWriteTimeUtc = new DateTimeOffset(after.LastWriteTimeUtc, TimeSpan.Zero),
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
                Kind = BackupKind.Full,
                CreatedUtc = DateTimeOffset.UtcNow,
                Verified = true,
                IsComplete = issues.All(issue => issue.Kind == ScanIssueKind.ReparsePointSkipped),
                Sources = sources,
                Files = manifestFiles,
                Issues = issues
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
