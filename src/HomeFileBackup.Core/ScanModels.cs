namespace HomeFileBackup.Core;

public sealed record ScanProgress(
    string CurrentPath,
    int FilesInspected,
    int DirectoriesVisited,
    TimeSpan Elapsed);

public enum ScanIssueKind
{
    OnlineOnlyOrVirtual,
    NotFullyAvailableLocally,
    Unreadable,
    ChangedDuringRead,
    ReparsePointSkipped,
    EnumerationError
}

public sealed record ScanIssue(string Path, ScanIssueKind Kind, string Message);

public sealed record ScannedFile(
    string FullPath,
    string RelativePath,
    long Length,
    DateTimeOffset LastWriteTimeUtc,
    FileAttributes Attributes);

public sealed record SourceScanResult(
    string Root,
    int FilesInspected,
    int DirectoriesVisited,
    int ExclusionMatches,
    TimeSpan Elapsed,
    IReadOnlyList<ScannedFile> LocalFiles,
    IReadOnlyList<ScanIssue> Issues)
{
    public int OnlineOnlyCount => Issues.Count(issue => issue.Kind == ScanIssueKind.OnlineOnlyOrVirtual);
    public int UnavailableCount => Issues.Count(issue => issue.Kind == ScanIssueKind.NotFullyAvailableLocally);
    public int UnreadableCount => Issues.Count(issue => issue.Kind == ScanIssueKind.Unreadable);
}
