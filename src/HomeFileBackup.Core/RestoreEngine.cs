using System.Diagnostics;
using System.Security.Cryptography;

namespace HomeFileBackup.Core;

public sealed record RestoreResult(string RunId, string DestinationPath, int FilesRestored, long BytesRestored, TimeSpan Elapsed);
public sealed record RestoreSelection(string SourceId, string RelativePath, bool IsDirectory);

public sealed class RestoreEngine
{
    private const int BufferSize = 1024 * 1024;

    public async Task<RestoreResult> RestoreRunAsync(
        BackupConfiguration configuration,
        string runId,
        string destinationPath,
        Action<BackupProgress>? reportProgress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<RestoreSelection>? selection = null,
        bool overwriteExisting = false)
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
        var destinationWithSeparator = destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var source in configuration.Sources)
        {
            var sourcePath = Path.GetFullPath(source.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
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
            fullRepositoryRoot.StartsWith(destinationWithSeparator, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destination, repository.RootPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Restore destination cannot be inside the backup repository.");
        }

        if (File.Exists(destination))
            throw new IOException("Restore destination is a file; choose a folder.");

        var sourceIds = manifest.Sources.Select(source => source.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manifest.Files.Any(file => !sourceIds.Contains(file.SourceId) || file.Length < 0))
        {
            throw new InvalidDataException("Manifest contains a file with an invalid source ID or length.");
        }

        var sourceFolders = CreateSourceFolderNames(manifest.Sources);
        if (selection is not null && selection.Any(item => !sourceIds.Contains(item.SourceId)))
            throw new InvalidDataException("Restore selection references an unknown source ID.");

        var selectedFiles = SelectFiles(manifest.Files, selection);
        if (selectedFiles.Count == 0)
            throw new InvalidOperationException("The selected restore scope contains no files.");

        var targets = new List<(ManifestFile File, string Target, string ObjectPath)>(selectedFiles.Count);
        var distinctTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in selectedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceRoot = Path.Combine(destination, sourceFolders[file.SourceId]);
            var target = GetContainedPath(sourceRoot, file.RelativePath);
            if (!distinctTargets.Add(target))
                throw new InvalidDataException($"Manifest contains duplicate destination paths: {target}");

            var objectPath = repository.GetObjectPath(file.Sha256);
            var expectedRelativeObject = Path.GetRelativePath(repository.RootPath, objectPath).Replace('\\', '/');
            if (!string.Equals(expectedRelativeObject, file.ObjectPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Manifest object path does not match the content hash for {file.RelativePath}.");

            if (Directory.Exists(target))
                throw new IOException($"A folder already exists where a restored file should go: {target}");
            if (!overwriteExisting && File.Exists(target))
                throw new IOException($"Restore would overwrite an existing file. Enable overwrite or choose another destination: {target}");

            var ancestor = Path.GetDirectoryName(target);
            while (!string.IsNullOrEmpty(ancestor) &&
                   ancestor.StartsWith(destinationWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(ancestor))
                    throw new IOException($"A file blocks the restore path: {ancestor}");
                ancestor = Path.GetDirectoryName(ancestor);
            }

            targets.Add((file, target, objectPath));
        }

        var stopwatch = Stopwatch.StartNew();
        var filesRestored = 0;
        long bytesRestored = 0;
        var totalBytes = selectedFiles.Sum(file => file.Length);

        foreach (var (file, target, objectPath) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                File.Move(temporaryTarget, target, overwrite: overwriteExisting);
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
                    filesRestored, selectedFiles.Count, bytesRestored, totalBytes, stopwatch.Elapsed));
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

    private static List<ManifestFile> SelectFiles(
        IReadOnlyList<ManifestFile> files,
        IReadOnlyCollection<RestoreSelection>? selection)
    {
        if (selection is null)
            return files.ToList();
        if (selection.Count == 0)
            return [];

        var selectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedDirectories = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selection)
        {
            if (!BackupConfigurationStore.IsSafeSegment(item.SourceId))
                throw new InvalidDataException("Restore selection contains an invalid source ID.");

            var path = item.RelativePath.Replace('\\', '/').TrimEnd('/');
            if (path.Length > 0)
                _ = GetContainedPath(Path.GetTempPath(), path);
            if (!item.IsDirectory)
            {
                selectedFiles.Add($"{item.SourceId}\0{path}");
                continue;
            }

            if (!selectedDirectories.TryGetValue(item.SourceId, out var directories))
                selectedDirectories[item.SourceId] = directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            directories.Add(path);
        }

        return files.Where(file =>
        {
            var key = $"{file.SourceId}\0{file.RelativePath.Replace('\\', '/')}";
            if (selectedFiles.Contains(key))
                return true;
            if (!selectedDirectories.TryGetValue(file.SourceId, out var directories))
                return false;

            var relative = file.RelativePath.Replace('\\', '/');
            if (directories.Contains(""))
                return true;
            var separator = relative.IndexOf('/');
            while (separator >= 0)
            {
                if (directories.Contains(relative[..separator]))
                    return true;
                separator = relative.IndexOf('/', separator + 1);
            }
            return false;
        }).ToList();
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
