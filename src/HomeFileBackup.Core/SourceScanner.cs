using System.Diagnostics;
using System.IO.Enumeration;

namespace HomeFileBackup.Core;

/// <summary>
/// Inventories source trees without following directory reparse points or opening
/// cloud placeholders that Windows marks as needing remote data.
/// </summary>
public sealed class SourceScanner
{
    private const int FileAttributeRecallOnOpen = 0x00040000;
    private const int FileAttributeRecallOnDataAccess = 0x00400000;
    private const int ProgressFileInterval = 1_000;
    private const int ProgressDirectoryInterval = 50;

    public SourceScanResult Scan(
        string root,
        Action<ScanProgress>? reportProgress = null,
        CancellationToken cancellationToken = default,
        IEnumerable<string>? excludePatterns = null,
        bool probeReadAccess = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        var fullRoot = Path.GetFullPath(root);
        var patterns = (excludePatterns ?? []).Select(NormalizePattern)
            .Where(pattern => pattern.Length > 0).ToArray();
        var issues = new List<ScanIssue>();
        var localFiles = new List<ScannedFile>();
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(fullRoot);
        var files = 0;
        var directories = 0;
        var exclusions = 0;
        var stopwatch = Stopwatch.StartNew();

        while (pendingDirectories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            directories++;
            if (directories % ProgressDirectoryInterval == 0)
            {
                reportProgress?.Invoke(new ScanProgress(directory, files, directories, stopwatch.Elapsed));
            }

            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relativePath = NormalizeRelativePath(Path.GetRelativePath(fullRoot, path));
                    if (IsExcluded(relativePath, patterns))
                    {
                        exclusions++;
                        continue;
                    }

                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(path);
                    }
                    catch (Exception exception) when (IsFileSystemException(exception))
                    {
                        issues.Add(new ScanIssue(path, ScanIssueKind.Unreadable, exception.Message));
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            issues.Add(new ScanIssue(path, ScanIssueKind.ReparsePointSkipped,
                                "Directory reparse point was skipped to avoid traversing outside the selected tree or creating loops."));
                        }
                        else
                        {
                            pendingDirectories.Push(path);
                        }

                        continue;
                    }

                    files++;
                    if (files % ProgressFileInterval == 0)
                    {
                        reportProgress?.Invoke(new ScanProgress(path, files, directories, stopwatch.Elapsed));
                    }

                    var rawAttributes = (int)attributes;
                    if ((rawAttributes & FileAttributeRecallOnOpen) != 0)
                    {
                        issues.Add(new ScanIssue(path, ScanIssueKind.OnlineOnlyOrVirtual,
                            "Windows marks this cloud placeholder as having no local file data; it was not opened."));
                        continue;
                    }

                    if ((rawAttributes & FileAttributeRecallOnDataAccess) != 0 ||
                        (attributes & FileAttributes.Offline) != 0)
                    {
                        issues.Add(new ScanIssue(path, ScanIssueKind.NotFullyAvailableLocally,
                            "Windows marks this file as not fully available locally; it was not opened."));
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(path);
                        info.Refresh();
                        var length = info.Length;
                        var lastWriteTimeUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                        if (probeReadAccess)
                        {
                            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.None);
                        }

                        localFiles.Add(new ScannedFile(path, relativePath, length, lastWriteTimeUtc, attributes));
                    }
                    catch (Exception exception) when (IsFileSystemException(exception))
                    {
                        issues.Add(new ScanIssue(path, ScanIssueKind.Unreadable, exception.Message));
                    }
                }
            }
            catch (Exception exception) when (IsFileSystemException(exception))
            {
                issues.Add(new ScanIssue(directory, ScanIssueKind.EnumerationError, exception.Message));
            }
        }

        stopwatch.Stop();
        return new SourceScanResult(fullRoot, files, directories, exclusions, stopwatch.Elapsed, localFiles, issues);
    }

    private static string NormalizePattern(string pattern) => pattern.Trim().Replace('\\', '/').Trim('/');
    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    private static bool IsExcluded(string relativePath, IReadOnlyList<string> patterns)
    {
        var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
        foreach (var pattern in patterns)
        {
            if (!pattern.Contains('/'))
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true))
                {
                    return true;
                }

                continue;
            }

            if (FileSystemName.MatchesSimpleExpression(pattern, relativePath, ignoreCase: true))
            {
                return true;
            }

            if (!pattern.Contains('*') && !pattern.Contains('?') &&
                relativePath.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFileSystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
