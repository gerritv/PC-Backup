using System.Text.Json;
using HomeFileBackup.Core;

if (args.Length >= 2 && string.Equals(args[0], "config", StringComparison.OrdinalIgnoreCase) &&
    string.Equals(args[1], "init", StringComparison.OrdinalIgnoreCase))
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
            .Select((source, index) => new SourceDefinition
            {
                Id = $"source-{index + 1}",
                Path = Path.GetFullPath(source)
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
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine($"Could not create configuration: {exception.Message}");
        return 1;
    }
}

if (args.Length < 2 || !string.Equals(args[0], "scan", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("HomeFileBackup — source scanner");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  HomeFileBackup.Cli config init <config-file> <repository-path> <source-folder> [source-folder ...]");
    Console.WriteLine("  HomeFileBackup.Cli scan <folder> [folder ...]");
    return 0;
}

var scanner = new SourceScanner();
var exitCode = 0;
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    foreach (var root in args.Skip(1))
    {
        Console.WriteLine($"Scanning: {root}");
        var result = scanner.Scan(
            root,
            progress => Console.Write($"\r  {progress.FilesInspected:N0} files, {progress.DirectoriesVisited:N0} folders; {Path.GetFileName(progress.CurrentPath)}"),
            cancellation.Token);
        Console.WriteLine();
        PrintSummary(result);

        if (result.Issues.Count > 0)
        {
            exitCode = 2;
            await SaveIssueReportAsync(result);
        }
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine();
    Console.WriteLine("Scan cancelled. No backup data was changed.");
    return 130;
}

return exitCode;

static void PrintSummary(SourceScanResult result)
{
    Console.WriteLine("Scan summary");
    Console.WriteLine($"  Directories visited:      {result.DirectoriesVisited:N0}");
    Console.WriteLine($"  Files inspected:          {result.FilesInspected:N0}");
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
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(reportPath, json);
        Console.WriteLine($"Full issue list: {reportPath}");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Could not save detailed issue report: {exception.Message}");
    }
}
