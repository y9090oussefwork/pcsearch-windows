using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using PCSearch.App.Localization;
using PCSearch.App.ViewModels;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.App;

public partial class IndexLocationsWindow : Window, INotifyPropertyChanged
{
    private readonly IFolderPicker _folderPicker;
    private readonly HashSet<string> _initialPaths;
    private IndexLocationRow? _selectedLocation;
    private string _statusText;

    public IndexLocationsWindow(
        IReadOnlyList<IndexLocationSummary> locations,
        IFolderPicker folderPicker,
        bool canEdit)
    {
        InitializeComponent();
        _folderPicker = folderPicker;
        foreach (IndexLocationSummary location in locations)
        {
            Locations.Add(new IndexLocationRow(location.Path, location.ItemCount, location.IsAvailable));
        }

        _initialPaths = Locations.Select(static location => location.NormalizedPath)
            .ToHashSet(StringComparer.Ordinal);
        CanEdit = canEdit;
        _statusText = LocalizationManager.Text(
            canEdit ? "Locations.StatusReady" : "Locations.ReadOnlyStatus");
        DataContext = this;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<IndexLocationRow> Locations { get; } = [];
    public IReadOnlyList<string> SelectedPaths => Locations.Select(static location => location.Path).ToArray();
    public bool CanEdit { get; }

    public IndexLocationRow? SelectedLocation
    {
        get => _selectedLocation;
        set
        {
            if (ReferenceEquals(_selectedLocation, value))
            {
                return;
            }

            _selectedLocation = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRemove));
        }
    }

    public bool CanRemove => CanEdit && SelectedLocation is not null;

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = value;
            OnPropertyChanged();
        }
    }

    public string SummaryText => LocalizationManager.Format(
        "Locations.Summary",
        Locations.Count,
        Locations.Sum(static location => location.ItemCount));

    private void OnAddClick(object sender, RoutedEventArgs args)
    {
        if (!CanEdit)
        {
            return;
        }

        string? selected = _folderPicker.PickFolder(SelectedLocation?.Path ?? Locations.FirstOrDefault()?.Path);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        string normalizedPath = PathNormalizer.NormalizePath(fullPath);
        IndexLocationRow? existing = Locations.FirstOrDefault(location =>
            string.Equals(location.NormalizedPath, normalizedPath, StringComparison.Ordinal));
        if (existing is not null)
        {
            SelectedLocation = existing;
            StatusText = LocalizationManager.Text("Locations.AlreadyAdded");
            return;
        }

        IndexLocationRow? overlapping = Locations.FirstOrDefault(location =>
            PathNormalizer.IsSameOrDescendant(fullPath, location.Path)
            || PathNormalizer.IsSameOrDescendant(location.Path, fullPath));
        if (overlapping is not null)
        {
            MessageBox.Show(
                this,
                LocalizationManager.Format("Locations.OverlapMessage", overlapping.Path),
                LocalizationManager.Text("Locations.OverlapTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var added = new IndexLocationRow(fullPath, 0, Directory.Exists(fullPath));
        Locations.Add(added);
        SelectedLocation = added;
        StatusText = LocalizationManager.Text("Locations.Added");
        NotifyCollectionChanged();
    }

    private void OnRemoveClick(object sender, RoutedEventArgs args)
    {
        if (!CanEdit || SelectedLocation is not { } selected)
        {
            return;
        }

        Locations.Remove(selected);
        SelectedLocation = Locations.FirstOrDefault();
        StatusText = LocalizationManager.Text("Locations.RemovePending");
        NotifyCollectionChanged();
    }

    private void OnApplyClick(object sender, RoutedEventArgs args)
    {
        if (!CanEdit)
        {
            return;
        }

        HashSet<string> current = Locations.Select(static location => location.NormalizedPath)
            .ToHashSet(StringComparer.Ordinal);
        int removedCount = _initialPaths.Count(path => !current.Contains(path));
        if (removedCount > 0
            && MessageBox.Show(
                this,
                LocalizationManager.Format("Locations.ConfirmRemove", removedCount),
                LocalizationManager.Text("Locations.ConfirmTitle"),
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs args) => DialogResult = false;

    private void NotifyCollectionChanged()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(CanRemove));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class IndexLocationRow
{
    public IndexLocationRow(string path, long itemCount, bool isAvailable)
    {
        Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        NormalizedPath = PathNormalizer.NormalizePath(Path);
        ItemCount = itemCount;
        IsAvailable = isAvailable;
        string? root = System.IO.Path.GetPathRoot(Path);
        bool isPartition = !string.IsNullOrWhiteSpace(root)
            && string.Equals(NormalizedPath, PathNormalizer.NormalizePath(root), StringComparison.Ordinal);
        DisplayName = GetDisplayName(Path, root, isPartition);
        TypeText = LocalizationManager.Text(isPartition ? "Locations.Partition" : "Locations.Folder");
        AvailabilityText = LocalizationManager.Text(isAvailable ? "Locations.Available" : "Locations.Offline");
        ItemCountText = itemCount.ToString("N0", CultureInfo.CurrentCulture);
    }

    public string Path { get; }
    public string NormalizedPath { get; }
    public string DisplayName { get; }
    public string TypeText { get; }
    public string AvailabilityText { get; }
    public string ItemCountText { get; }
    public long ItemCount { get; }
    public bool IsAvailable { get; }

    private static string GetDisplayName(string path, string? root, bool isPartition)
    {
        if (!isPartition)
        {
            return new DirectoryInfo(path).Name is { Length: > 0 } name ? name : path;
        }

        try
        {
            string label = new DriveInfo(root!).VolumeLabel;
            return label.Length > 0 ? $"{label} ({root})" : root!;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return root!;
        }
    }
}
