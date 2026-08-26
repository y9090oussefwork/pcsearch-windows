using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using PCSearch.App.ViewModels;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Face;
using PCSearch.App.Localization;

namespace PCSearch.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly OrganizerWindowFactory _organizerWindows;
    private readonly IFaceIndexingService _faces;
    private readonly IFolderPicker _folderPicker;
    private readonly ILogger<MainWindow> _logger;
    private readonly Dictionary<TextBlock, CancellationTokenSource> _pendingLiveAnnouncements = [];
    private readonly Dictionary<TextBlock, string> _lastLiveAnnouncements = [];

    public MainWindow(
        MainViewModel viewModel,
        OrganizerWindowFactory organizerWindows,
        IFaceIndexingService faces,
        IFolderPicker folderPicker,
        ILogger<MainWindow> logger)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _organizerWindows = organizerWindows;
        _faces = faces;
        _folderPicker = folderPicker;
        _logger = logger;
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeAsync().ConfigureAwait(true);
        SearchBox.Focus();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        foreach (CancellationTokenSource cancellation in _pendingLiveAnnouncements.Values)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }

        _pendingLiveAnnouncements.Clear();
        _viewModel.Dispose();
    }
    private void OnResultDoubleClick(object sender, MouseButtonEventArgs args) => _viewModel.OpenSelectedCommand.Execute(null);

    private async void OnSearchByImageClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog
        {
            Title = L("Search by image", "البحث بصورة"),
            Filter = L("Images", "الصور") + "|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (picker.ShowDialog(this) == true)
            await _viewModel.FindSimilarImagesAsync(picker.FileName).ConfigureAwait(true);
    }

    private async void OnFindPersonClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog
        {
            Title = L("Find a person from a photo", "البحث عن شخص من صورة"),
            Filter = L("Images", "الصور") + "|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (picker.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            IReadOnlyList<DetectedFaceEmbedding> detected = await _viewModel.DetectFacesAsync(picker.FileName).ConfigureAwait(true);
            FaceChoice? selected = ChooseFace(picker.FileName, detected.Select(static face =>
                new FaceChoice(null, face.Ordinal, face.Bounds, face.Confidence)).ToArray());
            if (selected is not null)
            {
                await _viewModel.FindPersonFromPhotoAsync(picker.FileName, selected.Ordinal).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            MessageBox.Show(this, L("No usable face was found in that image. Try a clear, front-facing photo.", "لم يتم العثور على وجه صالح في الصورة. جرّب صورة واضحة من الأمام."),
                L("Face not found", "لم يتم العثور على وجه"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void OnFindSelectedPersonClick(object sender, RoutedEventArgs args)
    {
        if (!_viewModel.FaceActionsAvailable || _viewModel.SelectedResult is not { } selectedResult)
        {
            return;
        }

        try
        {
            IReadOnlyList<StoredFaceEmbedding> stored = await _viewModel.GetFacesForSelectedFileAsync().ConfigureAwait(true);
            FaceChoice? selected = ChooseFace(selectedResult.FullPath, stored.Select(static face =>
                new FaceChoice(face.Id, face.Ordinal, face.Bounds, face.Confidence)).ToArray());
            if (selected?.FaceId is long faceId)
            {
                await _viewModel.FindPersonByFaceIdAsync(faceId).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            MessageBox.Show(this, L("That image has not produced a usable local face record yet. Let face indexing finish and try again.", "لم تُنتج هذه الصورة سجل وجه محليًا صالحًا بعد. انتظر انتهاء فهرسة الوجوه ثم حاول مرة أخرى."),
                L("Face not ready", "الوجه غير جاهز"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private FaceChoice? ChooseFace(string imagePath, FaceChoice[] choices)
    {
        if (choices.Length == 0)
        {
            MessageBox.Show(this, L("No usable face was found in that image. Try a clear, front-facing photo.", "لم يتم العثور على وجه صالح في الصورة. جرّب صورة واضحة من الأمام."),
                L("Face not found", "لم يتم العثور على وجه"), MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        if (choices.Length == 1)
        {
            return choices[0];
        }

        var chooser = new FaceSelectionWindow(imagePath, choices) { Owner = this };
        return chooser.ShowDialog() == true ? chooser.SelectedChoice : null;
    }

    private void OnPeopleClick(object sender, RoutedEventArgs args)
    {
        var window = new PeopleWindow(_faces) { Owner = this };
        window.ShowDialog();
    }

    private async void OnManageIndexLocationsClick(object sender, RoutedEventArgs args)
    {
        _logger.LogInformation(
            "Index-location management was requested; storage ready: {StorageReady}, editable: {CanEdit}",
            _viewModel.CanOpenIndexLocations,
            _viewModel.CanManageIndexLocations);
        if (!_viewModel.CanOpenIndexLocations)
        {
            return;
        }

        bool applying = false;
        try
        {
            IReadOnlyList<IndexLocationSummary> locations =
                await _viewModel.GetIndexLocationsAsync().ConfigureAwait(true);
            _logger.LogInformation("Opening index-location management with {LocationCount} locations", locations.Count);
            var window = new IndexLocationsWindow(
                locations,
                _folderPicker,
                _viewModel.CanManageIndexLocations) { Owner = this };
            _logger.LogInformation("Index-location management window was constructed with title {WindowTitle}", window.Title);
            bool? dialogResult = window.ShowDialog();
            _logger.LogInformation("Index-location management window closed with result {DialogResult}", dialogResult);
            if (dialogResult != true)
            {
                return;
            }

            applying = true;
            await _viewModel.ApplyIndexLocationsAsync(window.SelectedPaths).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Index-location management failed while {Operation}", applying ? "applying changes" : "loading locations");
            MessageBox.Show(
                this,
                LocalizationManager.Text(applying ? "Locations.ApplyFailed" : "Locations.LoadFailed"),
                LocalizationManager.Text(applying ? "Locations.ApplyFailedTitle" : "Locations.LoadFailedTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnImageDragOver(object sender, DragEventArgs args)
    {
        args.Effects = _viewModel.IsVisualEnabled
            && args.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths
            && IsSupportedImagePath(paths[0])
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        args.Handled = true;
    }

    private async void OnImageDrop(object sender, DragEventArgs args)
    {
        if (_viewModel.IsVisualEnabled
            && args.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths
            && IsSupportedImagePath(paths[0]))
            await _viewModel.FindSimilarImagesAsync(paths[0]).ConfigureAwait(true);
        args.Handled = true;
    }

    private async Task SearchClipboardImageAsync()
    {
        if (!_viewModel.IsVisualEnabled) return;
        BitmapSource? bitmap = Clipboard.GetImage();
        if (bitmap is null) return;
        string directory = Path.Combine(Path.GetTempPath(), "PCSearch", "ImageQueries");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using (FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                encoder.Save(stream);
            await _viewModel.FindSimilarImagesAsync(path).ConfigureAwait(true);
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsSupportedImagePath(string path) =>
        new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" }
            .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string L(string english, string arabic) =>
        LocalizationManager.IsRightToLeft ? arabic : english;

    private void OnOrganizerClick(object sender, RoutedEventArgs args)
    {
        if (!_viewModel.OrganizerAvailable || string.IsNullOrWhiteSpace(_viewModel.RootPath))
        {
            return;
        }

        OrganizerWindow window = _organizerWindows.Create(_viewModel.RootPath);
        window.Owner = this;
        window.ShowDialog();
    }

    private async void OnLiveRegionTargetUpdated(object sender, DataTransferEventArgs args)
    {
        if (sender is not TextBlock textBlock || !IsLoaded)
        {
            return;
        }

        string candidate = textBlock.Text.Trim();
        if (candidate.Length == 0
            || (_lastLiveAnnouncements.TryGetValue(textBlock, out string? announced)
                && string.Equals(announced, candidate, StringComparison.Ordinal)))
        {
            return;
        }

        if (_pendingLiveAnnouncements.Remove(textBlock, out CancellationTokenSource? previous))
        {
            previous.Cancel();
            previous.Dispose();
        }

        var cancellation = new CancellationTokenSource();
        _pendingLiveAnnouncements[textBlock] = cancellation;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_pendingLiveAnnouncements.Remove(textBlock, out CancellationTokenSource? current)
            || !ReferenceEquals(current, cancellation))
        {
            cancellation.Dispose();
            return;
        }

        cancellation.Dispose();
        string rendered = textBlock.Text.Trim();
        if (rendered.Length == 0
            || (_lastLiveAnnouncements.TryGetValue(textBlock, out announced)
                && string.Equals(announced, rendered, StringComparison.Ordinal)))
        {
            return;
        }

        _lastLiveAnnouncements[textBlock] = rendered;
        AutomationPeer? peer = UIElementAutomationPeer.FromElement(textBlock)
            ?? UIElementAutomationPeer.CreatePeerForElement(textBlock);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnResultsKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            _viewModel.OpenFolderCommand.Execute(null);
            args.Handled = true;
        }
        else if (args.Key == Key.Enter)
        {
            _viewModel.OpenSelectedCommand.Execute(null);
            args.Handled = true;
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_viewModel.IsVisualEnabled
            && e.Key == Key.V
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && Clipboard.ContainsImage())
        {
            _ = SearchClipboardImageAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.SearchText = string.Empty;
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter
                 && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                 && (SearchBox.IsKeyboardFocusWithin || ResultsList.IsKeyboardFocusWithin))
        {
            _viewModel.OpenFolderCommand.Execute(null);
            e.Handled = _viewModel.SelectedResult is not null;
        }
        else if (e.Key == Key.Enter && (SearchBox.IsKeyboardFocusWithin || ResultsList.IsKeyboardFocusWithin))
        {
            _viewModel.OpenSelectedCommand.Execute(null);
            e.Handled = _viewModel.SelectedResult is not null;
        }
        else if (e.Key == Key.Down && SearchBox.IsKeyboardFocusWithin && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            ResultsList.UpdateLayout();
            if (ResultsList.ItemContainerGenerator.ContainerFromIndex(ResultsList.SelectedIndex) is ListViewItem item)
            {
                item.Focus();
            }

            e.Handled = true;
        }
    }
}
