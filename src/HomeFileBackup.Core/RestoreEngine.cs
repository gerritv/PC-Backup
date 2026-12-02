using System.Diagnostics;
using System.Security.Cryptography;

namespace HomeFileBackup.Core;

public sealed record RestoreResult(string RunId, string DestinationPath, int FilesRestored, long BytesRestored, TimeSpan Elapsed);

public sealed class RestoreEngine
{
    private const int BufferSize = 1024 * 1024;

    public async Task<RestoreResult> RestoreRunAsync(
        BackupConfiguration configuration,
        string runId,
        string destinationPath,
        Action<BackupProgress>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!BackupConfigurationStore.IsSafeSegment(runId))
        {
            throw new ArgumentException("Run ID is invalid.", nameof(runId));
        }

        var repository = new BackupRepository(configuration);
        var manifest = await repository.ReadManifestAsync(runId, cancellationToken);
        await repository.ValidateChainAsync(manifest, cancellationToken);
        if (!manifest.Verified)
        {
            throw new InvalidDataException("This run has not been verified and cannot be restored.");
        }

        if (manifest.Sources.Any(source => !BackupConfigurationStore.IsSafeSegment(source.SourceId)))
        {
            throw new InvalidDataException("Manifest contains an unsafe source ID.");
        }

        var destination = Path.GetFullPath(destinationPath);
        foreach (var source in configuration.Sources)
        {
            var sourcePath = Path.GetFullPath(source.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var destinationWithSeparator = destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.Equals(destination, source.Path, StringComparison.OrdinalIgnoreCase) ||
                destinationWithSeparator.StartsWith(sourcePath, StringComparison.OrdinalIgnoreCase) ||
                sourcePath.StartsWith(destinationWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Restore destination cannot overlap a configured source root.");
            }
        }
        var fullRepositoryRoot = Path.GetFullPath(repository.RootPath)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (destination.StartsWith(fullRepositoryRoot, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destination, repository.RootPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Restore destination cannot be inside the backup repository.");
        }

        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            throw new IOException("Restore destination must be empty so existing files are not overwritten.");
        }

        Directory.CreateDirectory(destination);
        var sourceIds = manifest.Sources.Select(source => source.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manifest.Files.Any(file => !sourceIds.Contains(file.SourceId) || file.Length < 0))
        {
            throw new InvalidDataException("Manifest contains a file with an invalid source ID or length.");
        }

        var sourceFolders = CreateSourceFolderNames(manifest.Sources);
        var stopwatch = Stopwatch.StartNew();
        var filesRestored = 0;
        long bytesRestored = 0;
        var totalBytes = manifest.Files.Sum(file => file.Length);

        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceRoot = Path.Combine(destination, sourceFolders[file.SourceId]);
            var target = GetContainedPath(sourceRoot, file.RelativePath);
            var objectPath = repository.GetObjectPath(file.Sha256);
            var expectedRelativeObject = Path.GetRelativePath(repository.RootPath, objectPath).Replace('\\', '/');
            if (!string.Equals(expectedRelativeObject, file.ObjectPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Manifest object path does not match the content hash for {file.RelativePath}.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporaryTarget = target + $".{Guid.NewGuid():N}.restore-tmp";
            try
            {
                string actualHash;
                long fileBytes;
                {
                    await using var input = new FileStream(objectPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using var output = new FileStream(temporaryTarget, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[BufferSize];
                    fileBytes = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        hasher.AppendData(buffer, 0, read);
                        fileBytes += read;
                    }

                    await output.FlushAsync(cancellationToken);
                    actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                }

                if (fileBytes != file.Length || !string.Equals(actualHash, file.Sha256, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Restored content failed length or SHA-256 verification: {file.RelativePath}");
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryTarget, target, overwrite: false);
                File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc.UtcDateTime);
                var preservedAttributes = file.Attributes &
                    (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
                if (preservedAttributes != 0)
                {
                    File.SetAttributes(target, preservedAttributes);
                }

                filesRestored++;
                bytesRestored += fileBytes;
                reportProgress?.Invoke(new BackupProgress(BackupProgressPhase.Restoring, target,
                    filesRestored, manifest.Files.Count, bytesRestored, totalBytes, stopwatch.Elapsed));
            }
            finally
            {
                if (File.Exists(temporaryTarget))
                {
                    File.Delete(temporaryTarget);
                }
            }
        }

        stopwatch.Stop();
        return new RestoreResult(runId, destination, filesRestored, bytesRestored, stopwatch.Elapsed);
    }

    private static Dictionary<string, string> CreateSourceFolderNames(IReadOnlyList<ManifestSource> sources)
    {
        var safeNames = sources.ToDictionary(
            source => source.SourceId,
            source => MakeSafeFolderName(source.Name),
            StringComparer.OrdinalIgnoreCase);
        var duplicateNames = safeNames.Values
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var source in sources)
        {
            if (duplicateNames.Contains(safeNames[source.SourceId]))
            {
                safeNames[source.SourceId] = $"{safeNames[source.SourceId]} ({source.SourceId})";
            }
        }

        return safeNames;
    }

    private static string MakeSafeFolderName(string name)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars().ToHashSet();
        var safeName = new string(name.Select(character =>
                invalidCharacters.Contains(character) || char.IsControl(character) ? '_' : character)
            .ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
        {
            return "Source";
        }

        var reservedBaseName = safeName.Split('.')[0];
        if (reservedBaseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            reservedBaseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            reservedBaseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            reservedBaseName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (reservedBaseName.Length == 4 &&
             (reservedBaseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
              reservedBaseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             reservedBaseName[3] is >= '1' and <= '9'))
        {
            safeName = $"_{safeName}";
        }

        return safeName;
    }

    private static string GetContainedPath(string sourceRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("Manifest contains an invalid relative path.");
        }

        var segments = relativePath.Replace('\\', '/').Split('/');
        if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new InvalidDataException("Manifest path contains an unsafe path segment.");
        }

        var root = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Manifest path resolves outside the selected restore root.");
        }

        return fullPath;
    }
}
