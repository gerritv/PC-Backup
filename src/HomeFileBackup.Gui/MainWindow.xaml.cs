using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Text.Json;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using HomeFileBackup.Core;
using Microsoft.Win32;

namespace HomeFileBackup.Gui;

public partial class MainWindow : Window
{
    private const string ThumbsDbPattern = "Thumbs.db";
    private readonly List<SourceDefinition> _sources = [];
    private BackupConfiguration? _configuration;
    private string? _configurationPath;
    private bool _suppressChanges;
    private bool _dirty;
    private CancellationTokenSource? _backupCancellation;
    private readonly ObservableCollection<RunHistoryRow> _history = [];

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        BuildFolderRoots();
    }

    public ObservableCollection<FolderNode> FolderRoots { get; } = [];
    public ObservableCollection<SourceRow> SourceRows { get; } = [];

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var initialPath = arguments.FirstOrDefault(path => !path.StartsWith("-", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(initialPath))
        {
            var defaultPath = Path.Combine(Environment.CurrentDirectory, BackupConfigurationStore.DefaultFileName);
            if (File.Exists(defaultPath)) initialPath = defaultPath;
        }

        if (!string.IsNullOrWhiteSpace(initialPath) && File.Exists(initialPath))
        {
            await LoadConfigurationAsync(initialPath);
        }
        else
        {
            OpenConfigurationDialog();
        }
    }

    private void BuildFolderRoots()
    {
        var profilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var quickAccess = new FolderNode("Quick access", string.Empty, isSpecialRoot: true, isSelectable: false)
        {
            ChildrenLoaded = true
        };
        var knownFolders = new (string Name, string Path)[]
        {
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("Downloads", Path.Combine(profilePath, "Downloads")),
            ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            ("User profile (includes hidden folders)", profilePath)
        };

        foreach (var (name, path) in knownFolders.Where(folder => Directory.Exists(folder.Path))
                     .DistinctBy(folder => NormalizePath(folder.Path), StringComparer.OrdinalIgnoreCase))
            quickAccess.Children.Add(CreateFolderNode(name, path));

        var thisPc = new FolderNode("This PC", string.Empty, isSpecialRoot: true, isSelectable: false)
        {
            ChildrenLoaded = true
        };
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name : $"{drive.Name} ({drive.VolumeLabel})";
                thisPc.Children.Add(CreateFolderNode(label, drive.RootDirectory.FullName));
            }
            catch (IOException)
            {
                // Removable and disconnected drives can disappear while the tree is being built.
            }
        }

        FolderRoots.Add(quickAccess);
        FolderRoots.Add(thisPc);
    }

    private static FolderNode CreateFolderNode(string name, string path)
    {
        var node = new FolderNode(name, NormalizePath(path));
        if (Directory.Exists(path)) node.Children.Add(new FolderNode("Loading…", string.Empty, isPlaceholder: true, isSelectable: false));
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                node.IsSelectable = false;
                node.IsReparsePoint = true;
                node.Children.Clear();
                node.ChildrenLoaded = true;
            }
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
        }
        return node;
    }

    private void FolderNode_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem item || item.DataContext is not FolderNode node || node.IsPlaceholder || node.ChildrenLoaded)
            return;

        node.ChildrenLoaded = true;
        node.Children.Clear();
        _ = LoadFolderChildrenAsync(node);
    }

    private async Task LoadFolderChildrenAsync(FolderNode node)
    {
        try
        {
            var children = await Task.Run(() => Directory.EnumerateDirectories(node.Path)
                .Select(path =>
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    return CreateFolderNode(name, path);
                })
                .OrderBy(child => child.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList());

            foreach (var child in children) node.Children.Add(child);
            RecalculateTreeStates();
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            StatusText.Text = $"Could not list {node.Path}: {exception.Message}";
        }
    }

    private async void OpenConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty)
        {
            var choice = MessageBox.Show("Save your source changes before opening another configuration?", "Unsaved changes",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes) await SaveConfigurationAsync();
        }
        OpenConfigurationDialog();
    }

    private void OpenConfigurationDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open backup configuration",
            Filter = "Backup configuration (backup.config*.json)|backup.config*.json|JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (!string.IsNullOrWhiteSpace(_configurationPath)) dialog.InitialDirectory = Path.GetDirectoryName(_configurationPath);
        if (dialog.ShowDialog(this) == true) _ = LoadConfigurationAsync(dialog.FileName);
    }

    private async Task LoadConfigurationAsync(string path)
    {
        try
        {
            var configuration = await BackupConfigurationStore.LoadAsync(path);
            _configuration = configuration;
            _configurationPath = Path.GetFullPath(path);
            _sources.Clear();
            _sources.AddRange(configuration.Sources);
            _dirty = false;
            _suppressChanges = true;
            try
            {
                ConfigurationPathText.Text = _configurationPath;
                RepositoryText.Text = $"Repository: {configuration.RepositoryPath}";
                RepositoryPathSetting.Text = configuration.RepositoryPath;
                MinimumFreeSpaceText.Text = configuration.MinimumFreeSpaceGiB.ToString();
                KeepFullSetsText.Text = configuration.KeepFullSets.ToString();
                UseVssSnapshotsCheck.IsChecked = configuration.UseVssSnapshots;
                var emailSettings = configuration.EmailNotification;
                EmailNotificationsEnabledCheck.IsChecked = emailSettings?.Enabled == true;
                EmailSubjectText.Text = string.IsNullOrWhiteSpace(emailSettings?.Subject)
                    ? "Home File Backup report" : emailSettings.Subject;
                EmailRecipientsText.Text = string.Join("; ", emailSettings?.Recipients ?? []);
                EmailAccountStatusText.Text = "Sends through the default account in classic Outlook.";
                SourceCountText.Text = _sources.Count.ToString("N0");
                SkipThumbsDbCheck.IsChecked = _sources.Count > 0 && _sources.All(HasThumbsDbExclusion);
                RefreshSourceRows();
                RecalculateTreeStates();
            }
            finally
            {
                _suppressChanges = false;
            }

            var broadBinExclusion = _sources.Any(source => source.ExcludePatterns.Any(pattern =>
                string.Equals(pattern.Trim(), "bin", StringComparison.OrdinalIgnoreCase)));
            StatusText.Text = broadBinExclusion
                ? "Configuration loaded. Review the broad ‘bin’ exclusion; it can skip unrelated data."
                : $"Configuration loaded: {_sources.Count} source folder(s).";
            await RefreshHistoryAsync();
            await RefreshEventLogAsync();
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is InvalidDataException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, $"Could not open configuration.\n\n{exception.Message}", "Open configuration",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SaveConfiguration_Click(object sender, RoutedEventArgs e) => await SaveConfigurationAsync();

    private async Task SaveConfigurationAsync()
    {
        if (_configuration is null || string.IsNullOrWhiteSpace(_configurationPath)) return;
        if (_sources.Count == 0)
        {
            MessageBox.Show(this, "Select at least one source folder before saving.", "No source folders",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            _configuration = _configuration with { Sources = _sources.ToList() };
            await BackupConfigurationStore.SaveReplacingAsync(_configuration, _configurationPath);
            _dirty = false;
            StatusText.Text = $"Saved {_sources.Count} source folder(s) to {_configurationPath}";
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is InvalidDataException)
        {
            MessageBox.Show(this, $"Could not save configuration.\n\n{exception.Message}", "Save configuration",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private BackupEmailNotification ReadEmailSettingsFromUi() => new()
    {
        Enabled = EmailNotificationsEnabledCheck.IsChecked == true,
        Subject = string.IsNullOrWhiteSpace(EmailSubjectText.Text)
            ? "Home File Backup report" : EmailSubjectText.Text.Trim(),
        Recipients = EmailRecipientsText.Text
            .Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
    };

    private async Task SaveEmailSettingsAsync()
    {
        if (_configuration is null || string.IsNullOrWhiteSpace(_configurationPath))
            throw new InvalidOperationException("Open a backup configuration before changing email settings.");
        _configuration = _configuration with
        {
            Sources = _sources.ToList(),
            EmailNotification = ReadEmailSettingsFromUi()
        };
        await BackupConfigurationStore.SaveReplacingAsync(_configuration, _configurationPath);
        _dirty = false;
    }

    private async void SaveEmailSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SaveEmailSettingsAsync();
            EmailAccountStatusText.Text = "Email settings saved.";
        }
        catch (Exception exception)
        {
            EmailAccountStatusText.Text = $"Could not save email settings: {exception.Message}";
        }
    }

    private async void SaveRetentionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null || string.IsNullOrWhiteSpace(_configurationPath)) return;
        if (!long.TryParse(MinimumFreeSpaceText.Text, out var minimum) || minimum < 0 ||
            !int.TryParse(KeepFullSetsText.Text, out var keep) || keep < 1)
        { RetentionStatusText.Text = "Enter a minimum of 0 GiB and a keep count of at least 1."; return; }
        try
        {
            _configuration = _configuration with { MinimumFreeSpaceGiB = minimum, KeepFullSets = keep,
                UseVssSnapshots = UseVssSnapshotsCheck.IsChecked == true, Sources = _sources.ToList() };
            await BackupConfigurationStore.SaveReplacingAsync(_configuration, _configurationPath);
            RetentionStatusText.Text = $"Saved. Backups stop below {minimum} GiB free; retention keeps {keep} Full set(s). VSS is {( _configuration.UseVssSnapshots ? "enabled" : "disabled")}.";
        }
        catch (Exception exception) { RetentionStatusText.Text = $"Could not save settings: {exception.Message}"; }
    }

    private async void ScanSources_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null || _sources.Count == 0) return;
        ScanSourcesButton.IsEnabled = false;
        ScanResultsGrid.ItemsSource = null;
        var rows = new List<SourceScanRow>();
        try
        {
            MaintenanceStatusText.Text = "Scanning configured sources…";
            var scanner = new SourceScanner();
            foreach (var source in _sources.ToArray())
            {
                MaintenanceStatusText.Text = $"Scanning {source.Name}: {source.Path}";
                var result = await Task.Run(() => scanner.Scan(source.Path, excludePatterns: source.ExcludePatterns));
                var totalBytes = result.LocalFiles.Sum(file => file.Length);
                var largest = result.LocalFiles.OrderByDescending(file => file.Length).Take(3)
                    .Select(file => $"{Path.GetFileName(file.FullPath)} ({FormatBytes(file.Length)})");
                rows.Add(new SourceScanRow(source.Name ?? source.Path, source.Path, result.LocalFiles.Count,
                    totalBytes, FormatBytes(totalBytes), result.ExclusionMatches, result.Issues.Count,
                    string.Join(Environment.NewLine, largest)));
                ScanResultsGrid.ItemsSource = rows.ToArray();
            }

            var count = rows.Sum(row => row.FileCount);
            var bytes = rows.Sum(row => row.SizeBytes);
            MaintenanceStatusText.Text = $"Scan complete: {count:N0} files, {FormatBytes(bytes)}, " +
                $"{rows.Sum(row => row.ExcludedCount):N0} exclusions, {rows.Sum(row => row.IssueCount):N0} issues. Excluded files are not included in size totals.";
        }
        catch (Exception exception)
        {
            MaintenanceStatusText.Text = $"Scan could not complete: {exception.Message}";
        }
        finally
        {
            ScanSourcesButton.IsEnabled = true;
        }
    }

    private void CleanLog_Click(object sender, RoutedEventArgs e)
    {
        var logDirectory = Path.GetDirectoryName(new BackupEventLog().LogPath)!;
        var logFiles = new[] { new BackupEventLog().LogPath, Path.Combine(logDirectory, "scheduled-email-events.jsonl") };
        var existing = logFiles.Where(File.Exists).ToArray();
        if (existing.Length == 0)
        {
            MaintenanceStatusText.Text = "There are no local log files to clean.";
            return;
        }

        var answer = MessageBox.Show(this, $"Delete {existing.Length} local log file(s)? This cannot be undone.",
            "Clean local logs", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            foreach (var path in existing) File.Delete(path);
            EventLogText.Text = "No failure events loaded.";
            MaintenanceStatusText.Text = $"Deleted {existing.Length} local log file(s).";
        }
        catch (Exception exception)
        {
            MaintenanceStatusText.Text = $"Could not clean logs: {exception.Message}";
        }
    }

    private async void ApplyMaintenanceRetention_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null) return;
        try
        {
            var diagnostics = new RepositoryDiagnostics();
            var repository = new BackupRepository(_configuration);
            var preview = await diagnostics.PreviewRetentionAsync(repository, _configuration.KeepFullSets);
            if (preview.Sets.Count == 0) { MaintenanceStatusText.Text = "No verified Full backup sets were found."; return; }
            var selection = new RetentionPreviewWindow(preview) { Owner = this };
            if (selection.ShowDialog() != true) return;
            var selected = selection.SelectedSets;
            if (selected.Count == 0) { MaintenanceStatusText.Text = "No backup sets selected."; return; }
            var answer = MessageBox.Show(this,
                $"Delete {selected.Count} selected Full set(s) and their dependent runs from:\n{repository.RootPath}\n\nObjects still referenced by other runs will be kept. This cannot be undone.",
                "Delete selected backups", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
            var result = await diagnostics.DeleteFullSetsAsync(repository, selected.Select(set => set.RunId).ToArray());
            MaintenanceStatusText.Text = $"Deleted {result.DeletedRuns:N0} run(s), removed {result.DeletedObjects:N0} objects, reclaimed {FormatBytes(result.ReclaimedBytes)}.";
            await RefreshHistoryAsync();
        }
        catch (Exception exception) { MaintenanceStatusText.Text = $"Backup cleanup could not complete: {exception.Message}"; }
    }

    private async void ApplyRetention_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null) return;
        try
        {
            var diagnostics = new RepositoryDiagnostics();
            var repository = new BackupRepository(_configuration);
            var preview = await diagnostics.PreviewRetentionAsync(repository, _configuration.KeepFullSets);
            var candidates = preview.Sets.Where(set => !set.WouldRetain).ToArray();
            if (candidates.Length == 0) { RetentionStatusText.Text = "No older Full sets need deletion."; return; }
            var answer = MessageBox.Show(this, $"Delete {candidates.Length} old Full set(s) and their dependent runs? Objects not referenced by remaining runs will also be removed. This cannot be undone.", "Delete retained backups", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
            var result = await diagnostics.ApplyRetentionAsync(repository, _configuration.KeepFullSets);
            RetentionStatusText.Text = $"Deleted {result.DeletedRuns:N0} run(s), removed {result.DeletedObjects:N0} objects, reclaimed {FormatBytes(result.ReclaimedBytes)}.";
            await RefreshHistoryAsync();
        }
        catch (Exception exception) { RetentionStatusText.Text = $"Retention could not complete: {exception.Message}"; }
    }

    private async void TestEmail_Click(object sender, RoutedEventArgs e)
    {
        TestEmailButton.IsEnabled = false;
        try
        {
            await SaveEmailSettingsAsync();
            EmailAccountStatusText.Text = "Sending test email through classic Outlook…";
            await new BackupEmailNotifier().SendTestEmailAsync(_configuration!.EmailNotification!);
            EmailAccountStatusText.Text = "Classic Outlook accepted the test email. Check the configured recipient inbox.";
        }
        catch (Exception exception)
        {
            EmailAccountStatusText.Text = $"Test email failed: {exception.Message}";
        }
        finally
        {
            TestEmailButton.IsEnabled = true;
        }
    }

    private async void StartBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null) return;
        if (_dirty)
        {
            await SaveConfigurationAsync();
            if (_dirty) return;
        }

        if (_configuration.UseVssSnapshots && !IsAdministrator())
        {
            var answer = MessageBox.Show(this,
                "VSS snapshots require Administrator rights. Reopen Home File Backup with elevation, then start the backup again?",
                "Administrator rights required", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
            {
                try
                {
                    var elevated = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                    elevated.ArgumentList.Add(_configurationPath!);
                    Process.Start(elevated);
                    Close();
                }
                catch (System.ComponentModel.Win32Exception exception)
                { StatusText.Text = exception.NativeErrorCode == 1223 ? "Elevation was cancelled; no backup was started." : exception.Message; }
            }
            return;
        }

        var kindName = (BackupKindCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Full";
        if (!Enum.TryParse<BackupKind>(kindName, out var kind)) kind = BackupKind.Full;
        if (kind != BackupKind.Full)
        {
            try
            {
                var previousRuns = await new BackupRepository(_configuration).ListRunsAsync();
                if (!previousRuns.Any(run => run.Kind == BackupKind.Full && run.Verified && run.IsComplete))
                {
                    MessageBox.Show(this, "A verified, complete Full backup is required before a Differential or Incremental run.",
                        "Full backup required", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception exception) when (IsFileSystemException(exception) || exception is InvalidDataException)
            {
                MessageBox.Show(this, exception.Message, "Could not read run history", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        _backupCancellation = new CancellationTokenSource();
        StartBackupButton.IsEnabled = false;
        BackupKindCombo.IsEnabled = false;
        CancelBackupButton.IsEnabled = true;
        RunProgressBar.IsIndeterminate = true;
        RunProgressBar.Value = 0;
        var started = DateTimeOffset.Now;
        StartTimeText.Text = started.ToString("g");
        RunStatusText.Text = $"{kind} backup running";
        RunDetailText.Text = "Preparing backup…";
        StatusText.Text = $"{kind} backup started at {started:g}.";
        string? runId = null;
        var eventLog = new BackupEventLog();
        try
        {
            var engine = new FullBackupEngine();
            var lastUiTick = 0L;
            BackupProgressPhase? lastUiPhase = null;
            var manifest = await Task.Run(() => engine.CreateAsync(_configuration, kind, progress =>
            {
                var tick = Environment.TickCount64;
                if (lastUiPhase == progress.Phase && tick - lastUiTick < 250) return;
                lastUiTick = tick;
                lastUiPhase = progress.Phase;
                Dispatcher.InvokeAsync(() =>
                {
                    RunStatusText.Text = $"{kind} backup · {progress.Phase}";
                    RunDetailText.Text = $"{progress.FilesProcessed:N0} / {progress.TotalFiles:N0} files   ·   {FormatBytes(progress.BytesProcessed)} / {FormatBytes(progress.TotalBytes)}   ·   {progress.Elapsed:g}\n{progress.CurrentPath}";
                    RunProgressBar.IsIndeterminate = progress.TotalFiles == 0 || progress.Phase == BackupProgressPhase.Scanning;
                    if (!RunProgressBar.IsIndeterminate && progress.TotalFiles > 0)
                        RunProgressBar.Value = Math.Min(100, 100d * progress.FilesProcessed / progress.TotalFiles);
                });
            }, _backupCancellation.Token, created => runId = created), _backupCancellation.Token);

            string retentionNote = "";
            if (manifest.Verified && manifest.IsComplete)
            {
                try
                {
                    var result = await new RepositoryDiagnostics().ApplyRetentionAsync(new BackupRepository(_configuration), _configuration.KeepFullSets, _backupCancellation.Token);
                    if (result.DeletedRuns > 0) retentionNote = $" Retention removed {result.DeletedRuns:N0} old run(s) and reclaimed {FormatBytes(result.ReclaimedBytes)}.";
                }
                catch (Exception exception) when (IsFileSystemException(exception) || exception is InvalidDataException or InvalidOperationException)
                { retentionNote = $" Retention cleanup could not complete: {exception.Message}"; }
            }

            RunProgressBar.IsIndeterminate = false;
            RunProgressBar.Value = 100;
            RunStatusText.Text = manifest.IsComplete ? "Backup verified" : "Backup finished with issues";
            RunDetailText.Text = $"{manifest.Files.Count:N0} files · {manifest.Issues.Count:N0} issue(s) · {DateTimeOffset.Now - started:g}\n{FormatIoStatistics(manifest.IoStatistics)}";
            StatusText.Text = $"{kind} run {manifest.RunId} {(manifest.IsComplete ? "completed and verified" : "verified with source issues")}.{retentionNote}";
        }
        catch (OperationCanceledException)
        {
            RunStatusText.Text = "Backup cancelled";
            RunDetailText.Text = "The run was cancelled. Staging data is retained for recovery diagnostics.";
            StatusText.Text = "Backup cancelled; recovery data was left untouched.";
            await TryLogEventAsync(eventLog, runId, "Cancelled", kind, "The user cancelled the run.");
        }
        catch (Exception exception)
        {
            RunStatusText.Text = "Backup failed";
            RunDetailText.Text = exception.Message;
            StatusText.Text = "Backup failed. See History for the recorded event.";
            await TryLogEventAsync(eventLog, runId, "Failed", kind, exception.ToString());
            MessageBox.Show(this, exception.Message, "Backup failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _backupCancellation.Dispose();
            _backupCancellation = null;
            StartBackupButton.IsEnabled = true;
            BackupKindCombo.IsEnabled = true;
            CancelBackupButton.IsEnabled = false;
            await RefreshHistoryAsync();
            await RefreshEventLogAsync();
        }
    }

    private void CancelBackup_Click(object sender, RoutedEventArgs e) => _backupCancellation?.Cancel();

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e) => await RefreshHistoryAsync();

    private async Task RefreshHistoryAsync()
    {
        if (_configuration is null) return;
        try
        {
            var runs = await new BackupRepository(_configuration).ListRunsAsync();
            _history.Clear();
            foreach (var run in runs)
                _history.Add(new RunHistoryRow(run));
            HistoryGrid.ItemsSource = _history;
            var latest = runs.FirstOrDefault();
            LastRunText.Text = latest is null ? "No completed runs" :
                $"{latest.Kind} · {(latest.StartedUtc ?? latest.CreatedUtc).ToLocalTime():g} · {(latest.IsComplete ? "Complete" : "Issues")}";
            if (latest is null) StartTimeText.Text = "—";
            RunIssuesText.Text = "Select a run above to view its issue details.";
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is InvalidDataException or JsonException)
        {
            StatusText.Text = $"Could not load run history: {exception.Message}";
        }
    }

    private void History_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not RunHistoryRow row)
        {
            RestoreSelectedButton.IsEnabled = false;
            return;
        }
        var manifest = row.Manifest;
        RestoreSelectedButton.IsEnabled = manifest.Verified;
        RunIssuesText.Text = $"Started: {(manifest.StartedUtc ?? manifest.CreatedUtc).ToLocalTime():g}\nFinished: {manifest.CreatedUtc.ToLocalTime():g}\nType: {manifest.Kind}\nResult: {(manifest.Verified ? "Verified" : "Not verified")} / {(manifest.IsComplete ? "Complete" : "Incomplete")}\nFiles: {manifest.Files.Count:N0}\nRun ID: {manifest.RunId}\nI/O: {FormatIoStatistics(manifest.IoStatistics)}\n\n" +
            (manifest.Issues.Count == 0 ? "No source issues recorded." : string.Join(Environment.NewLine, manifest.Issues.Select(issue => $"[{issue.Kind}] {issue.Path}\n  {issue.Message}")));
    }

    private void RestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_configuration is null || HistoryGrid.SelectedItem is not RunHistoryRow row)
            return;
        var restoreWindow = new RestoreWindow(_configuration, row.Manifest) { Owner = this };
        restoreWindow.ShowDialog();
    }

    private async Task RefreshEventLogAsync()
    {
        var path = new BackupEventLog().LogPath;
        if (!File.Exists(path))
        {
            EventLogText.Text = "No failure, cancellation, or interruption events recorded.";
            return;
        }
        try
        {
            var lines = await File.ReadAllLinesAsync(path);
            var entries = lines.Reverse().Select(line =>
            {
                try
                {
                    var item = JsonSerializer.Deserialize<BackupEventRecord>(line);
                    return item is null ? null : $"{item.OccurredUtc.ToLocalTime():g} · {item.Status} · {item.BackupType}\n{item.Details}";
                }
                catch (JsonException) { return null; }
            }).Where(item => item is not null).Take(50);
            EventLogText.Text = string.Join(Environment.NewLine + Environment.NewLine, entries);
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            EventLogText.Text = $"Could not read the event log: {exception.Message}";
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var path = new BackupEventLog().LogPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    private async void InstallSchedule_Click(object sender, RoutedEventArgs e) => await RunScheduleCommandAsync("schedule-install");
    private async void RemoveSchedule_Click(object sender, RoutedEventArgs e) => await RunScheduleCommandAsync("schedule-remove");

    private async Task RunScheduleCommandAsync(string command)
    {
        if (_configuration is null || string.IsNullOrWhiteSpace(_configurationPath)) return;
        var installedCli = Path.Combine(AppContext.BaseDirectory, "HomeFileBackup.Cli.exe");
        var cliProject = FindCliProject();
        if (!File.Exists(installedCli) && cliProject is null)
        {
            ScheduleStatusText.Text = "CLI project not found. Use the CLI schedule-install command for this build.";
            return;
        }
        var start = new ProcessStartInfo(File.Exists(installedCli) ? installedCli : "dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (!File.Exists(installedCli)) { start.ArgumentList.Add("run"); start.ArgumentList.Add("--project"); start.ArgumentList.Add(cliProject!); start.ArgumentList.Add("--"); }
        start.ArgumentList.Add(command); start.ArgumentList.Add(_configurationPath);
        if (command == "schedule-install")
        {
            if (!TimeOnly.TryParse(ScheduleTimeText.Text, out var time))
            {
                ScheduleStatusText.Text = "Enter a valid local time, for example 02:00.";
                return;
            }
            start.ArgumentList.Add(time.ToString("HH:mm"));
        }
        if (command == "schedule-install" && _configuration.UseVssSnapshots && !IsAdministrator())
        {
            try
            {
                var elevated = new ProcessStartInfo(start.FileName) { UseShellExecute = true, Verb = "runas", WorkingDirectory = start.WorkingDirectory };
                foreach (var argument in start.ArgumentList) elevated.ArgumentList.Add(argument);
                Process.Start(elevated);
                ScheduleStatusText.Text = "Approve the Administrator prompt to install the VSS enabled schedule.";
            }
            catch (System.ComponentModel.Win32Exception exception)
            { ScheduleStatusText.Text = exception.NativeErrorCode == 1223 ? "Elevation was cancelled; the schedule was not changed." : exception.Message; }
            return;
        }
        try
        {
            ScheduleStatusText.Text = "Updating Windows Task Scheduler…";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the .NET CLI.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            ScheduleStatusText.Text = process.ExitCode == 0 ? await outputTask : await errorTask;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            ScheduleStatusText.Text = exception.Message;
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string? FindCliProject()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                var candidate = Path.Combine(current.FullName, "src", "HomeFileBackup.Cli", "HomeFileBackup.Cli.csproj");
                if (File.Exists(candidate)) return candidate;
                current = current.Parent;
            }
        }
        return null;
    }

    private static async Task TryLogEventAsync(BackupEventLog log, string? runId, string status, BackupKind kind, string details)
    {
        try { await log.AppendAsync(runId ?? $"unknown-{Guid.NewGuid():N}", status, kind.ToString(), "", details); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.0} {units[unit]}";
    }

    private static string FormatIoStatistics(BackupIoStatistics statistics) =>
        $"Source read {FormatBytes(statistics.SourceBytesRead)} at {FormatIoRate(statistics.SourceReadMiBPerSecond)} " +
        $"(active {statistics.SourceReadDuration:g}); repository object write {FormatBytes(statistics.RepositoryBytesWritten)} " +
        $"at {FormatIoRate(statistics.RepositoryWriteMiBPerSecond)} (active {statistics.RepositoryWriteDuration:g})";

    private static string FormatIoRate(double? rate) => rate is double value ? $"{value:N1} MiB/s" : "n/a";

    private void FolderCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressChanges || sender is not CheckBox { DataContext: FolderNode node } || node.IsSpecialRoot || node.IsPlaceholder)
            return;

        UpdateSelection(node.Path, node.IsChecked == true);
        _dirty = true;
        RefreshSourceRows();
        RecalculateTreeStates();
    }

    private void UpdateSelection(string path, bool include)
    {
        var normalized = NormalizePath(path);
        var exact = _sources.Where(source => PathsEqual(source.Path, normalized)).ToList();
        var descendants = _sources.Where(source => IsUnder(source.Path, normalized) && !PathsEqual(source.Path, normalized)).ToList();
        var ancestors = _sources.Where(source => IsUnder(normalized, source.Path) && !PathsEqual(source.Path, normalized)).ToList();

        if (include)
        {
            if (exact.Count > 0)
            {
                foreach (var source in exact)
                    ReplaceSource(source, source with { ExcludePatterns = source.ExcludePatterns.Where(pattern =>
                        !IsPathPatternWithin(pattern, normalized, source.Path)).ToList() });
                RemoveDescendantSources(normalized);
                return;
            }

            var includedAncestors = ancestors.Where(source => !IsExcluded(source, normalized)).ToList();
            if (includedAncestors.Count > 0)
            {
                foreach (var source in includedAncestors)
                    ReplaceSource(source, source with { ExcludePatterns = source.ExcludePatterns.Where(pattern =>
                        !IsPathPatternWithin(pattern, normalized, source.Path)).ToList() });
                RemoveDescendantSources(normalized);
                return;
            }

            var newSource = CreateSource(normalized);
            RemoveDescendantSources(normalized);
            _sources.Add(newSource);
            return;
        }

        foreach (var source in exact.Concat(descendants).Distinct().ToList()) _sources.Remove(source);
        foreach (var ancestor in ancestors.Where(source => !IsExcluded(source, normalized)).ToList())
        {
            var relative = ToRelativePattern(ancestor.Path, normalized);
            if (relative.Length > 0 && !ancestor.ExcludePatterns.Contains(relative, StringComparer.OrdinalIgnoreCase))
                ReplaceSource(ancestor, ancestor with { ExcludePatterns = ancestor.ExcludePatterns.Append(relative).ToList() });
        }
    }

    private SourceDefinition CreateSource(string path) => new()
    {
        Id = $"source-{Guid.NewGuid():N}",
        Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path,
        Path = path,
        ExcludePatterns = SkipThumbsDbCheck.IsChecked == true ? [ThumbsDbPattern] : []
    };

    private SourceDefinition ReplaceSource(SourceDefinition oldSource, SourceDefinition newSource)
    {
        var index = _sources.IndexOf(oldSource);
        if (index >= 0) _sources[index] = newSource;
        return newSource;
    }

    private void RemoveDescendantSources(string path)
    {
        foreach (var source in _sources.Where(source => IsUnder(source.Path, path) && !PathsEqual(source.Path, path)).ToList())
            _sources.Remove(source);
    }

    private void SkipThumbsDb_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressChanges || _sources.Count == 0) return;
        var shouldExclude = SkipThumbsDbCheck.IsChecked == true;
        for (var index = 0; index < _sources.Count; index++)
        {
            var source = _sources[index];
            var patterns = source.ExcludePatterns.Where(pattern => !string.Equals(pattern, ThumbsDbPattern, StringComparison.OrdinalIgnoreCase)).ToList();
            if (shouldExclude) patterns.Add(ThumbsDbPattern);
            _sources[index] = source with { ExcludePatterns = patterns };
        }
        _dirty = true;
        RefreshSourceRows();
    }

    private void AddPath_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a source folder", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        if (!Directory.Exists(dialog.FolderName))
        {
            MessageBox.Show(this, "That folder is not available.", "Add source folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        UpdateSelection(dialog.FolderName, include: true);
        _dirty = true;
        RefreshSourceRows();
        RecalculateTreeStates();
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is not SourceRow row) return;
        _sources.Remove(row.Source);
        _dirty = true;
        RefreshSourceRows();
        RecalculateTreeStates();
    }

    private void SourcesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = (SourcesList.SelectedItem as SourceRow)?.Source;
        ExclusionsText.IsEnabled = selected is not null;
        ApplyExclusionsButton.IsEnabled = selected is not null;
        ExclusionsText.Text = selected is null ? string.Empty : string.Join(Environment.NewLine, selected.ExcludePatterns);
    }

    private void ApplyExclusions_Click(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is not SourceRow row) return;
        var patterns = ExclusionsText.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ReplaceSource(row.Source, row.Source with { ExcludePatterns = patterns });
        _dirty = true;
        RefreshSourceRows();
        RecalculateTreeStates();
        StatusText.Text = $"Applied {patterns.Count} exclusion pattern(s) to {row.Source.Name}.";
    }

    private void RefreshSourceRows()
    {
        SourceRows.Clear();
        foreach (var source in _sources.OrderBy(source => source.Path, StringComparer.OrdinalIgnoreCase))
        {
            var exclusions = source.ExcludePatterns.Count == 0
                ? "No exclusions"
                : $"Excludes: {string.Join(", ", source.ExcludePatterns)}";
            SourceRows.Add(new SourceRow(source, source.Name ?? Path.GetFileName(source.Path), source.Path, exclusions));
        }
        SourceCountText.Text = _sources.Count.ToString("N0");
    }

    private void RecalculateTreeStates()
    {
        _suppressChanges = true;
        try
        {
            foreach (var root in FolderRoots) UpdateNodeState(root);
        }
        finally
        {
            _suppressChanges = false;
        }
    }

    private bool? UpdateNodeState(FolderNode node)
    {
        if (node.IsPlaceholder) return false;
        var children = node.Children.Where(child => !child.IsPlaceholder).Select(UpdateNodeState).ToList();
        if (node.IsSpecialRoot)
        {
            node.IsChecked = children.Any(state => state != false) ? null : false;
            return node.IsChecked;
        }

        var included = IsPathIncluded(node.Path);
        var partialByRules = _sources.Any(source => IsUnder(source.Path, node.Path) && !PathsEqual(source.Path, node.Path)) ||
                             _sources.Any(source => PathsEqual(source.Path, node.Path) && HasExcludedDescendants(source));
        bool? result = included;
        if (partialByRules || children.Any(state => state != included)) result = null;
        node.IsChecked = result;
        return result;
    }

    private bool IsPathIncluded(string path)
    {
        var candidates = _sources.Where(source => IsUnder(path, source.Path))
            .OrderByDescending(source => NormalizePath(source.Path).Length).ToList();
        if (candidates.Count == 0) return false;
        var deepestLength = NormalizePath(candidates[0].Path).Length;
        return candidates.Where(source => NormalizePath(source.Path).Length == deepestLength)
            .Any(source => !IsExcluded(source, path));
    }

    private static bool IsExcluded(SourceDefinition source, string path)
    {
        var relative = Path.GetRelativePath(source.Path, path);
        if (relative == ".") return false;
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var count = 1; count <= parts.Length; count++)
        {
            var relativePrefix = string.Join('/', parts.Take(count));
            var name = parts[count - 1];
            foreach (var rawPattern in source.ExcludePatterns)
            {
                var pattern = rawPattern.Trim().Replace('\\', '/').Trim('/');
                if (pattern.Length == 0) continue;
                if (!pattern.Contains('/') && FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
                if (pattern.Contains('/') && (FileSystemName.MatchesSimpleExpression(pattern, relativePrefix, ignoreCase: true) ||
                    (!pattern.Contains('*') && !pattern.Contains('?') && relativePrefix.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase))))
                    return true;
            }
        }
        return false;
    }

    private static bool HasExcludedDescendants(SourceDefinition source) =>
        source.ExcludePatterns.Any(pattern => pattern.Contains('/') || pattern.Trim().Length > 0);

    private static bool IsPathPatternWithin(string pattern, string subtree, string sourceRoot)
    {
        var normalized = pattern.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length == 0 || !normalized.Contains('/')) return false;
        var relativeSubtree = ToRelativePattern(sourceRoot, subtree);
        if (relativeSubtree.Length == 0) return true;
        return normalized.Equals(relativeSubtree, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(relativeSubtree + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToRelativePattern(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." ? string.Empty : relative.Replace('\\', '/').Trim('/');
    }

    private static bool HasThumbsDbExclusion(SourceDefinition source) =>
        source.ExcludePatterns.Any(pattern => string.Equals(pattern, ThumbsDbPattern, StringComparison.OrdinalIgnoreCase));

    private static bool IsUnder(string path, string root)
    {
        try
        {
            var relative = Path.GetRelativePath(NormalizePath(root), NormalizePath(path));
            return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsFileSystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}

public sealed record SourceScanRow(string SourceName, string Path, int FileCount, long SizeBytes,
    string TotalSize, int ExcludedCount, int IssueCount, string LargestFiles);

public sealed record SourceRow(SourceDefinition Source, string Name, string Path, string ExclusionSummary);

public sealed record RunHistoryRow(BackupManifest Manifest)
{
    public string Started => (Manifest.StartedUtc ?? Manifest.CreatedUtc).ToLocalTime().ToString("g");
    public string Kind => Manifest.Kind.ToString();
    public string Result => Manifest.Verified ? Manifest.IsComplete ? "Verified" : "Verified · issues" : "Not verified";
    public int FileCount => Manifest.Files.Count;
    public int IssueCount => Manifest.Issues.Count;
    public string SourceReadRate => Manifest.IoStatistics.SourceReadMiBPerSecond is double rate ? $"{rate:N1} MiB/s" : "n/a";
    public string RepositoryWriteRate => Manifest.IoStatistics.RepositoryWriteMiBPerSecond is double rate ? $"{rate:N1} MiB/s" : "n/a";
    public string RunId => Manifest.RunId;
}
