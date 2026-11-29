using System.Collections.ObjectModel;
using System.IO;
using System.IO.Enumeration;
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

public sealed record SourceRow(SourceDefinition Source, string Name, string Path, string ExclusionSummary);
