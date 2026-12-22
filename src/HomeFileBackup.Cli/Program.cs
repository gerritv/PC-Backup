using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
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

if (Is(command, "scheduled-run"))
    ScheduledConsole.Hide();

if (!Is(command, "scan") && !Is(command, "scan-config") && !Is(command, "backup") &&
    !Is(command, "list") && !Is(command, "restore") && !Is(command, "verify") && !Is(command, "recover") &&
    !Is(command, "retention-preview") && !Is(command, "retention-apply") && !Is(command, "schedule-preview") &&
    !Is(command, "scheduled-run") && !Is(command, "schedule-install") && !Is(command, "schedule-remove"))
{
    PrintUsage();
    return 0;
}

if (Is(command, "scan-config") && args.Length != 2 ||
    Is(command, "backup") && (args.Length < 2 || args.Length > 3) ||
    Is(command, "list") && args.Length != 2 ||
    Is(command, "restore") && args.Length != 4 ||
    (Is(command, "verify") || Is(command, "recover") || Is(command, "retention-preview") || Is(command, "retention-apply") ||
        Is(command, "schedule-preview") || Is(command, "scheduled-run") || Is(command, "schedule-remove")) && args.Length != 2 ||
    Is(command, "schedule-install") && (args.Length < 2 || args.Length > 3))
{
    PrintUsage();
    return 1;
}

var cancellation = new CancellationTokenSource();
BackupConfiguration? activeConfiguration = null;
var isScheduledInvocation = Is(command, "scheduled-run");
BackupKind? scheduledEmailKind = null;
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
    activeConfiguration = configuration;
    var repository = new BackupRepository(configuration);
    BackupKind? scheduledKind = null;

    if (Is(command, "schedule-preview") || Is(command, "scheduled-run"))
    {
        if (!Directory.Exists(repository.RootPath))
        {
            var message = $"Schedule cannot be calculated because the repository is unavailable: {repository.RootPath}";
            Console.Error.WriteLine(message);
            if (isScheduledInvocation)
                throw new IOException(message);
            return 2;
        }

        var runs = await repository.ListRunsAsync(cancellation.Token);
        var decision = BackupSchedulePlanner.ChooseNext(runs, DateTimeOffset.Now);
        Console.WriteLine($"Schedule decision: {decision.Kind?.ToString() ?? "No backup"}");
        Console.WriteLine(decision.Reason);
        scheduledKind = decision.Kind;
        scheduledEmailKind = scheduledKind;
        if (Is(command, "schedule-preview") || scheduledKind is null)
            return 0;
    }

    if (Is(command, "schedule-install"))
    {
        var dailyTime = args.Length == 3 ? args[2] : "02:00";
        if (!TimeOnly.TryParseExact(dailyTime, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
        {
            Console.Error.WriteLine("Schedule time must use 24-hour HH:mm format, such as 02:00 or 21:30.");
            return 1;
        }
        return await InstallScheduleAsync(configuration, args[1], dailyTime, cancellation.Token);
    }

    if (Is(command, "schedule-remove"))
        return await RemoveScheduleAsync(configuration, cancellation.Token);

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

        var runsById = runs.ToDictionary(run => run.RunId, StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs)
        {
            Console.WriteLine($"Run: {run.RunId}");
            Console.WriteLine($"  Created (UTC): {run.CreatedUtc:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine($"  Type/status:   {run.Kind} / {(run.IsComplete ? "Complete" : "Incomplete")}");
            Console.WriteLine($"  Verified:      {run.Verified}");
            Console.WriteLine($"  Files stored:  {run.Files.Count:N0}");
            Console.WriteLine($"  I/O:           {FormatIoStatistics(run.IoStatistics)}");
            if (run.ParentRunId is not null && runsById.TryGetValue(run.ParentRunId, out var parent))
            {
                PrintManifestChanges(run, parent, "  ");
            }
            else if (run.Kind == BackupKind.Full)
            {
                Console.WriteLine("  Parent:        None (Full restore point)");
            }
            else
            {
                Console.WriteLine($"  Parent:        {run.ParentRunId ?? "Missing"} (not found in repository)");
            }

            if (run.Issues.Count > 0)
                Console.WriteLine($"  Source issues: {run.Issues.Count:N0}");
            Console.WriteLine();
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

    if (Is(command, "retention-preview"))
    {
        var diagnostics = new RepositoryDiagnostics();
        var preview = await diagnostics.PreviewRetentionAsync(repository, configuration.KeepFullSets, cancellation.Token);
        Console.WriteLine($"Retention preview for {repository.RootPath}");
        Console.WriteLine($"Policy: keep the {preview.KeepFullSets} newest verified, complete Full set(s), with all dependent runs.");
        if (preview.AvailableBytes is long availableBytes)
            Console.WriteLine($"Available repository space: {FormatBytes(availableBytes)}");
        else
            Console.WriteLine($"Available repository space: unavailable ({preview.AvailableSpaceError})");

        if (preview.Sets.Count == 0)
        {
            Console.WriteLine("No verified, complete Full sets were found; no runs are retention candidates.");
        }
        else
        {
            foreach (var set in preview.Sets)
            {
                var disposition = set.WouldRetain ? "KEEP" : "CANDIDATE";
                Console.WriteLine($"{disposition}: {set.FullRunId} ({set.CreatedUtc:yyyy-MM-dd HH:mm:ss} UTC), " +
                    $"{set.RunCount:N0} run(s), {FormatBytes(set.LogicalFileBytes)} logical file data");
            }
        }

        if (preview.ProtectedRuns.Count > 0)
        {
            Console.WriteLine($"Protected runs not assigned to a verified Full set: {preview.ProtectedRuns.Count:N0}");
            foreach (var run in preview.ProtectedRuns)
                Console.WriteLine($"  {run.RunId} ({run.Kind}, {run.CreatedUtc:yyyy-MM-dd HH:mm:ss} UTC)");
        }
        Console.WriteLine("Logical file data can count shared content more than once and is not an estimate of reclaimable disk space.");
        Console.WriteLine("Preview only: no runs or objects were changed or deleted.");
        return 0;
    }

    if (Is(command, "retention-apply"))
    {
        var diagnostics = new RepositoryDiagnostics();
        var preview = await diagnostics.PreviewRetentionAsync(repository, configuration.KeepFullSets, cancellation.Token);
        var candidates = preview.Sets.Where(set => !set.WouldRetain).ToArray();
        if (candidates.Length == 0) { Console.WriteLine("Retention found no old Full sets to delete."); return 0; }
        Console.WriteLine($"Retention will delete {candidates.Length} old Full set(s) and their dependent runs using the configured keep count ({configuration.KeepFullSets}).");
        foreach (var set in candidates) Console.WriteLine($"  {set.FullRunId} ({set.RunCount:N0} run(s))");
        Console.Write("Type DELETE to continue: ");
        if (!string.Equals(Console.ReadLine(), "DELETE", StringComparison.Ordinal)) { Console.WriteLine("Cancelled."); return 1; }
        var result = await diagnostics.ApplyRetentionAsync(repository, configuration.KeepFullSets, cancellation.Token);
        Console.WriteLine($"Deleted {result.DeletedRuns:N0} run(s), removed {result.DeletedObjects:N0} unreferenced object(s), reclaimed {FormatBytes(result.ReclaimedBytes)}.");
        return 0;
    }

    if (Is(command, "backup") || Is(command, "scheduled-run"))
    {
        var kind = Is(command, "scheduled-run")
            ? scheduledKind
            : args.Length == 3 && Enum.TryParse<BackupKind>(args[2], true, out var parsedKind)
                ? parsedKind
                : args.Length == 2 ? BackupKind.Full : (BackupKind?)null;
        if (kind is null)
        {
            Console.Error.WriteLine("Backup type must be Full, Differential, or Incremental.");
            return 1;
        }
        if (isScheduledInvocation)
            scheduledEmailKind = kind;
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
        Console.WriteLine($"I/O: {FormatIoStatistics(manifest.IoStatistics)}");
        if (manifest.Verified && manifest.IsComplete)
        {
            try
            {
                var pruned = await new RepositoryDiagnostics().ApplyRetentionAsync(repository, configuration.KeepFullSets, cancellation.Token);
                if (pruned.DeletedRuns > 0)
                    Console.WriteLine($"Retention: deleted {pruned.DeletedRuns:N0} old run(s), removed {pruned.DeletedObjects:N0} objects, reclaimed {FormatBytes(pruned.ReclaimedBytes)}.");
            }
            catch (Exception exception) when (IsExpectedIo(exception) || exception is InvalidOperationException or InvalidDataException)
            {
                Console.Error.WriteLine($"Retention cleanup could not complete; backup remains successful: {exception.Message}");
            }
        }
        if (manifest.ParentRunId is not null)
        {
            try
            {
                var parentManifest = await repository.ReadManifestAsync(manifest.ParentRunId, cancellation.Token);
                PrintManifestChanges(manifest, parentManifest);
            }
            catch (Exception exception) when (IsExpectedIo(exception) || exception is InvalidDataException or InvalidOperationException)
            {
                Console.WriteLine($"Manifest changes since parent: unavailable ({exception.Message})");
            }
        }
        Console.WriteLine($"Verified: {manifest.Verified}");
        Console.WriteLine($"Complete: {manifest.IsComplete}");
        Console.WriteLine($"Repository: {repository.RootPath}");
        PrintRunIssues(manifest.Issues);
        if (!manifest.IsComplete || !manifest.Verified)
        {
            await TryLogBackupEventAsync(eventLog, manifest.RunId, "Failed", kind.Value, repository.RootPath,
                $"Run was published with verified={manifest.Verified}, complete={manifest.IsComplete}, and {manifest.Issues.Count:N0} source issue(s).");
            if (isScheduledInvocation)
                await TrySendScheduledEmailAsync(configuration, "Failed", kind.Value.ToString(), manifest.RunId,
                    $"The run was verified={manifest.Verified}, complete={manifest.IsComplete}, with {manifest.Files.Count:N0} files and {manifest.Issues.Count:N0} source issue(s).\n{FormatIoStatistics(manifest.IoStatistics)}\n\n" +
                    string.Join(Environment.NewLine, manifest.Issues.Take(30).Select(issue => $"{issue.Path}: {issue.Message}")));
        }
        else if (isScheduledInvocation)
        {
            await TrySendScheduledEmailAsync(configuration, "Success", kind.Value.ToString(), manifest.RunId,
                $"Result: {(manifest.Verified ? "Verified" : "Not verified")} / Complete\nFiles: {manifest.Files.Count:N0}\nSource issues: {manifest.Issues.Count:N0}\n{FormatIoStatistics(manifest.IoStatistics)}\nStarted: {(manifest.StartedUtc ?? manifest.CreatedUtc).ToLocalTime():g}\nFinished: {manifest.CreatedUtc.ToLocalTime():g}");
        }
        return manifest.IsComplete && manifest.Verified ? 0 : 2;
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
    if (isScheduledInvocation && activeConfiguration is not null)
        await TrySendScheduledEmailAsync(activeConfiguration, "Failed", scheduledEmailKind?.ToString() ?? "Unknown",
            "unknown", "Scheduled backup was cancelled before completion.");
    Console.WriteLine();
    Console.WriteLine("Operation cancelled. Completed backup runs and existing restore files were left intact.");
    return 130;
}
catch (Exception exception) when (IsExpectedIo(exception) || exception is InvalidDataException or InvalidOperationException or JsonException)
{
    Console.Error.WriteLine($"Operation failed: {exception.Message}");
    if (isScheduledInvocation && activeConfiguration is not null)
        await TrySendScheduledEmailAsync(activeConfiguration, "Failed", scheduledEmailKind?.ToString() ?? "Unknown",
            "unknown", exception.Message);
    return 1;
}
catch (Exception exception) when (isScheduledInvocation && activeConfiguration is not null)
{
    Console.Error.WriteLine($"Scheduled backup failed: {exception.Message}");
    await TrySendScheduledEmailAsync(activeConfiguration, "Failed", scheduledEmailKind?.ToString() ?? "Unknown",
        "unknown", exception.Message);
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

static async Task TrySendScheduledEmailAsync(
    BackupConfiguration configuration,
    string status,
    string backupType,
    string runId,
    string details)
{
    try
    {
        await new BackupEmailNotifier().SendRunResultAsync(configuration, status, backupType, runId, details);
        if (configuration.EmailNotification is { Enabled: true })
        {
            Console.Error.WriteLine($"Sent scheduled backup {status.ToLowerInvariant()} email.");
            await TryLogScheduledEmailAsync(configuration, "OutlookAccepted", status, backupType, runId,
                "Outlook accepted the Send call without reporting an error.");
        }
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Could not send scheduled backup email: {exception.Message}");
        await TryLogScheduledEmailAsync(configuration, "Failed", status, backupType, runId, exception.ToString());
    }
}

static async Task TryLogScheduledEmailAsync(
    BackupConfiguration configuration,
    string result,
    string backupStatus,
    string backupType,
    string runId,
    string details)
{
    try
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HomeFileBackup", "Logs");
        Directory.CreateDirectory(logDirectory);
        var record = new
        {
            OccurredUtc = DateTimeOffset.UtcNow,
            Result = result,
            BackupStatus = backupStatus,
            BackupType = backupType,
            RunId = runId,
            MachineId = configuration.MachineId,
            Details = details
        };
        var line = JsonSerializer.Serialize(record) + Environment.NewLine;
        await File.AppendAllTextAsync(Path.Combine(logDirectory, "scheduled-email-events.jsonl"), line);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
    {
        Console.Error.WriteLine($"Could not write the scheduled email event log: {exception.Message}");
    }
}

static async Task<int> InstallScheduleAsync(
    BackupConfiguration configuration,
    string configurationPath,
    string dailyTime,
    CancellationToken cancellationToken)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Windows Task Scheduler is available only on Windows.");
        return 1;
    }

    var processPath = Environment.ProcessPath;
    var assemblyPath = Assembly.GetEntryAssembly()?.Location;
    if (string.IsNullOrWhiteSpace(processPath))
    {
        Console.Error.WriteLine("Could not determine the running CLI path needed to create a scheduled task.");
        return 1;
    }

    var launchedByDotnet = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
    if (launchedByDotnet && string.IsNullOrWhiteSpace(assemblyPath))
    {
        Console.Error.WriteLine("Could not determine the CLI assembly path needed to create a scheduled task.");
        return 1;
    }

    var scheduledArguments = new List<string>();
    if (launchedByDotnet)
        scheduledArguments.Add(assemblyPath!);
    scheduledArguments.Add("scheduled-run");
    scheduledArguments.Add(Path.GetFullPath(configurationPath));

    // Run the CLI directly. Scheduled-run hides its own console window and
    // Task Scheduler waits for the CLI's actual exit code.
    var action = string.Join(" ", new[] { processPath }.Concat(scheduledArguments).Select(QuoteCommandArgument));

    var taskPrefix = $"HomeFileBackup-{configuration.MachineId}";
    var dailyArguments = new List<string> { "/Create", "/SC", "DAILY", "/ST", dailyTime, "/TN", $"{taskPrefix}-Daily", "/TR", action, "/F", "/IT" };
    var logonArguments = new List<string> { "/Create", "/SC", "ONLOGON", "/TN", $"{taskPrefix}-OnLogon", "/TR", action, "/F", "/IT" };
    if (configuration.UseVssSnapshots)
    {
        dailyArguments.AddRange(["/RL", "HIGHEST"]);
        logonArguments.AddRange(["/RL", "HIGHEST"]);
    }
    var dailyResult = await RunSchtasksAsync(dailyArguments, cancellationToken);
    if (dailyResult != 0)
        return dailyResult;

    var logonResult = await RunSchtasksAsync(logonArguments, cancellationToken);
    if (logonResult != 0)
    {
        Console.Error.WriteLine("The daily task was installed, but the sign-in catch-up task was not.");
        return logonResult;
    }

    var oldLauncherPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HomeFileBackup",
        "scheduled-run.vbs");
    try
    {
        if (File.Exists(oldLauncherPath))
            File.Delete(oldLauncherPath);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Tasks were installed, but the old VBScript launcher could not be removed: {exception.Message}");
    }

    Console.WriteLine($"Installed daily {dailyTime} and sign-in catch-up tasks for {configuration.MachineId}.");
    Console.WriteLine("The schedule runs only while this Windows user is signed in and the PC is available.");
    return 0;
}

static async Task<int> RemoveScheduleAsync(BackupConfiguration configuration, CancellationToken cancellationToken)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Windows Task Scheduler is available only on Windows.");
        return 1;
    }

    var taskPrefix = $"HomeFileBackup-{configuration.MachineId}";
    var dailyResult = await RunSchtasksAsync(["/Delete", "/TN", $"{taskPrefix}-Daily", "/F"], cancellationToken);
    var logonResult = await RunSchtasksAsync(["/Delete", "/TN", $"{taskPrefix}-OnLogon", "/F"], cancellationToken);
    if (dailyResult == 0 && logonResult == 0)
        Console.WriteLine($"Removed scheduled tasks for {configuration.MachineId}.");
    return dailyResult != 0 ? dailyResult : logonResult;
}

static async Task<int> RunSchtasksAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
{
    var startInfo = new ProcessStartInfo("schtasks.exe")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    foreach (var argument in arguments)
        startInfo.ArgumentList.Add(argument);

    using var process = new Process { StartInfo = startInfo };
    try
    {
        if (!process.Start())
            throw new InvalidOperationException("Could not start Windows Task Scheduler.");
    }
    catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
    {
        Console.Error.WriteLine($"Could not start Windows Task Scheduler: {exception.Message}");
        return 1;
    }

    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync(cancellationToken);
    var output = await outputTask;
    var error = await errorTask;
    if (!string.IsNullOrWhiteSpace(output))
        Console.WriteLine(output.Trim());
    if (!string.IsNullOrWhiteSpace(error))
        Console.Error.WriteLine(error.Trim());
    return process.ExitCode;
}

static string QuoteCommandArgument(string value) =>
    $"\"{value}\"";

static string FormatElapsed(TimeSpan elapsed) =>
    $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

static string FormatIoStatistics(BackupIoStatistics statistics) =>
    $"source read {FormatIoBytes(statistics.SourceBytesRead)} at {FormatIoRate(statistics.SourceReadMiBPerSecond)} " +
    $"(active {statistics.SourceReadDuration:g}); repository object write {FormatIoBytes(statistics.RepositoryBytesWritten)} " +
    $"at {FormatIoRate(statistics.RepositoryWriteMiBPerSecond)} (active {statistics.RepositoryWriteDuration:g})";

static string FormatIoRate(double? rate) => rate is double value ? $"{value:N1} MiB/s" : "n/a";

static string FormatIoBytes(long bytes) =>
    bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):N2} GiB" :
    bytes >= 1024L * 1024 ? $"{bytes / (1024d * 1024):N1} MiB" : $"{bytes:N0} bytes";

static string FormatBytes(long bytes) => $"{bytes / (1024d * 1024d * 1024d):N2} GiB ({bytes:N0} bytes)";

static void PrintManifestChanges(BackupManifest manifest, BackupManifest parentManifest, string indent = "")
{
    var changes = GetManifestChanges(manifest, parentManifest);
    Console.WriteLine($"{indent}Manifest changes since parent ({parentManifest.RunId}):");
    Console.WriteLine($"{indent}  Added: {changes.Added:N0}");
    Console.WriteLine($"{indent}  Removed: {changes.Removed:N0}");
    Console.WriteLine($"{indent}  Content changed: {changes.ContentChanged:N0}");
    Console.WriteLine($"{indent}  Unchanged: {changes.Unchanged:N0}");
    if (!manifest.IsComplete)
    {
        Console.WriteLine($"{indent}  Note: this run is incomplete; removed paths can include files omitted because of source issues.");
    }
}

static (int Added, int Removed, int ContentChanged, int Unchanged) GetManifestChanges(
    BackupManifest manifest, BackupManifest parentManifest)
{
    var parentFiles = parentManifest.Files.ToDictionary(GetManifestFileKey, StringComparer.OrdinalIgnoreCase);
    var currentFiles = manifest.Files.ToDictionary(GetManifestFileKey, StringComparer.OrdinalIgnoreCase);
    var added = 0;
    var changed = 0;
    var unchanged = 0;

    foreach (var (key, file) in currentFiles)
    {
        if (!parentFiles.TryGetValue(key, out var parentFile))
        {
            added++;
        }
        else if (!string.Equals(file.Sha256, parentFile.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            changed++;
        }
        else
        {
            unchanged++;
        }
    }

    var removed = parentFiles.Keys.Count(key => !currentFiles.ContainsKey(key));
    return (added, removed, changed, unchanged);
}

static string GetManifestFileKey(ManifestFile file) => $"{file.SourceId}\0{file.RelativePath}";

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
    Console.WriteLine("  HomeFileBackup.Cli retention-preview <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli schedule-preview <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli scheduled-run <config-file>");
    Console.WriteLine("  HomeFileBackup.Cli schedule-install <config-file> [HH:mm]");
    Console.WriteLine("  HomeFileBackup.Cli schedule-remove <config-file>");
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
