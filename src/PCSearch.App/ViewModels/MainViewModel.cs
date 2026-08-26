using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Content;
using PCSearch.Duplicates;
using PCSearch.Face;
using PCSearch.Media;
using PCSearch.Ocr;
using PCSearch.Semantic;
using PCSearch.Visual;
using PCSearch.App.Localization;

namespace PCSearch.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IIndexCoordinator _coordinator;
    private readonly IFolderPicker _folderPicker;
    private readonly IFileLauncher _fileLauncher;
    private readonly AppOptions _options;
    private readonly ILogger<MainViewModel> _logger;
    private readonly IContentIndexingService _contentIndexing;
    private readonly IOcrIndexingService _ocrIndexing;
    private readonly ISemanticIndexingService _semanticIndexing;
    private readonly IVisualIndexingService _visualIndexing;
    private readonly IFaceIndexingService _faceIndexing;
    private readonly IMediaIndexingService _mediaIndexing;
    private readonly IDuplicateHashingService _duplicateHashing;
    private readonly IIndexStore _store;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly TaskCompletionSource<bool> _storageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _indexCancellation;
    private CancellationTokenSource? _derivedRefreshCancellation;
    private string _searchText = string.Empty;
    private string? _rootPath;
    private string[] _rootPaths = [];
    private readonly IReadOnlyList<LanguageOption> _languageOptions = LocalizationManager.Languages;
    private string _statusText = LocalizationManager.Text("Main.Preparing");
    private IndexStatusTone _statusTone = IndexStatusTone.Idle;
    private SearchResult? _selectedResult;
    private bool _isIndexing;
    private bool _isStorageReady;
    private bool _initialized;
    private bool _disposed;
    private bool _isOcrEnabled = true;
    private string _ocrStatusText = LocalizationManager.Text("Status.OcrReady");
    private bool _isVisualEnabled = true;
    private string _visualStatusText = LocalizationManager.Text("Status.VisualReady");
    private bool _isFaceEnabled;
    private string _faceStatusText = LocalizationManager.Text("Status.FacesOff");
    private bool _isMediaEnabled;
    private bool _isImageQuery;
    private string _mediaStatusText = LocalizationManager.Text("Status.MediaOff");
    private SearchUiState _uiState = SearchUiState.NoRoot;
    private SmartCollectionOption? _selectedCollection;
    private bool _isBusyProgressVisible = true;
    private bool _isBusyProgressIndeterminate = true;
    private double _busyProgressValue;
    private bool _isIndexPaused;
    private bool _isIndexMaintenanceBusy;
    private string _indexProgressDetail = LocalizationManager.Text("Main.IndexProgressPreparing");
    private LanguageOption _selectedLanguage;

    public MainViewModel(
        IIndexCoordinator coordinator,
        IFolderPicker folderPicker,
        IFileLauncher fileLauncher,
        AppOptions options,
        IContentIndexingService contentIndexing,
        IOcrIndexingService ocrIndexing,
        ISemanticIndexingService semanticIndexing,
        IVisualIndexingService visualIndexing,
        IFaceIndexingService faceIndexing,
        IMediaIndexingService mediaIndexing,
        IDuplicateHashingService duplicateHashing,
        IIndexStore store,
        ILogger<MainViewModel> logger)
    {
        _coordinator = coordinator;
        _folderPicker = folderPicker;
        _fileLauncher = fileLauncher;
        _options = options;
        _contentIndexing = contentIndexing;
        _ocrIndexing = ocrIndexing;
        _semanticIndexing = semanticIndexing;
        _visualIndexing = visualIndexing;
        _faceIndexing = faceIndexing;
        _mediaIndexing = mediaIndexing;
        _duplicateHashing = duplicateHashing;
        _store = store;
        _logger = logger;
        _rootPaths = options.InitialIndexRoots?.Where(Directory.Exists).ToArray()
            ?? (string.IsNullOrWhiteSpace(options.InitialIndexRoot) ? [] : [options.InitialIndexRoot]);
        _rootPath = _rootPaths.Length == 0 ? null : _rootPaths[0];
        _selectedLanguage = LocalizationManager.Languages.Single(option => option.Code == LocalizationManager.CurrentLanguage);
        _coordinator.StatusChanged += OnStatusChanged;
        _coordinator.InitializationProgressChanged += OnInitializationProgressChanged;
        _contentIndexing.ContentChanged += OnContentChanged;
        _ocrIndexing.OcrChanged += OnOcrChanged;
        _ocrIndexing.StatusChanged += OnOcrStatusChanged;
        _semanticIndexing.SemanticChanged += OnSemanticChanged;
        _visualIndexing.VisualChanged += OnVisualChanged;
        _visualIndexing.StatusChanged += OnVisualStatusChanged;
        _faceIndexing.FacesChanged += OnFacesChanged;
        _faceIndexing.StatusChanged += OnFaceStatusChanged;
        _mediaIndexing.MediaChanged += OnMediaChanged;
        _mediaIndexing.StatusChanged += OnMediaStatusChanged;
        _duplicateHashing.DuplicatesChanged += OnDuplicatesChanged;
        _isOcrEnabled = _ocrIndexing.IsEnabled;
        _ocrStatusText = FormatOcrStatus(_ocrIndexing.Status);
        _isVisualEnabled = _visualIndexing.IsEnabled;
        _visualStatusText = FormatVisualStatus(_visualIndexing.Status);
        _isFaceEnabled = IsFaceScopeEnabled(_faceIndexing.Settings);
        _faceStatusText = FormatFaceStatus(_faceIndexing.Status);
        _isMediaEnabled = _mediaIndexing.IsEnabled;
        _mediaStatusText = FormatMediaStatus(_mediaIndexing.Status);
        ChooseFolderCommand = new AsyncRelayCommand(ChooseFolderAsync, () => !IsIndexing && !IsIndexPaused);
        ReindexCommand = new AsyncRelayCommand(ReindexAsync, () => !IsIndexing && !IsIndexPaused && Directory.Exists(RootPath));
        PauseIndexCommand = new RelayCommand(PauseIndexing, () => IsIndexing);
        ResumeIndexCommand = new AsyncRelayCommand(ResumeIndexingAsync, () => IsIndexPaused && _rootPaths.Any(Directory.Exists));
        OpenSelectedCommand = new RelayCommand(OpenSelected, () => SelectedResult is not null);
        OpenFolderCommand = new RelayCommand(OpenContainingFolder, () => SelectedResult is not null);
        FindSimilarSelectedCommand = new AsyncRelayCommand(FindSimilarSelectedAsync, CanFindSimilarSelected);
        foreach (SmartCollectionKind kind in Enum.GetValues<SmartCollectionKind>())
        {
            Collections.Add(new SmartCollectionOption(kind));
        }

        _selectedCollection = Collections[0];
    }

    public ObservableCollection<SearchResult> Results { get; } = [];
    public ObservableCollection<SmartCollectionOption> Collections { get; } = [];
    public IReadOnlyList<LanguageOption> LanguageOptions => _languageOptions;
    public AsyncRelayCommand ChooseFolderCommand { get; }
    public AsyncRelayCommand ReindexCommand { get; }
    public RelayCommand PauseIndexCommand { get; }
    public AsyncRelayCommand ResumeIndexCommand { get; }
    public RelayCommand OpenSelectedCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public AsyncRelayCommand FindSimilarSelectedCommand { get; }
    internal Task<bool> StorageReady => _storageReady.Task;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _isImageQuery = false;
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyDetail));
                QueueSearch();
            }
        }
    }

    public SmartCollectionOption? SelectedCollection
    {
        get => _selectedCollection;
        set
        {
            if (SetProperty(ref _selectedCollection, value))
            {
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyDetail));
                OnPropertyChanged(nameof(ResultCountText));
                QueueSearch();
            }
        }
    }

    public string? RootPath
    {
        get => _rootPath;
        private set
        {
            if (SetProperty(ref _rootPath, value))
            {
                OnPropertyChanged(nameof(RootCaption));
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyDetail));
                OnPropertyChanged(nameof(OrganizerAvailable));
                OnPropertyChanged(nameof(FaceActionsAvailable));
                ReindexCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string RootCaption => string.IsNullOrEmpty(RootPath)
        ? LocalizationManager.Text("Main.NoLocation")
        : _rootPaths.Length > 1
            ? LocalizationManager.Format("Main.SelectedLocations", _rootPaths.Length)
            : LocalizationManager.Format("Main.SelectedLocation", RootPath);

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public IndexStatusTone StatusTone { get => _statusTone; private set => SetProperty(ref _statusTone, value); }
    public bool IsStorageReady
    {
        get => _isStorageReady;
        private set
        {
            if (SetProperty(ref _isStorageReady, value))
            {
                OnPropertyChanged(nameof(CanOpenIndexLocations));
                OnPropertyChanged(nameof(CanManageIndexLocations));
            }
        }
    }
    public bool IsBusyProgressVisible { get => _isBusyProgressVisible; private set => SetProperty(ref _isBusyProgressVisible, value); }
    public bool IsBusyProgressIndeterminate { get => _isBusyProgressIndeterminate; private set => SetProperty(ref _isBusyProgressIndeterminate, value); }
    public double BusyProgressValue { get => _busyProgressValue; private set => SetProperty(ref _busyProgressValue, value); }
    public string IndexProgressDetail { get => _indexProgressDetail; private set => SetProperty(ref _indexProgressDetail, value); }

    public bool IsIndexPaused
    {
        get => _isIndexPaused;
        private set
        {
            if (SetProperty(ref _isIndexPaused, value))
            {
                ChooseFolderCommand.RaiseCanExecuteChanged();
                ReindexCommand.RaiseCanExecuteChanged();
                PauseIndexCommand.RaiseCanExecuteChanged();
                ResumeIndexCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(OrganizerAvailable));
            }
        }
    }

    public LanguageOption SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (value is null || !SetProperty(ref _selectedLanguage, value))
            {
                return;
            }

            LocalizationManager.ApplyLanguage(value.Code);
            try
            {
                _options.SaveLanguage(value.Code);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The interface language preference could not be saved");
            }
            RefreshLocalizedText();
        }
    }

    public bool IsOcrEnabled
    {
        get => _isOcrEnabled;
        set
        {
            if (SetProperty(ref _isOcrEnabled, value))
            {
                _ = PersistOcrSettingAsync(value);
            }
        }
    }

    public string OcrStatusText { get => _ocrStatusText; private set => SetProperty(ref _ocrStatusText, value); }

    public bool IsVisualEnabled
    {
        get => _isVisualEnabled;
        set
        {
            if (SetProperty(ref _isVisualEnabled, value))
            {
                _ = PersistVisualSettingAsync(value);
                FindSimilarSelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string VisualStatusText { get => _visualStatusText; private set => SetProperty(ref _visualStatusText, value); }

    public bool IsFaceEnabled
    {
        get => _isFaceEnabled;
        set
        {
            if (SetProperty(ref _isFaceEnabled, value))
            {
                OnPropertyChanged(nameof(FaceActionsAvailable));
                _ = PersistFaceSettingAsync(value);
            }
        }
    }

    public string FaceStatusText { get => _faceStatusText; private set => SetProperty(ref _faceStatusText, value); }
    public bool FaceActionsAvailable => IsFaceEnabled && !string.IsNullOrWhiteSpace(RootPath) && Directory.Exists(RootPath);

    public bool IsMediaEnabled
    {
        get => _isMediaEnabled;
        set
        {
            if (SetProperty(ref _isMediaEnabled, value))
            {
                _ = PersistMediaSettingAsync(value);
            }
        }
    }

    public string MediaStatusText { get => _mediaStatusText; private set => SetProperty(ref _mediaStatusText, value); }
    public IReadOnlyList<string> IndexLocationPaths => _rootPaths;
    public bool CanOpenIndexLocations => IsStorageReady;
    public bool CanManageIndexLocations => IsStorageReady && !IsIndexing && !_isIndexMaintenanceBusy;

    public SearchUiState UiState
    {
        get => _uiState;
        private set
        {
            if (SetProperty(ref _uiState, value))
            {
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyDetail));
            }
        }
    }

    public bool IsIndexing
    {
        get => _isIndexing;
        private set
        {
            if (SetProperty(ref _isIndexing, value))
            {
                ChooseFolderCommand.RaiseCanExecuteChanged();
                ReindexCommand.RaiseCanExecuteChanged();
                PauseIndexCommand.RaiseCanExecuteChanged();
                ResumeIndexCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(OrganizerAvailable));
                OnPropertyChanged(nameof(FaceActionsAvailable));
                OnPropertyChanged(nameof(CanManageIndexLocations));
                RefreshDerivedStatusTexts();
            }
        }
    }

    public SearchResult? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (SetProperty(ref _selectedResult, value))
            {
                OpenSelectedCommand.RaiseCanExecuteChanged();
                OpenFolderCommand.RaiseCanExecuteChanged();
                FindSimilarSelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string EmptyTitle => UiState switch
    {
        SearchUiState.NoRoot => LocalizationManager.Text("Main.NoRootTitle"),
        SearchUiState.Indexing => LocalizationManager.Text("Main.IndexingTitle"),
        SearchUiState.NoMatches when SelectedCollection?.Kind == SmartCollectionKind.Duplicates => LocalizationManager.Text("Main.NoDuplicates"),
        SearchUiState.NoMatches when SelectedCollection?.Kind != SmartCollectionKind.AllFiles => LocalizationManager.Format("Main.NoCollectionFiles", SelectedCollection?.DisplayName),
        SearchUiState.NoMatches => LocalizationManager.Text("Main.NoMatchesTitle"),
        SearchUiState.Error => LocalizationManager.Text("Main.ErrorTitle"),
        _ => LocalizationManager.Text("Main.ReadyTitle"),
    };

    public string EmptyDetail => UiState switch
    {
        SearchUiState.NoRoot => LocalizationManager.Text("Main.NoRootDetail"),
        SearchUiState.Indexing => LocalizationManager.Text("Main.IndexingDetail"),
        SearchUiState.NoMatches when SelectedCollection?.Kind == SmartCollectionKind.Duplicates => LocalizationManager.Text("Main.NoDuplicatesDetail"),
        SearchUiState.NoMatches when SelectedCollection?.Kind != SmartCollectionKind.AllFiles => LocalizationManager.Text("Main.CollectionUpdates"),
        SearchUiState.NoMatches => LocalizationManager.Text("Main.NoMatchesDetail"),
        SearchUiState.Error => LocalizationManager.Text("Main.ErrorDetail"),
        _ => LocalizationManager.Text("Main.ReadyDetail"),
    };

    public string ResultCountText => !_isImageQuery && string.IsNullOrWhiteSpace(SearchText)
        && SelectedCollection?.Kind == SmartCollectionKind.AllFiles
        ? string.Empty
        : Results.Count == 1
            ? LocalizationManager.Text("Main.OneResult")
            : LocalizationManager.Format("Main.Results", Results.Count);

    public bool OrganizerAvailable => !IsIndexing
        && !IsIndexPaused
        && !string.IsNullOrWhiteSpace(RootPath)
        && Directory.Exists(RootPath);

    public async Task<IReadOnlyList<DetectedFaceEmbedding>> DetectFacesAsync(string imagePath)
    {
        _faceIndexing.DeferForInteractiveSearch();
        return await _faceIndexing.DetectReferenceFacesAsync(imagePath).ConfigureAwait(true);
    }

    public async Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForSelectedFileAsync()
    {
        if (SelectedResult is not { IsDirectory: false } selected || !IsSupportedImage(selected.FullPath))
        {
            return [];
        }

        _faceIndexing.DeferForInteractiveSearch();
        return await _faceIndexing.GetFacesForFileAsync(selected.Id).ConfigureAwait(true);
    }

    public Task FindPersonFromPhotoAsync(string imagePath, int faceOrdinal) =>
        ShowFaceMatchesAsync(
            token => _faceIndexing.SearchByPhotoAsync(imagePath, faceOrdinal, cancellationToken: token),
            Path.GetFileName(imagePath));

    public Task FindPersonByFaceIdAsync(long faceId) =>
        ShowFaceMatchesAsync(
            token => _faceIndexing.SearchByFaceIdAsync(faceId, cancellationToken: token),
            SelectedResult?.Name ?? "the selected face");

    public async Task FindSimilarImagesAsync(string imagePath)
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        StatusTone = IndexStatusTone.Busy;
        StatusText = LocalizationManager.Format("Main.FindingSimilar", Path.GetFileName(imagePath));
        try
        {
            IReadOnlyList<SearchResult> matches = await _visualIndexing
                .SearchByImageAsync(imagePath, cancellationToken: _searchCancellation.Token)
                .ConfigureAwait(true);
            _isImageQuery = true;
            ApplySearchResults(matches);
            StatusTone = IndexStatusTone.Ready;
            StatusText = matches.Count == 0
                ? LocalizationManager.Text("Main.NoSimilar")
                : LocalizationManager.Text("Main.VisualMatches");
            OnPropertyChanged(nameof(ResultCountText));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Image similarity search failed");
            ClearStaleResults();
            StatusTone = IndexStatusTone.Error;
            StatusText = LocalizationManager.Text("Main.ImageSearchError");
            UiState = SearchUiState.Error;
        }
    }

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        IsIndexing = true;
        UiState = SearchUiState.Indexing;
        StatusTone = IndexStatusTone.Busy;
        IsBusyProgressVisible = true;
        IsBusyProgressIndeterminate = true;
        StatusText = LocalizationManager.Text("Main.Preparing");
        try
        {
            await _coordinator.InitializeAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
            IsStorageReady = true;
            _storageReady.TrySetResult(true);
            await RefreshCollectionsAsync().ConfigureAwait(true);
            IReadOnlyList<string> initialRoots = _rootPaths.Length > 0
                ? _rootPaths
                : await Task.Run(
                () => _coordinator.GetSavedRootPathsAsync(_lifetimeCancellation.Token),
                _lifetimeCancellation.Token).ConfigureAwait(true);
            SetRootPaths(initialRoots);
            string[] availableRoots = initialRoots.Where(Directory.Exists).ToArray();
            if (availableRoots.Length > 0)
            {
                if (_coordinator.Status.SynchronizationState == VolumeIndexState.Paused)
                {
                    IsIndexPaused = true;
                    IsIndexing = false;
                    UiState = SearchUiState.Ready;
                    StatusTone = IndexStatusTone.Idle;
                    StatusText = LocalizationManager.Text("Main.IndexPaused");
                    IndexProgressDetail = LocalizationManager.Text("Main.IndexPausedDetail");
                    IsBusyProgressVisible = true;
                    IsBusyProgressIndeterminate = false;
                }
                else
                {
                    await IndexFoldersAsync(availableRoots).ConfigureAwait(true);
                }
            }
            else if (initialRoots.Count > 0)
            {
                StatusText = LocalizationManager.Text("Main.OfflineLocation");
                StatusTone = IndexStatusTone.Idle;
                UiState = SearchUiState.Ready;
                IsBusyProgressVisible = false;
            }
            else
            {
                StatusText = LocalizationManager.Text("Main.ReadyChoose");
                StatusTone = IndexStatusTone.Idle;
                UiState = SearchUiState.NoRoot;
                IsBusyProgressVisible = false;
            }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            _storageReady.TrySetResult(false);
        }
        catch (Exception exception)
        {
            _storageReady.TrySetResult(false);
            SetError(exception);
        }
        finally
        {
            IsIndexing = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Cancel();
        _storageReady.TrySetResult(false);
        _coordinator.StatusChanged -= OnStatusChanged;
        _coordinator.InitializationProgressChanged -= OnInitializationProgressChanged;
        _contentIndexing.ContentChanged -= OnContentChanged;
        _ocrIndexing.OcrChanged -= OnOcrChanged;
        _ocrIndexing.StatusChanged -= OnOcrStatusChanged;
        _semanticIndexing.SemanticChanged -= OnSemanticChanged;
        _visualIndexing.VisualChanged -= OnVisualChanged;
        _visualIndexing.StatusChanged -= OnVisualStatusChanged;
        _faceIndexing.FacesChanged -= OnFacesChanged;
        _faceIndexing.StatusChanged -= OnFaceStatusChanged;
        _mediaIndexing.MediaChanged -= OnMediaChanged;
        _mediaIndexing.StatusChanged -= OnMediaStatusChanged;
        _duplicateHashing.DuplicatesChanged -= OnDuplicatesChanged;
        _searchCancellation?.Cancel();
        _indexCancellation?.Cancel();
        CancelDerivedRefresh();
        _searchCancellation?.Dispose();
        _indexCancellation?.Dispose();
        _lifetimeCancellation.Dispose();
    }

    private async Task ChooseFolderAsync()
    {
        string? selected = _folderPicker.PickFolder(RootPath);
        if (!string.IsNullOrEmpty(selected))
        {
            string[] roots = _rootPaths
                .Append(selected)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            SetRootPaths(roots, selected);
            if (IsFaceEnabled)
            {
                await MoveFaceScopeToRootAsync(selected).ConfigureAwait(true);
            }
            await IndexFoldersAsync(roots).ConfigureAwait(true);
        }
    }

    public async Task<IReadOnlyList<IndexLocationSummary>> GetIndexLocationsAsync()
    {
        IReadOnlyList<IndexRoot> roots = await _store.GetIndexRootsAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
        var locations = new List<IndexLocationSummary>(roots.Count);
        foreach (IndexRoot root in roots)
        {
            long itemCount = await _store.CountAsync(root.Id, _lifetimeCancellation.Token).ConfigureAwait(true);
            locations.Add(new IndexLocationSummary(root.Path, itemCount, Directory.Exists(root.Path)));
        }

        return locations;
    }

    public async Task ApplyIndexLocationsAsync(IReadOnlyCollection<string> requestedPaths)
    {
        ArgumentNullException.ThrowIfNull(requestedPaths);
        if (!CanManageIndexLocations)
        {
            throw new InvalidOperationException(LocalizationManager.Text("Locations.PauseBeforeChange"));
        }

        string[] nextPaths = requestedPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] removedPaths = _rootPaths
            .Except(nextPaths, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        bool changed = removedPaths.Length > 0
            || nextPaths.Except(_rootPaths, StringComparer.OrdinalIgnoreCase).Any();
        if (!changed)
        {
            return;
        }

        StatusTone = IndexStatusTone.Busy;
        StatusText = LocalizationManager.Text("Locations.Applying");
        IndexProgressDetail = LocalizationManager.Text("Locations.ApplyingDetail");
        IsBusyProgressVisible = true;
        IsBusyProgressIndeterminate = true;

        string[] previousPaths = _rootPaths.ToArray();
        await _coordinator.StopWatchingAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
        try
        {
            await _store.ReplaceIndexRootsAsync(nextPaths, _lifetimeCancellation.Token).ConfigureAwait(true);
        }
        catch
        {
            string[] previousAvailableRoots = previousPaths.Where(Directory.Exists).ToArray();
            if (previousAvailableRoots.Length > 0)
            {
                await IndexFoldersAsync(previousAvailableRoots).ConfigureAwait(true);
            }

            throw;
        }

        SetRootPaths(nextPaths);
        IsIndexPaused = false;

        if (removedPaths.Length > 0)
        {
            await RebuildDerivedIndexesAfterRootRemovalAsync().ConfigureAwait(true);
        }

        if (IsFaceEnabled && _faceIndexing.Settings.Scope == FaceIndexScope.SelectedFolders)
        {
            FaceSettings current = _faceIndexing.Settings;
            await _faceIndexing.SetSettingsAsync(current with
            {
                IncludedFolders = nextPaths.Where(Directory.Exists).ToArray(),
            }, _lifetimeCancellation.Token).ConfigureAwait(true);
        }

        ClearStaleResults();
        await RefreshCollectionsAsync().ConfigureAwait(true);
        string[] availableRoots = nextPaths.Where(Directory.Exists).ToArray();
        if (availableRoots.Length > 0)
        {
            await IndexFoldersAsync(availableRoots).ConfigureAwait(true);
            return;
        }

        IsBusyProgressVisible = false;
        IsBusyProgressIndeterminate = false;
        BusyProgressValue = 0;
        StatusTone = IndexStatusTone.Idle;
        StatusText = nextPaths.Length == 0
            ? LocalizationManager.Text("Main.ReadyChoose")
            : LocalizationManager.Text("Main.OfflineLocation");
        IndexProgressDetail = string.Empty;
        UiState = nextPaths.Length == 0 ? SearchUiState.NoRoot : SearchUiState.Ready;
    }

    private async Task RebuildDerivedIndexesAfterRootRemovalAsync()
    {
        try
        {
            await _semanticIndexing.RebuildIndexAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The semantic vector index will be rebuilt later after an index location was removed");
        }

        try
        {
            await _visualIndexing.RebuildIndexAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The visual vector index will be rebuilt later after an index location was removed");
        }

        try
        {
            await _faceIndexing.RebuildFaceIndexAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The face vector index will be rebuilt later after an index location was removed");
        }
    }

    private Task ReindexAsync() => _rootPaths.Length == 0 ? Task.CompletedTask : IndexFoldersAsync(_rootPaths);

    private void PauseIndexing()
    {
        if (!IsIndexing || _indexCancellation is null)
        {
            return;
        }

        StatusText = LocalizationManager.Text("Main.PausingIndex");
        IndexProgressDetail = LocalizationManager.Text("Main.SavingIndexProgress");
        _coordinator.RequestPause();
        _indexCancellation.Cancel();
    }

    private Task ResumeIndexingAsync()
    {
        string[] availableRoots = _rootPaths.Where(Directory.Exists).ToArray();
        if (availableRoots.Length == 0)
        {
            StatusText = LocalizationManager.Text("Main.OfflineLocation");
            StatusTone = IndexStatusTone.Idle;
            return Task.CompletedTask;
        }

        IsIndexPaused = false;
        return IndexFoldersAsync(availableRoots);
    }

    private async Task IndexFoldersAsync(string[] paths)
    {
        _indexCancellation?.Cancel();
        _indexCancellation?.Dispose();
        _indexCancellation = new CancellationTokenSource();
        IsIndexPaused = false;
        IsIndexing = true;
        UiState = SearchUiState.Indexing;
        StatusTone = IndexStatusTone.Busy;
        IsBusyProgressVisible = true;
        IsBusyProgressIndeterminate = true;
        BusyProgressValue = 0;
        StatusText = LocalizationManager.Text("Main.IndexingMetadata");
        IndexProgressDetail = LocalizationManager.Text("Main.IndexProgressPreparing");
        var progress = new Progress<IndexProgress>(item =>
        {
            if (!item.IsComplete)
            {
                int rootIndex = Math.Max(0, Array.FindIndex(paths, path =>
                    string.Equals(Path.GetFullPath(path), Path.GetFullPath(item.RootPath), StringComparison.OrdinalIgnoreCase)));
                string displayRoot = GetRootDisplayName(item.RootPath);
                StatusText = LocalizationManager.Format("Main.IndexingLocation", rootIndex + 1, paths.Length, displayRoot);
                if (item.EstimatedTotal is long estimatedTotal && estimatedTotal > 0)
                {
                    IsBusyProgressIndeterminate = false;
                    double rootProgress = Math.Clamp(item.Discovered / (double)estimatedTotal, 0d, 1d);
                    BusyProgressValue = (rootIndex + rootProgress) * 100d / paths.Length;
                }
                else
                {
                    IsBusyProgressIndeterminate = true;
                }

                IndexProgressDetail = FormatIndexProgress(item);
            }
            else
            {
                int completedIndex = Math.Max(0, Array.FindIndex(paths, path =>
                    string.Equals(Path.GetFullPath(path), Path.GetFullPath(item.RootPath), StringComparison.OrdinalIgnoreCase)));
                IsBusyProgressIndeterminate = false;
                BusyProgressValue = (completedIndex + 1) * 100d / paths.Length;
                IndexProgressDetail = LocalizationManager.Format("Main.IndexLocationComplete", completedIndex + 1, paths.Length);
            }
        });

        try
        {
            await _coordinator.IndexAndWatchAsync(paths, progress, _indexCancellation.Token).ConfigureAwait(true);
            IndexStatus status = _coordinator.Status;
            StatusText = GetReadyStatusText(status);
            StatusTone = IndexStatusTone.Ready;
            IndexProgressDetail = LocalizationManager.Text("Main.IndexReadyDetail");
            if (string.IsNullOrWhiteSpace(SearchText))
            {
                UiState = SearchUiState.Ready;
            }
        }
        catch (OperationCanceledException)
        {
            if (_coordinator.Status.SynchronizationState == VolumeIndexState.Paused)
            {
                IsIndexPaused = true;
                StatusText = LocalizationManager.Text("Main.IndexPaused");
                IndexProgressDetail = LocalizationManager.Text("Main.IndexPausedDetail");
                StatusTone = IndexStatusTone.Idle;
                UiState = SearchUiState.Ready;
                IsBusyProgressVisible = true;
                IsBusyProgressIndeterminate = false;
            }
            else
            {
                StatusText = LocalizationManager.Text("Main.IndexingCancelled");
                StatusTone = IndexStatusTone.Idle;
                UiState = SearchUiState.Ready;
            }
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsIndexing = false;
            if (!IsIndexPaused)
            {
                IsBusyProgressVisible = false;
            }
        }
    }

    private void QueueSearch(bool deferContentIndexing = true)
    {
        if (_disposed)
        {
            return;
        }

        if (deferContentIndexing)
        {
            CancelDerivedRefresh();
            _contentIndexing.DeferForInteractiveSearch();
            _ocrIndexing.DeferForInteractiveSearch();
            _semanticIndexing.DeferForInteractiveSearch();
            _visualIndexing.DeferForInteractiveSearch();
            _faceIndexing.DeferForInteractiveSearch();
            _mediaIndexing.DeferForInteractiveSearch();
            _duplicateHashing.DeferForInteractiveSearch();
        }

        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        _ = SearchAfterDebounceAsync(_searchCancellation.Token);
    }

    private void QueueDerivedRefresh()
    {
        if (_disposed || string.IsNullOrWhiteSpace(SearchText) || _derivedRefreshCancellation is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _derivedRefreshCancellation = cancellation;
        _ = RefreshDerivedResultsAsync(cancellation);
    }

    private async Task RefreshDerivedResultsAsync(CancellationTokenSource cancellation)
    {
        try
        {
            // A clean first run can finish thousands of derived-content jobs in
            // quick succession. Coalesce their notifications so they cannot
            // repeatedly cancel and starve an interactive filename/path query.
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token).ConfigureAwait(true);
            if (!_disposed && !string.IsNullOrWhiteSpace(SearchText))
            {
                QueueSearch(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_derivedRefreshCancellation, cancellation))
            {
                _derivedRefreshCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void CancelDerivedRefresh()
    {
        CancellationTokenSource? cancellation = _derivedRefreshCancellation;
        _derivedRefreshCancellation = null;
        cancellation?.Cancel();
    }

    private async Task SearchAfterDebounceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrEmpty(RootPath))
            {
                Results.Clear();
                SelectedResult = null;
                UiState = SearchUiState.NoRoot;
                OnPropertyChanged(nameof(ResultCountText));
                return;
            }

            SmartCollectionKind collection = SelectedCollection?.Kind ?? SmartCollectionKind.AllFiles;
            if (string.IsNullOrWhiteSpace(SearchText) && collection == SmartCollectionKind.AllFiles)
            {
                Results.Clear();
                SelectedResult = null;
                OnPropertyChanged(nameof(ResultCountText));
                if (!IsIndexing && UiState != SearchUiState.Error)
                {
                    UiState = string.IsNullOrEmpty(RootPath) ? SearchUiState.NoRoot : SearchUiState.Ready;
                }
                return;
            }

            await Task.Delay(110, cancellationToken).ConfigureAwait(true);
            string query = SearchText;
            IReadOnlyList<SearchResult> results = collection == SmartCollectionKind.AllFiles
                ? await _coordinator.SearchAsync(query, cancellationToken: cancellationToken).ConfigureAwait(true)
                : await Task.Run(
                    async () => await _store
                        .GetSmartCollectionResultsAsync(collection, query, cancellationToken: cancellationToken)
                        .ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(query, SearchText, StringComparison.Ordinal))
            {
                return;
            }

            ApplySearchResults(results);

            if (collection != SmartCollectionKind.AllFiles || string.IsNullOrWhiteSpace(query))
            {
                return;
            }

            IReadOnlyList<SearchResult> semanticResults;
            IReadOnlyList<SearchResult> visualResults;
            IReadOnlyList<SearchResult> mediaResults;
            Task<IReadOnlyList<SearchResult>> semanticSearch = _semanticIndexing
                .SearchAsync(query, cancellationToken: cancellationToken);
            Task<IReadOnlyList<SearchResult>> visualSearch = _visualIndexing
                .SearchAsync(query, cancellationToken: cancellationToken);
            Task<IReadOnlyList<SearchResult>> mediaSearch = _mediaIndexing
                .SearchAsync(query, cancellationToken: cancellationToken);
            try
            {
                semanticResults = await semanticSearch.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Local AI is progressive enhancement. Exact metadata and
                // full-text results must remain usable if its isolated worker
                // or vector index is temporarily unavailable.
                _logger.LogWarning(exception, "Semantic search was unavailable; lexical results were preserved");
                semanticResults = [];
            }
            try
            {
                visualResults = await visualSearch.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Visual search was unavailable; other results were preserved");
                visualResults = [];
            }
            try
            {
                mediaResults = await mediaSearch.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Media transcript search was unavailable; other results were preserved");
                mediaResults = [];
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(query, SearchText, StringComparison.Ordinal))
            {
                return;
            }

            SearchResult[] merged = results
                .Concat(semanticResults)
                .Concat(visualResults)
                .Concat(mediaResults)
                .DistinctBy(static result => result.Id)
                .Take(200)
                .ToArray();
            ApplySearchResults(merged);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
    }

    private void OnStatusChanged(object? sender, IndexStatus status)
    {
        void Apply()
        {
            if (_disposed)
            {
                return;
            }

            bool maintenanceBusy = status.IsIndexing
                || status.SynchronizationState is VolumeIndexState.CatchingUp or VolumeIndexState.Reconciling;
            if (_isIndexMaintenanceBusy != maintenanceBusy)
            {
                _isIndexMaintenanceBusy = maintenanceBusy;
                OnPropertyChanged(nameof(CanManageIndexLocations));
            }

            if (status.ActiveRoots is { Count: > 0 })
            {
                SetRootPaths(status.ActiveRoots, status.ActiveRoot);
            }
            else
            {
                RootPath = status.ActiveRoot ?? RootPath;
            }
            if (!string.IsNullOrEmpty(status.LastError))
            {
                SetCoordinatorError(status.LastError);
            }
            else if (status.SynchronizationState == VolumeIndexState.Paused)
            {
                IsIndexPaused = true;
                StatusText = LocalizationManager.Text("Main.IndexPaused");
                IndexProgressDetail = LocalizationManager.Text("Main.IndexPausedDetail");
                StatusTone = IndexStatusTone.Idle;
                UiState = SearchUiState.Ready;
                IsBusyProgressVisible = true;
                IsBusyProgressIndeterminate = false;
            }
            else if (status.SynchronizationState == VolumeIndexState.CatchingUp)
            {
                StatusText = LocalizationManager.Format("Main.Recovering", status.IndexedFiles);
                StatusTone = IndexStatusTone.Busy;
                UiState = SearchUiState.Indexing;
                IsBusyProgressVisible = true;
                IsBusyProgressIndeterminate = true;
            }
            else if (status.SynchronizationState == VolumeIndexState.Reconciling)
            {
                StatusText = LocalizationManager.Format("Main.Verifying", status.IndexedFiles);
                StatusTone = IndexStatusTone.Busy;
                UiState = SearchUiState.Indexing;
                IsBusyProgressVisible = true;
                IsBusyProgressIndeterminate = true;
            }
            else if (status.IsIndexing)
            {
                StatusText = LocalizationManager.Format("Main.IndexingAvailable", status.IndexedFiles);
                StatusTone = IndexStatusTone.Busy;
                UiState = SearchUiState.Indexing;
            }
            else if (status.IsWatching)
            {
                IsIndexPaused = false;
                StatusText = GetReadyStatusText(status);
                IndexProgressDetail = LocalizationManager.Text("Main.IndexReadyDetail");
                StatusTone = IndexStatusTone.Ready;
                IsBusyProgressVisible = false;
                if (string.IsNullOrWhiteSpace(SearchText))
                {
                    UiState = SearchUiState.Ready;
                }
            }

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                QueueSearch();
            }
            else if (SelectedCollection?.Kind != SmartCollectionKind.AllFiles)
            {
                QueueSearch(false);
            }

            _ = RefreshCollectionsAsync();
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private void OnInitializationProgressChanged(object? sender, IndexInitializationProgress progress)
    {
        void Apply()
        {
            if (_disposed)
            {
                return;
            }

            IsBusyProgressVisible = progress.Stage != IndexInitializationStage.Ready;
            IsBusyProgressIndeterminate = progress.IsIndeterminate;
            BusyProgressValue = progress.Percentage;
            StatusTone = progress.Stage == IndexInitializationStage.Ready ? IndexStatusTone.Ready : IndexStatusTone.Busy;
            StatusText = progress.Stage switch
            {
                IndexInitializationStage.UpgradingDatabase => LocalizationManager.Format("Main.UpgradingDatabase", progress.Percentage),
                IndexInitializationStage.DiscoveringVolumes => LocalizationManager.Text("Main.DiscoveringDisks"),
                IndexInitializationStage.LoadingIndex => LocalizationManager.Text("Main.LoadingIndex"),
                IndexInitializationStage.Ready => StatusText,
                _ => LocalizationManager.Text("Main.Preparing"),
            };
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private void SetRootPaths(IEnumerable<string> roots, string? preferredRoot = null)
    {
        _rootPaths = roots
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        RootPath = !string.IsNullOrWhiteSpace(preferredRoot)
            ? Path.GetFullPath(preferredRoot)
            : _rootPaths.Length == 0 ? null : _rootPaths[0];
        OnPropertyChanged(nameof(RootCaption));
        OnPropertyChanged(nameof(IndexLocationPaths));
    }

    private void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(RootCaption));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDetail));
        OnPropertyChanged(nameof(ResultCountText));
        OcrStatusText = FormatOcrStatus(_ocrIndexing.Status);
        VisualStatusText = FormatVisualStatus(_visualIndexing.Status);
        FaceStatusText = FormatFaceStatus(_faceIndexing.Status);
        MediaStatusText = FormatMediaStatus(_mediaIndexing.Status);
        foreach (SmartCollectionOption collection in Collections)
        {
            collection.RefreshLocalizedText();
        }
        OnStatusChanged(this, _coordinator.Status);
    }

    private void RefreshDerivedStatusTexts()
    {
        OcrStatusText = IsIndexing && _ocrIndexing.IsEnabled && _ocrIndexing.Status.State == OcrQueueState.Idle
            ? LocalizationManager.Text("Status.WaitingForMetadata")
            : FormatOcrStatus(_ocrIndexing.Status);
        VisualStatusText = IsIndexing && _visualIndexing.IsEnabled && _visualIndexing.Status.State == VisualQueueState.Idle
            ? LocalizationManager.Text("Status.WaitingForMetadata")
            : FormatVisualStatus(_visualIndexing.Status);
        FaceStatusText = IsIndexing && IsFaceScopeEnabled(_faceIndexing.Settings) && _faceIndexing.Status.State == FaceQueueState.Idle
            ? LocalizationManager.Text("Status.WaitingForMetadata")
            : FormatFaceStatus(_faceIndexing.Status);
        MediaStatusText = IsIndexing && _mediaIndexing.IsEnabled && _mediaIndexing.Status.State == MediaQueueState.Idle
            ? LocalizationManager.Text("Status.WaitingForMetadata")
            : FormatMediaStatus(_mediaIndexing.Status);
    }

    private void OnContentChanged(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(QueueDerivedRefresh);
    }

    private void OnOcrChanged(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(QueueDerivedRefresh);
    }

    private void OnSemanticChanged(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(QueueDerivedRefresh);
    }

    private void OnVisualChanged(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(QueueDerivedRefresh);
    }

    private void OnMediaChanged(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(QueueDerivedRefresh);
    }

    private void OnFacesChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _isFaceEnabled = IsFaceScopeEnabled(_faceIndexing.Settings);
            OnPropertyChanged(nameof(IsFaceEnabled));
            OnPropertyChanged(nameof(FaceActionsAvailable));
        });
    }

    private void OnDuplicatesChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(async () =>
        {
            await RefreshCollectionsAsync().ConfigureAwait(true);
            if (SelectedCollection?.Kind == SmartCollectionKind.Duplicates)
            {
                QueueSearch(false);
            }
        });
    }

    private async Task RefreshCollectionsAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            IReadOnlyList<SmartCollectionSummary> summaries = await Task.Run(
                async () => await _store.GetSmartCollectionSummariesAsync(DateTime.UtcNow).ConfigureAwait(false))
                .ConfigureAwait(true);
            foreach (SmartCollectionSummary summary in summaries)
            {
                Collections.First(option => option.Kind == summary.Kind).Update(summary);
            }
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Smart collection counts are temporarily unavailable");
        }
    }

    private void OnOcrStatusChanged(object? sender, OcrQueueStatus status)
    {
        void Apply()
        {
            _isOcrEnabled = _ocrIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsOcrEnabled));
            OcrStatusText = IsIndexing && _ocrIndexing.IsEnabled && status.State == OcrQueueState.Idle
                ? LocalizationManager.Text("Status.WaitingForMetadata")
                : FormatOcrStatus(status);
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private async Task PersistOcrSettingAsync(bool enabled)
    {
        try
        {
            await _ocrIndexing.SetEnabledAsync(enabled).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The OCR preference could not be saved.");
            _isOcrEnabled = _ocrIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsOcrEnabled));
            OcrStatusText = LocalizationManager.Text("Main.SettingUnavailable");
        }
    }

    private void OnVisualStatusChanged(object? sender, VisualQueueStatus status)
    {
        void Apply()
        {
            _isVisualEnabled = _visualIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsVisualEnabled));
            VisualStatusText = IsIndexing && _visualIndexing.IsEnabled && status.State == VisualQueueState.Idle
                ? LocalizationManager.Text("Status.WaitingForMetadata")
                : FormatVisualStatus(status);
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private async Task PersistVisualSettingAsync(bool enabled)
    {
        try
        {
            await _visualIndexing.SetEnabledAsync(enabled).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The visual-search preference could not be saved.");
            _isVisualEnabled = _visualIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsVisualEnabled));
            VisualStatusText = LocalizationManager.Text("Main.SettingUnavailable");
        }
    }

    private void OnFaceStatusChanged(object? sender, FaceQueueStatus status)
    {
        void Apply()
        {
            _isFaceEnabled = IsFaceScopeEnabled(_faceIndexing.Settings);
            OnPropertyChanged(nameof(IsFaceEnabled));
            OnPropertyChanged(nameof(FaceActionsAvailable));
            FaceStatusText = IsIndexing && IsFaceScopeEnabled(_faceIndexing.Settings) && status.State == FaceQueueState.Idle
                ? LocalizationManager.Text("Status.WaitingForMetadata")
                : FormatFaceStatus(status);
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private async Task PersistFaceSettingAsync(bool enabled)
    {
        try
        {
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(RootPath) || !Directory.Exists(RootPath))
                {
                    _isFaceEnabled = false;
                    OnPropertyChanged(nameof(IsFaceEnabled));
                    OnPropertyChanged(nameof(FaceActionsAvailable));
                    FaceStatusText = LocalizationManager.Text("Main.ChooseLocationFirst");
                    return;
                }

                await MoveFaceScopeToRootAsync(RootPath).ConfigureAwait(true);
            }
            else
            {
                FaceSettings current = _faceIndexing.Settings;
                await _faceIndexing.SetSettingsAsync(current with { Scope = FaceIndexScope.Off }).ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The local face-search preference could not be saved.");
            _isFaceEnabled = IsFaceScopeEnabled(_faceIndexing.Settings);
            OnPropertyChanged(nameof(IsFaceEnabled));
            OnPropertyChanged(nameof(FaceActionsAvailable));
            FaceStatusText = LocalizationManager.Text("Main.SettingUnavailable");
        }
    }

    private Task MoveFaceScopeToRootAsync(string rootPath)
    {
        FaceSettings current = _faceIndexing.Settings;
        return _faceIndexing.SetSettingsAsync(current with
        {
            Scope = FaceIndexScope.SelectedFolders,
            IncludedFolders = [Path.GetFullPath(rootPath)],
        });
    }

    private void OnMediaStatusChanged(object? sender, MediaQueueStatus status)
    {
        void Apply()
        {
            _isMediaEnabled = _mediaIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsMediaEnabled));
            MediaStatusText = IsIndexing && _mediaIndexing.IsEnabled && status.State == MediaQueueState.Idle
                ? LocalizationManager.Text("Status.WaitingForMetadata")
                : FormatMediaStatus(status);
        }

        if (Application.Current.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(Apply);
        }
    }

    private async Task PersistMediaSettingAsync(bool enabled)
    {
        try
        {
            await _mediaIndexing.SetEnabledAsync(enabled).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The media-transcript preference could not be saved.");
            _isMediaEnabled = _mediaIndexing.IsEnabled;
            OnPropertyChanged(nameof(IsMediaEnabled));
            MediaStatusText = LocalizationManager.Text("Main.SettingUnavailable");
        }
    }

    private void OpenSelected()
    {
        if (SelectedResult is null)
        {
            return;
        }

        try
        {
            _fileLauncher.Open(SelectedResult.FullPath);
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
    }

    private void OpenContainingFolder()
    {
        if (SelectedResult is null)
        {
            return;
        }

        try
        {
            _fileLauncher.OpenContainingFolder(SelectedResult.FullPath);
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
    }

    private bool CanFindSimilarSelected() => IsVisualEnabled
        && SelectedResult is { IsDirectory: false } result
        && IsSupportedImage(result.FullPath);

    private Task FindSimilarSelectedAsync() => SelectedResult is null
        ? Task.CompletedTask
        : FindSimilarImagesAsync(SelectedResult.FullPath);

    private static bool IsSupportedImage(string path) => Path.GetExtension(path).ToUpperInvariant() is
        ".JPG" or ".JPEG" or ".PNG" or ".BMP" or ".GIF" or ".TIF" or ".TIFF";

    private void SetError(Exception exception)
    {
        _logger.LogError(exception, "The PCSearch interface operation failed");
        ClearStaleResults();
        StatusText = exception switch
        {
            DirectoryNotFoundException => LocalizationManager.Text("Main.ErrorFolderMissing"),
            UnauthorizedAccessException => LocalizationManager.Text("Main.ErrorAccess"),
            _ => LocalizationManager.Text("Main.ErrorIndex"),
        };
        StatusTone = IndexStatusTone.Error;
        UiState = SearchUiState.Error;
    }

    private void SetCoordinatorError(string diagnostic)
    {
        _logger.LogWarning("The index coordinator reported a failure: {Diagnostic}", diagnostic);
        ClearStaleResults();
        StatusText = LocalizationManager.Text("Main.ErrorIndex");
        StatusTone = IndexStatusTone.Error;
        UiState = SearchUiState.Error;
    }

    private void ClearStaleResults()
    {
        Results.Clear();
        SelectedResult = null;
        OnPropertyChanged(nameof(ResultCountText));
    }

    private void ApplySearchResults(IEnumerable<SearchResult> results)
    {
        Results.Clear();
        foreach (SearchResult result in results)
        {
            Results.Add(result);
        }

        SelectedResult = Results.FirstOrDefault();
        UiState = Results.Count == 0 ? SearchUiState.NoMatches : SearchUiState.Ready;
        OnPropertyChanged(nameof(ResultCountText));
    }

    private static string GetReadyStatusText(IndexStatus status) => status.IsIncrementalRecoveryAvailable
        ? LocalizationManager.Format("Main.UpToDate", status.IndexedFiles)
        : LocalizationManager.Format("Main.Watching", status.IndexedFiles);

    private static string GetRootDisplayName(string path)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static string FormatIndexProgress(IndexProgress progress)
    {
        var parts = new List<string>
        {
            LocalizationManager.Format("Main.IndexProgressItems", progress.Indexed),
        };
        if (progress.ItemsPerSecond >= 1)
        {
            parts.Add(LocalizationManager.Format("Main.IndexProgressRate", progress.ItemsPerSecond));
        }

        parts.Add(progress.EstimatedRemaining is TimeSpan remaining
            ? LocalizationManager.Format("Main.IndexProgressEta", FormatDuration(remaining))
            : LocalizationManager.Text("Main.IndexProgressEstimating"));
        if (progress.IsResumed)
        {
            parts.Add(LocalizationManager.Text("Main.IndexProgressResumed"));
        }

        return string.Join("  ·  ", parts);
    }

    private static string FormatDuration(TimeSpan duration)
    {
        int totalMinutes = Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes));
        if (totalMinutes < 60)
        {
            return LocalizationManager.Format("Main.DurationMinutes", totalMinutes);
        }

        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        return minutes == 0
            ? LocalizationManager.Format("Main.DurationHours", hours)
            : LocalizationManager.Format("Main.DurationHoursMinutes", hours, minutes);
    }

    private static string FormatOcrStatus(OcrQueueStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.LastErrorCode))
        {
            return LocalizationManager.Text("Status.OcrRetrying");
        }

        return status.State switch
        {
            OcrQueueState.Disabled => LocalizationManager.Text("Status.OcrOff"),
            OcrQueueState.Processing when !string.IsNullOrWhiteSpace(status.CurrentFileName) => LocalizationManager.Format("Status.OcrReadingFile", status.CurrentFileName),
            OcrQueueState.Processing => LocalizationManager.Text("Status.OcrReading"),
            OcrQueueState.Paused => LocalizationManager.Text("Status.OcrPaused"),
            OcrQueueState.Idle when status.CompletedThisSession > 0 => LocalizationManager.Format("Status.OcrReadyCount", status.CompletedThisSession),
            _ => LocalizationManager.Text("Status.OcrReady"),
        };
    }

    private static string FormatVisualStatus(VisualQueueStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.LastErrorCode))
        {
            return LocalizationManager.Text("Status.VisualRetrying");
        }

        return status.State switch
        {
            VisualQueueState.Disabled => LocalizationManager.Text("Status.VisualOff"),
            VisualQueueState.Processing when !string.IsNullOrWhiteSpace(status.CurrentFileName) => LocalizationManager.Format("Status.VisualFile", status.CurrentFileName),
            VisualQueueState.Processing => LocalizationManager.Text("Status.VisualIndexing"),
            VisualQueueState.Paused => LocalizationManager.Text("Status.VisualPaused"),
            VisualQueueState.Idle when status.CompletedThisSession > 0 => LocalizationManager.Format("Status.VisualReadyCount", status.CompletedThisSession),
            _ => LocalizationManager.Text("Status.VisualReady"),
        };
    }

    private static string FormatMediaStatus(MediaQueueStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.LastErrorCode))
        {
            return LocalizationManager.Text("Status.MediaRetrying");
        }

        return status.State switch
        {
            MediaQueueState.Disabled => LocalizationManager.Text("Status.MediaOff"),
            MediaQueueState.Processing when !string.IsNullOrWhiteSpace(status.CurrentFileName) => LocalizationManager.Format("Status.MediaFile", status.CurrentFileName),
            MediaQueueState.Processing => LocalizationManager.Text("Status.MediaIndexing"),
            MediaQueueState.Paused => LocalizationManager.Text("Status.MediaPaused"),
            MediaQueueState.Idle when status.CompletedThisSession > 0 => LocalizationManager.Format("Status.MediaReadyCount", status.CompletedThisSession),
            _ => LocalizationManager.Text("Status.MediaReady"),
        };
    }

    private async Task ShowFaceMatchesAsync(
        Func<CancellationToken, Task<IReadOnlyList<FaceSearchResult>>> search,
        string sourceName)
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        StatusTone = IndexStatusTone.Busy;
        StatusText = LocalizationManager.Format("Main.FindingFace", sourceName);
        try
        {
            IReadOnlyList<FaceSearchResult> matches = await search(_searchCancellation.Token).ConfigureAwait(true);
            _isImageQuery = true;
            ApplySearchResults(matches.Select(static match => match.File));
            StatusTone = IndexStatusTone.Ready;
            StatusText = matches.Count == 0
                ? LocalizationManager.Text("Main.NoFaceMatches")
                : LocalizationManager.Text("Main.FaceMatches");
            OnPropertyChanged(nameof(ResultCountText));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Local face search failed");
            ClearStaleResults();
            StatusTone = IndexStatusTone.Error;
            StatusText = LocalizationManager.Text("Main.FaceSearchError");
            UiState = SearchUiState.Error;
        }
    }

    private static bool IsFaceScopeEnabled(FaceSettings settings) => settings.Scope == FaceIndexScope.AllIndexedImages
        || (settings.Scope == FaceIndexScope.SelectedFolders && settings.EffectiveIncludedFolders.Count > 0);

    private static string FormatFaceStatus(FaceQueueStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.LastErrorCode))
        {
            return LocalizationManager.Text("Status.FacesRetrying");
        }

        return status.State switch
        {
            FaceQueueState.Disabled => LocalizationManager.Text("Status.FacesOff"),
            FaceQueueState.Processing when !string.IsNullOrWhiteSpace(status.CurrentFileName) => LocalizationManager.Format("Status.FacesFile", status.CurrentFileName),
            FaceQueueState.Processing => LocalizationManager.Text("Status.FacesIndexing"),
            FaceQueueState.Paused => LocalizationManager.Text("Status.FacesPaused"),
            FaceQueueState.Idle when status.CompletedThisSession > 0 => LocalizationManager.Format("Status.FacesReadyCount", status.CompletedThisSession),
            _ => LocalizationManager.Text("Status.FacesReady"),
        };
    }
}

public sealed class SmartCollectionOption : ObservableObject
{
    private long _itemCount;
    private long _reclaimableBytes;

    public SmartCollectionOption(SmartCollectionKind kind)
    {
        Kind = kind;
    }

    public SmartCollectionKind Kind { get; }
    public long ItemCount { get => _itemCount; private set => SetProperty(ref _itemCount, value); }
    public long ReclaimableBytes { get => _reclaimableBytes; private set => SetProperty(ref _reclaimableBytes, value); }
    public string DisplayName => Kind switch
    {
        SmartCollectionKind.AllFiles => LocalizationManager.Text("Collection.AllFiles"),
        SmartCollectionKind.LargeFiles => LocalizationManager.Text("Collection.LargeFiles"),
        SmartCollectionKind.OldLargeFiles => LocalizationManager.Text("Collection.OldLargeFiles"),
        SmartCollectionKind.OfflineDrives => LocalizationManager.Text("Collection.OfflineDrives"),
        _ => Kind.ToString(),
    };

    public string CountText => ReclaimableBytes > 0
        ? LocalizationManager.Format("Collection.Reclaimable", ItemCount, FormatBytes(ReclaimableBytes))
        : $"{ItemCount:N0}";

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(CountText));
    }

    public void Update(SmartCollectionSummary summary)
    {
        ItemCount = summary.ItemCount;
        ReclaimableBytes = summary.ReclaimableBytes;
        OnPropertyChanged(nameof(CountText));
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }
}

public enum IndexStatusTone
{
    Idle,
    Ready,
    Busy,
    Error,
}

public enum SearchUiState
{
    NoRoot,
    Indexing,
    Ready,
    NoMatches,
    Error,
}
