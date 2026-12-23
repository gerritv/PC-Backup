using System.Windows;
using System.Windows.Controls;
using HomeFileBackup.Core;

namespace HomeFileBackup.Gui;

public sealed class RetentionPreviewWindow : Window
{
    private readonly DataGrid _grid;
    public IReadOnlyList<RetentionSetRow> SelectedSets => _grid.ItemsSource is IEnumerable<RetentionSetRow> rows
        ? rows.Where(row => row.IsSelected).ToArray() : [];

    public RetentionPreviewWindow(RepositoryRetentionPreview preview)
    {
        Title = "Choose backup sets to delete";
        Width = 900;
        Height = 520;
        MinWidth = 720;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var rows = preview.Sets.Select(set => new RetentionSetRow(set)).ToArray();
        _grid = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            IsReadOnly = false,
            Margin = new Thickness(0, 10, 0, 10),
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
        };
        _grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Delete", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.IsSelected)), Width = 65 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Created", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.Created)), IsReadOnly = true, Width = 160 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Retention", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.Retention)), IsReadOnly = true, Width = 100 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Runs", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.RunCount)), IsReadOnly = true, Width = 70 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Logical size", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.Size)), IsReadOnly = true, Width = 110 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Full run ID", Binding = new System.Windows.Data.Binding(nameof(RetentionSetRow.RunId)), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });

        var delete = new Button { Content = "Delete selected…", MinWidth = 120, Padding = new Thickness(12, 7, 12, 7), IsDefault = true };
        delete.Click += (_, _) => { _grid.CommitEdit(DataGridEditingUnit.Cell, true); _grid.CommitEdit(DataGridEditingUnit.Row, true); DialogResult = true; };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, Padding = new Thickness(12, 7, 12, 7), IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(delete);
        buttons.Children.Add(cancel);
        var layout = new DockPanel { Margin = new Thickness(16) };
        var description = new TextBlock
        {
            Text = $"Select Full sets to remove. The {preview.KeepFullSets} newest set(s) are marked retained by the current policy; you can still select one. Dependent runs will be removed with their Full set, while shared objects used by other runs are preserved.",
            TextWrapping = TextWrapping.Wrap
        };
        DockPanel.SetDock(description, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(description);
        layout.Children.Add(buttons);
        layout.Children.Add(_grid);
        Content = layout;
    }
}

public sealed class RetentionSetRow
{
    public string RunId { get; }
    public string Created { get; }
    public string Retention { get; }
    public int RunCount { get; }
    public string Size { get; }
    public bool IsSelected { get; set; }

    public RetentionSetRow(RetentionSetPreview set)
    {
        RunId = set.FullRunId;
        Created = set.CreatedUtc.ToLocalTime().ToString("g");
        Retention = set.WouldRetain ? "Retained" : "Old";
        RunCount = set.RunCount;
        Size = FormatBytes(set.LogicalFileBytes);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:N1} {units[unit]}";
    }
}
