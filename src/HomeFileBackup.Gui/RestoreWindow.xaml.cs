using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using HomeFileBackup.Core;
using Microsoft.Win32;

namespace HomeFileBackup.Gui;

public partial class RestoreWindow : Window
{
    private readonly BackupConfiguration _configuration;
    private readonly BackupManifest _manifest;
    private CancellationTokenSource? _restoreCancellation;
    private bool _treeLoaded;

    public RestoreWindow(BackupConfiguration configuration, BackupManifest manifest)
    {
        InitializeComponent();
        _configuration = configuration;
        _manifest = manifest;
        DataContext = this;
        RunSummaryText.Text = $"{manifest.Kind} · {(manifest.StartedUtc ?? manifest.CreatedUtc).ToLocalTime():g} · {manifest.Files.Count:N0} files · {manifest.RunId}";
        IncompleteWarningText.Text = manifest.IsComplete
            ? ""
            : $"This backup is incomplete and recorded {manifest.Issues.Count:N0} source issue(s). Some files may be missing from this restore point.";
        Loaded += Window_Loaded;
    }

    public ObservableCollection<RestoreTreeNode> RestoreRoots { get; } = [];

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_treeLoaded)
            return;
        _treeLoaded = true;
        RestoreStatusText.Text = "Preparing the file and folder list…";
        RestoreTree.IsEnabled = false;
        try
        {
            var roots = await Task.Run(() => BuildTree(_manifest));
            foreach (var root in roots)
                RestoreRoots.Add(root);
            RestoreTree.IsEnabled = SelectedRestoreRadio.IsChecked == true;
            RestoreStatusText.Text = "Choose a destination folder and restore scope.";
        }
        catch (Exception exception)
        {
            RestoreStatusText.Text = $"Could not build the selection tree: {exception.Message}";
        }
    }

    private static IReadOnlyList<RestoreTreeNode> BuildTree(BackupManifest manifest)
    {
        var roots = new List<RestoreTreeNode>();
        var rootsById = new Dictionary<string, RestoreTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in manifest.Sources)
        {
            var root = new RestoreTreeNode(source.Name, source.SourceId, "", isDirectory: true, parent: null);
            roots.Add(root);
            rootsById.Add(source.SourceId, root);
        }

        foreach (var file in manifest.Files)
        {
            if (!rootsById.TryGetValue(file.SourceId, out var parent))
                throw new InvalidDataException($"File references an unknown source: {file.SourceId}");

            var relativePath = file.RelativePath.Replace('\\', '/');
            var segments = relativePath.Split('/');
            if (segments.Length == 0 || segments.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Manifest contains an invalid relative path.");

            var folderPath = "";
            for (var index = 0; index < segments.Length - 1; index++)
            {
                folderPath = folderPath.Length == 0 ? segments[index] : $"{folderPath}/{segments[index]}";
                parent = parent.GetOrAddChild(segments[index], folderPath, isDirectory: true);
            }

            var fileNode = parent.GetOrAddChild(segments[^1], relativePath, isDirectory: false);
            if (fileNode.HasChildren)
                throw new InvalidDataException($"A file path is also used as a folder: {relativePath}");
        }

        return roots;
    }

    private void RestoreScope_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || RestoreTree is null || SelectedRestoreRadio is null)
            return;
        RestoreTree.IsEnabled = SelectedRestoreRadio.IsChecked == true && _treeLoaded && _restoreCancellation is null;
    }

    private void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where to restore the backup",
            Multiselect = false,
            InitialDirectory = Directory.Exists(DestinationText.Text)
                ? DestinationText.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog(this) == true)
            DestinationText.Text = dialog.FolderName;
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_restoreCancellation is not null)
            return;
        if (!Path.IsPathFullyQualified(DestinationText.Text.Trim()))
        {
            MessageBox.Show(this, "Choose an absolute destination folder.", "Restore destination",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var destination = Path.GetFullPath(DestinationText.Text.Trim());
        var isFullRestore = FullRestoreRadio.IsChecked == true;
        var selection = isFullRestore ? null : GetSelectedEntries();
        if (selection is { Count: 0 })
        {
            MessageBox.Show(this, "Select at least one file or folder from the backup tree.", "Restore scope",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var scopeDescription = isFullRestore
            ? $"all { _manifest.Files.Count:N0} files"
            : $"{selection!.Count:N0} selected file/folder branch(es)";
        var destinationDescription = Directory.Exists(destination) ? destination : $"{destination} (new folder)";
        var overwriteDescription = OverwriteExistingCheck.IsChecked == true
            ? "Existing files at matching paths will be overwritten."
            : "Existing files at matching paths will stop the restore before copying.";
        var incompleteDescription = _manifest.IsComplete
            ? ""
            : $"\n\nWarning: this backup is incomplete and has {_manifest.Issues.Count:N0} source issue(s).";
        var answer = MessageBox.Show(this,
            $"Restore {scopeDescription} from run {_manifest.RunId} to:\n{destinationDescription}\n\n{overwriteDescription}{incompleteDescription}",
            "Confirm restore", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        _restoreCancellation = new CancellationTokenSource();
        var cancellationToken = _restoreCancellation.Token;
        var overwriteExisting = OverwriteExistingCheck.IsChecked == true;
        var uiDispatcher = Dispatcher;
        RestoreButton.IsEnabled = false;
        CloseButton.IsEnabled = false;
        CancelRestoreButton.IsEnabled = true;
        RestoreTree.IsEnabled = false;
        RestoreProgressBar.IsIndeterminate = true;
        RestoreProgressBar.Value = 0;
        RestoreStatusText.Text = "Preparing restore…";
        try
        {
            var engine = new RestoreEngine();
            var result = await Task.Run(() => engine.RestoreRunAsync(_configuration, _manifest.RunId, destination,
                progress => uiDispatcher.Invoke(() =>
                {
                    RestoreStatusText.Text = $"{progress.FilesProcessed:N0} / {progress.TotalFiles:N0} files · " +
                                             $"{progress.BytesProcessed:N0} / {progress.TotalBytes:N0} bytes · {progress.Elapsed:g}\n" +
                                             progress.CurrentPath;
                    RestoreProgressBar.IsIndeterminate = progress.TotalFiles == 0;
                    if (progress.TotalFiles > 0)
                        RestoreProgressBar.Value = Math.Min(100, 100d * progress.FilesProcessed / progress.TotalFiles);
                }),
                cancellationToken, selection, overwriteExisting), cancellationToken);
            RestoreProgressBar.IsIndeterminate = false;
            RestoreProgressBar.Value = 100;
            RestoreStatusText.Text = $"Restore complete: {result.FilesRestored:N0} files, {result.BytesRestored:N0} bytes, {result.Elapsed:g}.";
            RestoreButton.IsEnabled = false;
            CloseButton.IsEnabled = true;
            CancelRestoreButton.IsEnabled = false;
        }
        catch (OperationCanceledException)
        {
            RestoreProgressBar.IsIndeterminate = false;
            RestoreStatusText.Text = "Restore cancelled. Files already restored remain at the destination.";
        }
        catch (Exception exception)
        {
            RestoreProgressBar.IsIndeterminate = false;
            RestoreStatusText.Text = $"Restore failed: {exception.Message}";
            MessageBox.Show(this, exception.Message, "Restore failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _restoreCancellation.Dispose();
            _restoreCancellation = null;
            RestoreTree.IsEnabled = SelectedRestoreRadio.IsChecked == true;
            RestoreButton.IsEnabled = true;
            CloseButton.IsEnabled = true;
            CancelRestoreButton.IsEnabled = false;
        }
    }

    private List<RestoreSelection> GetSelectedEntries()
    {
        var selected = new List<RestoreSelection>();
        foreach (var root in RestoreRoots)
            AddSelected(root, selected);
        return selected;
    }

    private static void AddSelected(RestoreTreeNode node, List<RestoreSelection> selected)
    {
        if (node.IsChecked == true)
        {
            selected.Add(new RestoreSelection(node.SourceId, node.RelativePath, node.IsDirectory));
            return;
        }

        foreach (var child in node.Children)
            AddSelected(child, selected);
    }

    private void CancelRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_restoreCancellation is not null)
        {
            RestoreStatusText.Text = "Cancelling after the current file operation…";
            CancelRestoreButton.IsEnabled = false;
            _restoreCancellation.Cancel();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

public sealed class RestoreTreeNode : INotifyPropertyChanged
{
    private readonly Dictionary<string, RestoreTreeNode> _childIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool? _isChecked;

    public RestoreTreeNode(string name, string sourceId, string relativePath, bool isDirectory, RestoreTreeNode? parent)
    {
        Name = name;
        SourceId = sourceId;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        Parent = parent;
    }

    public string Name { get; }
    public string SourceId { get; }
    public string RelativePath { get; }
    public bool IsDirectory { get; }
    public RestoreTreeNode? Parent { get; }
    public ObservableCollection<RestoreTreeNode> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
                return;
            SetFromUser(value);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RestoreTreeNode GetOrAddChild(string name, string relativePath, bool isDirectory)
    {
        if (_childIndex.TryGetValue(name, out var existing))
        {
            if (existing.IsDirectory != isDirectory)
                throw new InvalidDataException($"A manifest path is both a file and a folder: {relativePath}");
            return existing;
        }

        var child = new RestoreTreeNode(name, SourceId, relativePath, isDirectory, this);
        _childIndex.Add(name, child);
        Children.Add(child);
        return child;
    }

    private void SetFromUser(bool? value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
        if (value.HasValue)
            foreach (var child in Children)
                child.SetFromParent(value.Value);
        Parent?.UpdateFromChildren();
    }

    private void SetFromParent(bool value)
    {
        if (_isChecked == value)
            return;
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
        foreach (var child in Children)
            child.SetFromParent(value);
    }

    private void UpdateFromChildren()
    {
        var states = Children.Select(child => child.IsChecked).Distinct().ToArray();
        var next = states.Length == 1 ? states[0] : null;
        if (_isChecked == next)
            return;
        _isChecked = next;
        OnPropertyChanged(nameof(IsChecked));
        Parent?.UpdateFromChildren();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
