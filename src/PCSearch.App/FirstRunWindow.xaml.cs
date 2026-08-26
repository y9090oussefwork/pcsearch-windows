using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using Microsoft.Win32;
using PCSearch.App.Localization;
using PCSearch.Core.Models;

namespace PCSearch.App;

public sealed record FirstRunSelection(
    IReadOnlyList<string> IndexRoots,
    string BaseDirectory,
    PerformanceProfile Profile,
    string Language)
{
    public string IndexRoot => IndexRoots[0];
}

public partial class FirstRunWindow : Window, INotifyPropertyChanged
{
    private readonly PerformanceProfile _recommendedProfile;
    private ProfileChoice _selectedProfileChoice = null!;
    private LanguageOption _selectedLanguageOption = null!;
    private string _hardwareSummary = string.Empty;

    public FirstRunWindow(string defaultBaseDirectory, PerformancePolicy recommendation, string? suggestedIndexRoot = null)
    {
        _recommendedProfile = recommendation.Profile;
        LanguageOptions = LocalizationManager.Languages;
        _selectedLanguageOption = LanguageOptions.Single(option => option.Code == LocalizationManager.CurrentLanguage);
        BuildLocationChoices(suggestedIndexRoot);
        RebuildLocalizedContent();
        InitializeComponent();
        DataLocationTextBox.Text = Path.GetFullPath(defaultBaseDirectory);
        DataContext = this;
        ApplyWindowDirection();
        UpdateStartState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<LocationChoice> LocationChoices { get; } = [];
    public ObservableCollection<ProfileChoice> ProfileChoices { get; } = [];
    public IReadOnlyList<LanguageOption> LanguageOptions { get; }

    public ProfileChoice SelectedProfileChoice
    {
        get => _selectedProfileChoice;
        set
        {
            _selectedProfileChoice = value;
            OnPropertyChanged();
        }
    }

    public LanguageOption SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            _selectedLanguageOption = value;
            OnPropertyChanged();
        }
    }

    public string HardwareSummary
    {
        get => _hardwareSummary;
        private set
        {
            _hardwareSummary = value;
            OnPropertyChanged();
        }
    }

    public FirstRunSelection? Selection { get; private set; }

    private void BuildLocationChoices(string? suggestedIndexRoot)
    {
        string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? string.Empty;
        foreach (DriveInfo drive in DriveInfo.GetDrives()
                     .Where(static drive => drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
                     .OrderBy(static drive => drive.Name, StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.GetFullPath(drive.Name);
            bool isSystem = string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                Path.TrimEndingDirectorySeparator(systemRoot),
                StringComparison.OrdinalIgnoreCase);
            var choice = new LocationChoice(
                path,
                drive.VolumeLabel,
                drive.DriveType,
                drive.AvailableFreeSpace,
                drive.TotalSize,
                drive.DriveFormat,
                isSystem,
                isCustom: false)
            {
                IsSelected = !string.IsNullOrWhiteSpace(suggestedIndexRoot)
                    && PathsEqual(path, suggestedIndexRoot),
            };
            LocationChoices.Add(choice);
        }

        if (!string.IsNullOrWhiteSpace(suggestedIndexRoot)
            && Directory.Exists(suggestedIndexRoot)
            && !LocationChoices.Any(choice => PathsEqual(choice.Path, suggestedIndexRoot)))
        {
            LocationChoices.Add(LocationChoice.CreateCustom(Path.GetFullPath(suggestedIndexRoot), selected: true));
        }
    }

    private void RebuildLocalizedContent()
    {
        PerformanceProfile selected = _selectedProfileChoice?.Profile ?? _recommendedProfile;
        ProfileChoices.Clear();
        ProfileChoices.Add(new ProfileChoice(
            PerformanceProfile.Eco,
            LocalizationManager.Text("Profile.Eco"),
            LocalizationManager.Text("Profile.EcoDetail")));
        ProfileChoices.Add(new ProfileChoice(
            PerformanceProfile.Balanced,
            LocalizationManager.Text("Profile.Balanced"),
            LocalizationManager.Text("Profile.BalancedDetail")));
        ProfileChoices.Add(new ProfileChoice(
            PerformanceProfile.Performance,
            LocalizationManager.Text("Profile.Performance"),
            LocalizationManager.Text("Profile.PerformanceDetail")));
        SelectedProfileChoice = ProfileChoices.Single(choice => choice.Profile == selected);

        foreach (LocationChoice choice in LocationChoices)
        {
            choice.RefreshLocalizedText();
        }

        double memoryGiB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024d / 1024d / 1024d;
        string recommendation = LocalizationManager.Text(_recommendedProfile switch
        {
            PerformanceProfile.Eco => "Profile.Eco",
            PerformanceProfile.Performance => "Profile.Performance",
            _ => "Profile.Balanced",
        });
        HardwareSummary = LocalizationManager.Format(
            "FirstRun.HardwareSummary",
            Environment.ProcessorCount,
            memoryGiB,
            recommendation);
    }

    private void OnChooseIndexRoot(object sender, RoutedEventArgs e)
    {
        string? selected = PickFolder(LocalizationManager.Text("FirstRun.PickIndexFolder"), null);
        if (selected is null)
        {
            return;
        }

        LocationChoice? existing = LocationChoices.FirstOrDefault(choice => PathsEqual(choice.Path, selected));
        if (existing is null)
        {
            existing = LocationChoice.CreateCustom(Path.GetFullPath(selected), selected: true);
            LocationChoices.Add(existing);
        }
        else
        {
            existing.IsSelected = true;
        }

        ValidationText.Text = string.Empty;
        UpdateStartState();
    }

    private void OnChooseDataLocation(object sender, RoutedEventArgs e)
    {
        string? selected = PickFolder(LocalizationManager.Text("FirstRun.PickDataFolder"), DataLocationTextBox.Text);
        if (selected is not null)
        {
            DataLocationTextBox.Text = Path.Combine(selected, "PCSearch");
            ValidationText.Text = string.Empty;
        }
    }

    private void OnLocationSelectionChanged(object sender, RoutedEventArgs e)
    {
        ValidationText.Text = string.Empty;
        UpdateStartState();
    }

    private void OnLanguageChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsInitialized || SelectedLanguageOption is null)
        {
            return;
        }

        LocalizationManager.ApplyLanguage(SelectedLanguageOption.Code);
        RebuildLocalizedContent();
        ApplyWindowDirection();
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        string[] selectedRoots = LocationChoices
            .Where(static choice => choice.IsSelected)
            .Select(static choice => Path.GetFullPath(choice.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selectedRoots.Length == 0)
        {
            ValidationText.Text = LocalizationManager.Text("FirstRun.SelectOne");
            return;
        }

        if (selectedRoots.Any(path => !Directory.Exists(path)))
        {
            ValidationText.Text = LocalizationManager.Text("FirstRun.LocationUnavailable");
            return;
        }

        try
        {
            string dataLocation = Path.GetFullPath(DataLocationTextBox.Text);
            Directory.CreateDirectory(dataLocation);
            Selection = new FirstRunSelection(
                selectedRoots,
                dataLocation,
                SelectedProfileChoice.Profile,
                SelectedLanguageOption.Code);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ValidationText.Text = LocalizationManager.Text("FirstRun.DataUnavailable");
        }
    }

    private void UpdateStartState()
    {
        if (StartButton is not null)
        {
            StartButton.IsEnabled = LocationChoices.Any(static choice => choice.IsSelected);
        }
    }

    private void ApplyWindowDirection() =>
        FlowDirection = LocalizationManager.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    private static string? PickFolder(string title, string? initialDirectory)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public sealed record ProfileChoice(PerformanceProfile Profile, string Name, string Detail);

    public sealed class LocationChoice : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _displayName = string.Empty;
        private string _detail = string.Empty;
        private string _note = string.Empty;

        public LocationChoice(
            string path,
            string label,
            DriveType driveType,
            long freeBytes,
            long totalBytes,
            string fileSystem,
            bool isSystem,
            bool isCustom)
        {
            Path = path;
            Label = label;
            DriveType = driveType;
            FreeBytes = freeBytes;
            TotalBytes = totalBytes;
            FileSystem = fileSystem;
            IsSystem = isSystem;
            IsCustom = isCustom;
            RefreshLocalizedText();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Path { get; }
        public string Label { get; }
        public DriveType DriveType { get; }
        public long FreeBytes { get; }
        public long TotalBytes { get; }
        public string FileSystem { get; }
        public bool IsSystem { get; }
        public bool IsCustom { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public string DisplayName
        {
            get => _displayName;
            private set { _displayName = value; OnPropertyChanged(); }
        }

        public string Detail
        {
            get => _detail;
            private set { _detail = value; OnPropertyChanged(); }
        }

        public string Note
        {
            get => _note;
            private set { _note = value; OnPropertyChanged(); }
        }

        public static LocationChoice CreateCustom(string path, bool selected)
        {
            var choice = new LocationChoice(path, string.Empty, DriveType.Unknown, 0, 0, string.Empty, false, true)
            {
                IsSelected = selected,
            };
            return choice;
        }

        public void RefreshLocalizedText()
        {
            if (IsCustom)
            {
                DisplayName = System.IO.Path.GetFileName(Path.TrimEnd('\\')) is string name && name.Length > 0 ? name : Path;
                Detail = LocalizationManager.Text("FirstRun.CustomFolder");
                Note = string.Empty;
                return;
            }

            string driveName = Path.TrimEnd('\\');
            DisplayName = string.IsNullOrWhiteSpace(Label) ? driveName : $"{driveName}  ·  {Label}";
            string kind = LocalizationManager.Text(DriveType == DriveType.Removable
                ? "FirstRun.RemovableDrive"
                : "FirstRun.FixedDrive");
            Detail = LocalizationManager.Format(
                "FirstRun.FreeSpace",
                FormatBytes(FreeBytes),
                FormatBytes(TotalBytes),
                string.IsNullOrWhiteSpace(FileSystem) ? kind : $"{kind} · {FileSystem}");
            Note = IsSystem ? LocalizationManager.Text("FirstRun.SystemDrive") : string.Empty;
        }

        private static string FormatBytes(long bytes)
        {
            double gibibytes = bytes / 1024d / 1024d / 1024d;
            if (gibibytes >= 1024d)
            {
                return string.Format(CultureInfo.CurrentCulture, "{0:N1} TB", gibibytes / 1024d);
            }

            return string.Format(CultureInfo.CurrentCulture, "{0:N0} GB", gibibytes);
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
