using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HomeFileBackup.Gui;

public sealed class FolderNode : INotifyPropertyChanged
{
    private bool? _isChecked;

    public FolderNode(string name, string path, bool isSpecialRoot = false, bool isPlaceholder = false,
        bool isSelectable = true)
    {
        Name = name;
        Path = path;
        IsSpecialRoot = isSpecialRoot;
        IsPlaceholder = isPlaceholder;
        IsSelectable = isSelectable;
    }

    public string Name { get; }
    public string DisplayName => IsReparsePoint ? $"{Name} (link skipped)" : Name;
    public string Path { get; }
    public bool IsSpecialRoot { get; }
    public bool IsPlaceholder { get; }
    public bool IsSelectable { get; set; }
    public bool IsReparsePoint { get; set; }
    public bool ChildrenLoaded { get; set; }
    public ObservableCollection<FolderNode> Children { get; } = [];

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
