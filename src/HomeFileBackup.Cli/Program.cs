using System.Text.Json;
using System.Text.Json.Serialization;
using HomeFileBackup.Core;

if (args.Length >= 2 && Is(args[0], "config") && Is(args[1], "init"))
{
    if (args.Length < 5)
    {
        Console.Error.WriteLine("Usage: HomeFileBackup.Cli config init <config-file> <repository-path> <source-folder> [source-folder ...]");
        return 1;
    }

    var configPath = Path.GetFullPath(args[2]);
    if (File.Exists(configPath))
    {
        Console.Error.WriteLine($"Configuration already exists: {configPath}");
        return 1;
    }

    var configuration = new BackupConfiguration
    {
        MachineId = Environment.MachineName,
        RepositoryPath = Path.GetFullPath(args[3]),
        Sources = args.Skip(4)
            .Select((source, index) =>
            {
                var fullPath = Path.GetFullPath(source);
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
                return new SourceDefinition
                {
                    Id = $"source-{index + 1}",
                    Name = string.IsNullOrWhiteSpace(name) ? $"Source {index + 1}" : name,
                    Path = fullPath
                };
            })
            .ToList()
    };

    try
    {
        await BackupConfigurationStore.SaveAsync(configuration, configPath);
        Console.WriteLine($"Created configuration: {configPath}");
        Console.WriteLine($"Machine: {configuration.MachineId}");
        Console.WriteLine($"Repository: {configuration.RepositoryPath}");
        Console.WriteLine($"Source roots: {configuration.Sources.Count}");
        return 0;
    }
    catch (Exception exception) when (IsExpectedIo(exception))
    {
        Console.Error.WriteLine($"Could not create configuration: {exception.Message}");
        return 1;
    }
}

var command = args.FirstOrDefault();
if (command is null)
{
    PrintUsage();
    return 0;
}

if (!Is(command, "scan") && !Is(command, "scan-config") && !Is(command, "backup") &&
    !Is(command, "list") && !Is(command, "restore") && !Is(command, "verify") && !Is(command, "recover"))
{
    PrintUsage();
    return 0;
}

if (Is(command, "scan-config") && args.Length != 2 ||
    Is(command, "backup") && (args.Length < 2 || args.Length > 3) ||
    Is(command, "list") && args.Length != 2 ||
    Is(command, "restore") && args.Length != 4 ||
    (Is(command, "verify") || Is(command, "recover")) && args.Length != 2)
{
    PrintUsage();
    return 1;
}

var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    if (Is(command, "scan"))
    {
        return await RunDirectScanAsync(args.Skip(1).ToArray(), cancellation.Token);
    }

    var configuration = await BackupConfigurationStore.LoadAsync(args[1], cancellation.Token);
    var repository = new BackupRepository(configuration);

    if (Is(command, "scan-config"))
    {
        return await RunConfiguredScanAsync(configuration, cancellation.Token);
    }

    if (Is(command, "list"))
    {
        var runs = await repository.ListRunsAsync(cancellation.Token);
        if (runs.Count == 0)
        {
            Console.WriteLine("No completed backup runs found.");
            return 0;
        }

        Console.WriteLine("Run ID                                 Created (UTC)          Type          Status       Files");
        foreach (var run in runs)
        {
            Console.WriteLine($"{run.RunId,-38} {run.CreatedUtc:yyyy-MM-dd HH:mm:ss}  {run.Kind,-12} {(run.IsComplete ? "Complete" : "Incomplete"),-12} {run.Files.Count,8:N0}");
        }

        return 0;
    }

    if (Is(command, "verify"))
    {
        var diagnostics = new RepositoryDiagnostics();
        var report = await diagnostics.VerifyAsync(repository, cancellation.Token);
        Console.WriteLine($"Run directories: {report.RunDirectories:N0}");
        Console.WriteLine($"Manifests read:  {report.ManifestsRead:N0}");
        Console.WriteLine($"File entries:    {report.FilesChecked:N0}");
        Console.WriteLine($"Objects checked: {report.ObjectsChecked:N0}");
        Console.WriteLine($"Bytes checked:   {report.ObjectBytesChecked:N0}");
        PrintRepositoryIssues(report.Issues);
        Console.WriteLine(report.IsHealthy ? "Repository verification passed." : "Repository verification found problems.");
        return report.IsHealthy ? 0 : 2;
    }

    if (Is(command, "recover"))
    {
        var diagnostics = new RepositoryDiagnostics();
        var report = await diagnostics.InspectRecoveryAsync(repository, cancellation.Token);
        var eventLog = new BackupEventLog();
        try
        {
            var newlyLogged = await eventLog.RecordInterruptedRunsAsync(configuration, report.StagingRuns, cancellation.Token);
            if (newlyLogged > 0)
                Console.WriteLine($"Logged {newlyLogged:N0} interrupted backup event(s) to {eventLog.LogPath}");
        }
        catch (Exception exception) when (IsExpectedIo(exception))
        {
            Console.Error.WriteLine($"Could not write the backup event log: {exception.Message}");
        }
        Console.WriteLine($"Completed run directories:       {report.CompletedRunsFound:N0}");
        Console.WriteLine($"Interrupted staging directories: {report.StagingRuns.Count:N0}");
        foreach (var run in report.StagingRuns)
        {
            Console.WriteLine($"  {run.RunId}: {run.Files:N0} files / {run.Bytes:N0} bytes, last changed {run.LastModifiedUtc:yyyy-MM-dd HH:mm:ss} UTC, manifest {(run.HasManifest ? "present" : "absent")}");
        }
        Console.WriteLine($"Unreferenced object candidates:  {report.UnreferencedObjectCandidates:N0} ({report.UnreferencedObjectBytes:N0} bytes)");
        PrintRepositoryIssues(report.Warnings);
        Console.WriteLine("Inspection only: no backup objects or manifests were deleted or changed.");
        Console.WriteLine("To retry an interrupted backup, run the desired backup command again. Staged runs are not resumed automatically.");
        return report.Warnings.Count == 0 && report.StagingRuns.Count == 0 && report.UnreferencedObjectCandidates == 0 ? 0 : 2;
    }

    if (Is(command, "backup"))
    {
        var kind = args.Length == 3 && Enum.TryParse<BackupKind>(args[2], true, out var parsedKind)
            ? parsedKind
            : args.Length == 2 ? BackupKind.Full : (BackupKind?)null;
        if (kind is null)
        {
            Console.Error.WriteLine("Backup type must be Full, Differential, or Incremental.");
            return 1;
        }
        var engine = new FullBackupEngine();
        var eventLog = new BackupEventLog();
        string? runId = null;
        BackupManifest manifest;
        try
        {
            manifest = await engine.CreateAsync(configuration, kind.Value, PrintProgress, cancellation.Token,
                createdRunId => runId = createdRunId);
        }
        catch (OperationCanceledException)
        {
            await TryLogBackupEventAsync(eventLog, runId, "Cancelled", kind.Value, repository.RootPath,
                "Backup was cancelled before publication.");
            throw;
        }
        catch (Exception exception)
        {
            await TryLogBackupEventAsync(eventLog, runId, "Failed", kind.Value, repository.RootPath,
                exception.Message);
            throw;
        }
        Console.WriteLine();
        Console.WriteLine($"Run: {manifest.RunId}");
        Console.WriteLine($"Files stored: {manifest.Files.Count:N0}");
        Console.WriteLine($"Verified: {manifest.Verified}");
        Console.WriteLine($"Complete: {manifest.IsComplete}");
        Console.WriteLine($"Repository: {repository.RootPath}");
        PrintRunIssues(manifest.Issues);
        if (!manifest.IsComplete)
        {
            await TryLogBackupEventAsync(eventLog, manifest.RunId, "Failed", kind.Value, repository.RootPath,
                $"Run was published with {manifest.Issues.Count:N0} source issue(s) and is incomplete.");
        }
        return manifest.IsComplete ? 0 : 2;
    }

    if (Is(command, "restore"))
    {
        var restoreEngine = new RestoreEngine();
        var selectedRun = await repository.ReadManifestAsync(args[2], cancellation.Token);
        if (!selectedRun.IsComplete)
        {
            Console.WriteLine("Warning: this run is incomplete; some files were skipped during backup.");
        }

        var result = await restoreEngine.RestoreRunAsync(configuration, args[2], args[3], PrintProgress,
            cancellation.Token);
        Console.WriteLine();
        Console.WriteLine($"Restored files: {result.FilesRestored:N0}");
        Console.WriteLine($"Bytes restored: {result.BytesRestored:N0}");
        Console.WriteLine($"Elapsed: {FormatElapsed(result.Elapsed)}");
        Console.WriteLine($"Destination: {result.DestinationPath}");
        return 0;
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine();
    Console.WriteLine("Operation cancelled. Completed backup runs and existing restore files were left intact.");
    return 130;
}
catch (Exception exception) when (IsExpectedIo(exception) || exception is InvalidDataException or InvalidOperationException or JsonException)
{
    Console.Error.WriteLine($"Operation failed: {exception.Message}");
    return 1;
}

return 1;

static bool Is(string? value, string expected) =>
    string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

static bool IsExpectedIo(Exception exception) =>
    exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

static async Task TryLogBackupEventAsync(
    BackupEventLog eventLog,
    string? runId,
    string status,
    BackupKind kind,
    string repositoryPath,
    string details)
{
    try
    {
        await eventLog.AppendAsync(runId ?? $"unknown-{Guid.NewGuid():N}", status, kind.ToString(), repositoryPath, details);
        Console.Error.WriteLine($"Logged {status.ToLowerInvariant()} backup event to {eventLog.LogPath}");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
    {
        Console.Error.WriteLine($"Could not write the backup event log: {exception.Message}");
    }
}

static string FormatElapsed(TimeSpan elapsed) =>
    $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

static void PrintUsage()
{
    Console.WriteLine("HomeFileBackup — file backup prototype");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  HomeFileBackup.Cli config init <config-file> <repository-path> <source-folder> [source-folder ...]");
    Console.WriteLine("  HomeFileBackup.Cli scan <folder> [folder ...] [--exclude <pattern> ...]");
    Console.WriteLine("  HomeFileBackup.Cli scan-config <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli backup <config-file> [Full|Differential|Incremental]");
    Console.WriteLine("  HomeFileBackup.Cli list <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli restore <config-file> <run-id> <empty-destination>");
    Console.WriteLine("  HomeFileBackup.Cli verify <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli recover <config-file>");
}

static void PrintRepositoryIssues(IReadOnlyList<RepositoryDiagnosticIssue> issues)
{
    if (issues.Count == 0)
        return;

    Console.WriteLine($"Issues: {issues.Count:N0} (showing up to 20)");
    foreach (var issue in issues.Take(20))
        Console.WriteLine($"  [{issue.Code}] {issue.Location}: {issue.Message}");
    if (issues.Count > 20)
        Console.WriteLine($"  ... and {issues.Count - 20:N0} more");
}

static void PrintProgress(BackupProgress progress)
{
    var phase = progress.Phase.ToString();
    var fileProgress = progress.TotalFiles == 0
        ? $"{progress.FilesProcessed:N0} files"
        : $"{progress.FilesProcessed:N0}/{progress.TotalFiles:N0} files";
    var byteProgress = progress.TotalBytes == 0
        ? string.Empty
        : $", {progress.BytesProcessed / (1024d * 1024d):N1}/{progress.TotalBytes / (1024d * 1024d):N1} MiB";
    Console.Write($"\r{phase,-10} {FormatElapsed(progress.Elapsed)}  {fileProgress}{byteProgress}  {Path.GetFileName(progress.CurrentPath)}   ");
}

static async Task<int> RunConfiguredScanAsync(BackupConfiguration configuration, CancellationToken cancellationToken)
{
    var targets = configuration.Sources.Select(source => (source.Path, (IReadOnlyList<string>)source.ExcludePatterns));
    return await RunScansAsync(targets, cancellationToken);
}

static async Task<int> RunDirectScanAsync(string[] arguments, CancellationToken cancellationToken)
{
    var roots = new List<string>();
    var exclusions = new List<string>();
    for (var index = 0; index < arguments.Length; index++)
    {
        if (Is(arguments[index], "--exclude"))
        {
            if (++index >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index]))
            {
                Console.Error.WriteLine("--exclude requires a pattern.");
                return 1;
            }

            exclusions.Add(arguments[index]);
        }
        else
        {
            roots.Add(arguments[index]);
        }
    }

    if (roots.Count == 0)
    {
        Console.Error.WriteLine("Provide at least one folder to scan.");
        return 1;
    }

    return await RunScansAsync(roots.Select(root => (root, (IReadOnlyList<string>)exclusions)), cancellationToken);
}

static async Task<int> RunScansAsync(
    IEnumerable<(string Root, IReadOnlyList<string> Exclusions)> targets,
    CancellationToken cancellationToken)
{
    var exitCode = 0;
    var scanner = new SourceScanner();
    foreach (var (root, exclusions) in targets)
    {
        Console.WriteLine($"Scanning: {root}");
        var result = scanner.Scan(root, progress => PrintProgress(new BackupProgress(
            BackupProgressPhase.Scanning, progress.CurrentPath, progress.FilesInspected, 0,
            0, 0, progress.Elapsed)), cancellationToken, exclusions);
        Console.WriteLine();
        PrintScanSummary(result);

        if (result.Issues.Count > 0)
        {
            exitCode = 2;
            await SaveIssueReportAsync(result);
        }
    }

    return exitCode;
}

static void PrintScanSummary(SourceScanResult result)
{
    Console.WriteLine("Scan summary");
    Console.WriteLine($"  Elapsed:                   {FormatElapsed(result.Elapsed)}");
    Console.WriteLine($"  Directories visited:      {result.DirectoriesVisited:N0}");
    Console.WriteLine($"  Files inspected:          {result.FilesInspected:N0}");
    Console.WriteLine($"  Exclusion matches:        {result.ExclusionMatches:N0}");
    Console.WriteLine($"  OneDrive online-only:     {result.OnlineOnlyCount:N0}");
    Console.WriteLine($"  Not fully local:          {result.UnavailableCount:N0}");
    Console.WriteLine($"  Unreadable:               {result.UnreadableCount:N0}");
    Console.WriteLine($"  Reparse directories skip: {result.Issues.Count(issue => issue.Kind == ScanIssueKind.ReparsePointSkipped):N0}");
    Console.WriteLine($"  Enumeration errors:       {result.Issues.Count(issue => issue.Kind == ScanIssueKind.EnumerationError):N0}");

    if (result.Issues.Count == 0)
    {
        return;
    }

    Console.WriteLine("Issue examples (first 3 per category; full list is in the JSON report):");
    foreach (var group in result.Issues.GroupBy(issue => issue.Kind).OrderBy(group => group.Key))
    {
        foreach (var issue in group.Take(3))
        {
            Console.WriteLine($"  [{issue.Kind}] {Path.GetRelativePath(result.Root, issue.Path)}");
        }

        if (group.Count() > 3)
        {
            Console.WriteLine($"  ... and {group.Count() - 3:N0} more {group.Key} entries");
        }
    }
}

static void PrintRunIssues(IReadOnlyList<ScanIssue> issues)
{
    if (issues.Count == 0)
    {
        return;
    }

    Console.WriteLine($"Warnings/issues: {issues.Count:N0}");
    foreach (var issue in issues.GroupBy(issue => issue.Kind).SelectMany(group => group.Take(3)))
    {
        Console.WriteLine($"  [{issue.Kind}] {issue.Path}: {issue.Message}");
    }
}

static async Task SaveIssueReportAsync(SourceScanResult result)
{
    try
    {
        var reportDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HomeFileBackup", "Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory,
            $"scan-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(result, options));
        Console.WriteLine($"Full issue list: {reportPath}");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Could not save detailed issue report: {exception.Message}");
    }
}
