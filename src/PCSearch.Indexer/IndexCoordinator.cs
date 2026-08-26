using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Indexer;

public sealed class IndexCoordinator : IIndexCoordinator
{
    private readonly IIndexStore _store;
    private readonly IFileScanner _scanner;
    private readonly IFileChangeMonitor _primaryMonitor;
    private readonly IFileChangeMonitorFactory? _monitorFactory;
    private readonly ILogger<IndexCoordinator> _logger;
    private readonly IVolumeDiscoveryService? _volumeDiscovery;
    private readonly IncrementalSynchronizationEngine? _incremental;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly object _refreshSync = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly List<ActiveIndexSession> _activeSessions = [];
    private Task _lastRefresh = Task.CompletedTask;
    private Task _lastRecovery = Task.CompletedTask;
    private IndexStatus _status = new(null, 0, false, false);
    private int _pauseRequested;

    public IndexCoordinator(
        IIndexStore store,
        IFileScanner scanner,
        IFileChangeMonitor monitor,
        ILogger<IndexCoordinator> logger,
        IVolumeDiscoveryService? volumeDiscovery = null,
        IncrementalSynchronizationEngine? incremental = null,
        IFileChangeMonitorFactory? monitorFactory = null)
    {
        _store = store;
        _scanner = scanner;
        _primaryMonitor = monitor;
        _monitorFactory = monitorFactory;
        _logger = logger;
        _volumeDiscovery = volumeDiscovery;
        _incremental = incremental;
        SubscribeMonitor(monitor);
    }

    public event EventHandler<IndexStatus>? StatusChanged;
    public event EventHandler<IndexInitializationProgress>? InitializationProgressChanged;

    public IndexStatus Status => _status;

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => InitializeCoreAsync(cancellationToken), cancellationToken);

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        IIndexInitializationProgressSource? progressSource = _store as IIndexInitializationProgressSource;
        if (progressSource is not null)
        {
            progressSource.InitializationProgressChanged += OnStoreInitializationProgressChanged;
        }

        try
        {
            await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            InitializationProgressChanged?.Invoke(
                this,
                new IndexInitializationProgress(IndexInitializationStage.DiscoveringVolumes, 0, 0));
            if (_volumeDiscovery is not null)
            {
                IReadOnlyList<VolumeDescriptor> mounted = await _volumeDiscovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                foreach (VolumeDescriptor volume in mounted)
                {
                    IndexedVolume indexedVolume = await _store.UpsertVolumeAsync(volume, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<string> knownRoots = await _store.GetVolumeRelativeRootPathsAsync(indexedVolume.Id, cancellationToken).ConfigureAwait(false);
                    foreach (string relativePath in knownRoots)
                    {
                        string candidate = relativePath == "."
                            ? Path.TrimEndingDirectorySeparator(volume.CurrentMountPath)
                            : Path.Combine(volume.CurrentMountPath, relativePath);
                        if (Directory.Exists(candidate))
                        {
                            await _store.GetOrCreateRootForVolumeAsync(
                                candidate,
                                indexedVolume.Id,
                                volume.CurrentMountPath,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                await _store.MarkMissingVolumesOfflineAsync(
                    mounted.Select(volume => volume.StableVolumeId).ToArray(),
                    cancellationToken).ConfigureAwait(false);
            }

            InitializationProgressChanged?.Invoke(
                this,
                new IndexInitializationProgress(IndexInitializationStage.LoadingIndex, 0, 0));
            bool userPaused = await _store.HasUserPausedScanAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<string> savedRoots = await _store.GetEnabledRootPathsAsync(cancellationToken).ConfigureAwait(false);
            SetStatus(_status with
            {
                IndexedFiles = await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false),
                SynchronizationState = userPaused ? VolumeIndexState.Paused : VolumeIndexState.NotIndexed,
                ActiveRoots = savedRoots,
                ActiveRoot = savedRoots.Count == 0 ? null : savedRoots[0],
            });
            InitializationProgressChanged?.Invoke(
                this,
                new IndexInitializationProgress(IndexInitializationStage.Ready, 1, 1));
        }
        finally
        {
            if (progressSource is not null)
            {
                progressSource.InitializationProgressChanged -= OnStoreInitializationProgressChanged;
            }
        }
    }

    public Task IndexAndWatchAsync(
        string rootPath,
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        IndexAndWatchAsync([rootPath], progress, cancellationToken);

    public async Task IndexAndWatchAsync(
        IReadOnlyList<string> rootPaths,
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        List<string> fullPaths = NormalizeRoots(rootPaths);
        if (fullPaths.Count == 0)
        {
            throw new ArgumentException("At least one index location is required.", nameof(rootPaths));
        }

        foreach (string fullPath in fullPaths)
        {
            if (!Directory.Exists(fullPath))
            {
                throw new DirectoryNotFoundException(fullPath);
            }
        }

        if (fullPaths.Count > 1 && _monitorFactory is null)
        {
            throw new InvalidOperationException("Multiple index locations require a file-change monitor factory.");
        }

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _pauseRequested, 0);
        try
        {
            await MarkActiveSessionsCleanAsync(cancellationToken).ConfigureAwait(false);
            await StopActiveMonitorsAsync(cancellationToken).ConfigureAwait(false);
            await _store.EnsureIndexRootsAsync(fullPaths, cancellationToken).ConfigureAwait(false);

            for (int index = 0; index < fullPaths.Count; index++)
            {
                IFileChangeMonitor monitor = index == 0 ? _primaryMonitor : _monitorFactory!.Create();
                ActiveIndexSession? addedSession = null;
                if (!ReferenceEquals(monitor, _primaryMonitor))
                {
                    SubscribeMonitor(monitor);
                }

                try
                {
                    ActiveIndexSession session = await PrepareSessionAsync(fullPaths[index], monitor, cancellationToken).ConfigureAwait(false);
                    lock (_refreshSync)
                    {
                        _activeSessions.Add(session);
                    }
                    addedSession = session;
                    await SynchronizeSessionAsync(session, fullPaths, progress, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (!ReferenceEquals(monitor, _primaryMonitor))
                    {
                        if (addedSession is not null)
                        {
                            lock (_refreshSync)
                            {
                                _activeSessions.Remove(addedSession);
                            }
                        }
                        UnsubscribeMonitor(monitor);
                        await monitor.DisposeAsync().ConfigureAwait(false);
                    }
                    throw;
                }
            }

            long totalCount = await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            ActiveIndexSession[] activeSessions = GetActiveSessionsSnapshot();
            SetStatus(new IndexStatus(
                fullPaths[0],
                totalCount,
                false,
                activeSessions.All(session => session.Monitor.IsRunning),
                SynchronizationState: VolumeIndexState.Ready,
                LastSynchronizedUtc: DateTime.UtcNow,
                IsIncrementalRecoveryAvailable: activeSessions.Any(session => session.PreferJournal),
                ActiveRoots: fullPaths));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bool userPaused = Interlocked.CompareExchange(ref _pauseRequested, 0, 0) != 0;
            if (userPaused)
            {
                foreach (ActiveIndexSession session in GetActiveSessionsSnapshot())
                {
                    if (!string.Equals(session.Root.Path, _status.ActiveRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    await _store.PauseActiveScanAsync(session.Root.Id, userInitiated: true, CancellationToken.None).ConfigureAwait(false);
                    if (session.Volume is not null)
                    {
                        await _store.MarkSynchronizationStateAsync(
                            session.Root.Id,
                            session.Volume.Id,
                            VolumeIndexState.Paused,
                            false,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            await StopActiveMonitorsAsync(CancellationToken.None).ConfigureAwait(false);
            SetStatus(_status with
            {
                IsIndexing = false,
                IsWatching = false,
                SynchronizationState = userPaused ? VolumeIndexState.Paused : _status.SynchronizationState,
                LastError = null,
                ActiveRoots = fullPaths,
            });
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Index synchronization failed for selected locations");
            try
            {
                await StopActiveMonitorsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(cleanupException, "Could not stop every file-change monitor after indexing failed");
            }
            SetStatus(_status with
            {
                IsIndexing = false,
                SynchronizationState = VolumeIndexState.Error,
                LastError = exception.Message,
                ActiveRoots = fullPaths,
            });
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _pauseRequested, 0);
            _operationGate.Release();
        }
    }

    public void RequestPause() => Interlocked.Exchange(ref _pauseRequested, 1);

    public async Task StopWatchingAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_status.SynchronizationState == VolumeIndexState.Ready)
            {
                await MarkActiveSessionsCleanAsync(cancellationToken).ConfigureAwait(false);
            }

            await StopActiveMonitorsAsync(cancellationToken).ConfigureAwait(false);
            await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            _recoveryGate.Release();
            long indexedFiles = await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            SetStatus(_status with
            {
                ActiveRoot = null,
                ActiveRoots = Array.Empty<string>(),
                IndexedFiles = indexedFiles,
                IsIndexing = false,
                IsWatching = false,
                SynchronizationState = VolumeIndexState.NotIndexed,
                LastError = null,
            });
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default) =>
        _store.SearchAsync(query, limit, cancellationToken);

    public Task<string?> GetSavedRootPathAsync(CancellationToken cancellationToken = default) =>
        _store.GetMostRecentEnabledRootPathAsync(cancellationToken);

    public Task<IReadOnlyList<string>> GetSavedRootPathsAsync(CancellationToken cancellationToken = default) =>
        _store.GetEnabledRootPathsAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _lifetimeCancellation.CancelAsync().ConfigureAwait(false);
        if (_status.SynchronizationState == VolumeIndexState.Ready)
        {
            await MarkActiveSessionsCleanAsync(CancellationToken.None).ConfigureAwait(false);
        }
        await StopActiveMonitorsAsync(CancellationToken.None).ConfigureAwait(false);
        UnsubscribeMonitor(_primaryMonitor);
        await _primaryMonitor.DisposeAsync().ConfigureAwait(false);
        Task lastRefresh;
        Task lastRecovery;
        lock (_refreshSync)
        {
            lastRefresh = _lastRefresh;
            lastRecovery = _lastRecovery;
        }

        await IgnoreLifetimeCancellationAsync(lastRecovery).ConfigureAwait(false);
        await IgnoreLifetimeCancellationAsync(lastRefresh).ConfigureAwait(false);
        await _store.DisposeAsync().ConfigureAwait(false);
        _lifetimeCancellation.Dispose();
        _operationGate.Dispose();
        _recoveryGate.Dispose();
    }

    private async Task<ActiveIndexSession> PrepareSessionAsync(
        string fullPath,
        IFileChangeMonitor monitor,
        CancellationToken cancellationToken)
    {
        VolumeDescriptor? descriptor = _volumeDiscovery is null
            ? null
            : await _volumeDiscovery.FindForPathAsync(fullPath, cancellationToken).ConfigureAwait(false);
        IndexedVolume? volume = null;
        JournalSnapshot? journal = null;
        IndexRoot root;
        if (descriptor is not null)
        {
            volume = await _store.UpsertVolumeAsync(descriptor, cancellationToken).ConfigureAwait(false);
            root = await _store.GetOrCreateRootForVolumeAsync(
                fullPath,
                volume.Id,
                descriptor.CurrentMountPath,
                cancellationToken).ConfigureAwait(false);
            if (_incremental is not null && descriptor.SupportsUsn)
            {
                journal = await _incremental.QueryAsync(descriptor, root.Path, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            root = await _store.GetOrCreateRootAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }

        bool preferJournal = journal?.IsAvailable == true && _incremental is not null && volume is not null;
        await monitor.StartAsync(
            new IndexRootContext(root.Id, root.Path, root.ScanVersion, preferJournal),
            cancellationToken).ConfigureAwait(false);
        return new ActiveIndexSession(root, volume, monitor, preferJournal, journal);
    }

    private async Task SynchronizeSessionAsync(
        ActiveIndexSession session,
        IReadOnlyList<string> allRoots,
        IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken)
    {
        IndexRoot root = session.Root;
        IndexedVolume? volume = session.Volume;
        JournalSnapshot? journal = session.Journal;
        RootSynchronizationState? previousState = volume is null
            ? null
            : await _store.GetSynchronizationStateAsync(root.Id, cancellationToken).ConfigureAwait(false);
        if (previousState?.LastCheckpointUtc is not null && !previousState.LastSessionClean)
        {
            _logger.LogWarning(
                "The previous indexing session for {RootPath} did not record a clean shutdown; replaying from the durable checkpoint",
                root.Path);
        }

        SetStatus(new IndexStatus(
            root.Path,
            await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false),
            true,
            true,
            SynchronizationState: session.PreferJournal ? VolumeIndexState.CatchingUp : VolumeIndexState.Reconciling,
            IsIncrementalRecoveryAvailable: session.PreferJournal,
            ActiveRoots: allRoots));

        bool synchronizedIncrementally = false;
        bool hasResumableScan = await _store.HasActiveScanAsync(root.Id, cancellationToken).ConfigureAwait(false);
        if (session.PreferJournal && !hasResumableScan)
        {
            IncrementalSyncResult catchUp = await _incremental!.CatchUpAsync(root, volume!, cancellationToken).ConfigureAwait(false);
            if (!catchUp.RequiresReconciliation)
            {
                synchronizedIncrementally = true;
                _logger.LogInformation(
                    "Startup recovery used the USN journal for {RootPath}; full scan count remained unchanged",
                    root.Path);
            }
            else
            {
                _logger.LogWarning(
                    "USN startup recovery requires reconciliation for {RootPath}: {Reason}",
                    root.Path,
                    catchUp.Reason);
            }
        }

        if (!synchronizedIncrementally)
        {
            if (session.PreferJournal && volume is not null && _incremental is not null)
            {
                journal = await _incremental.QueryAsync(volume.Descriptor, root.Path, cancellationToken).ConfigureAwait(false);
            }

            await ReconcileAsync(root, volume, journal, progress, cancellationToken).ConfigureAwait(false);
            if (session.PreferJournal)
            {
                IncrementalSyncResult replay = await _incremental!.CatchUpAsync(root, volume!, cancellationToken).ConfigureAwait(false);
                if (replay.RequiresReconciliation)
                {
                    throw new InvalidOperationException($"The journal could not be replayed after reconciliation: {replay.Reason}");
                }
            }
        }

        if (volume is not null)
        {
            await _store.MarkSynchronizationStateAsync(
                root.Id,
                volume.Id,
                VolumeIndexState.Ready,
                false,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReconcileAsync(
        IndexRoot root,
        IndexedVolume? volume,
        JournalSnapshot? baseline,
        IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (volume is not null)
        {
            await _store.MarkSynchronizationStateAsync(
                root.Id,
                volume.Id,
                VolumeIndexState.Reconciling,
                false,
                cancellationToken).ConfigureAwait(false);
        }

        IndexScanResult scan = await _scanner.ScanForCheckpointAsync(root, baseline, progress, cancellationToken).ConfigureAwait(false);
        JournalSnapshot? durableBaseline = scan.Baseline?.IsAvailable == true ? scan.Baseline : null;
        if (volume is null)
        {
            await _store.CompleteScanAsync(root.Id, scan.ScanVersion, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _store.CompleteScanWithCheckpointAsync(
                root.Id,
                scan.ScanVersion,
                volume.Id,
                durableBaseline,
                VolumeIndexState.Ready,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void OnStoreInitializationProgressChanged(object? sender, IndexInitializationProgress progress) =>
        InitializationProgressChanged?.Invoke(this, progress);

    private void OnIndexChanged(object? sender, EventArgs args)
    {
        lock (_refreshSync)
        {
            _lastRefresh = RefreshCountAsync(_lifetimeCancellation.Token);
        }
    }

    private void OnRecoveryRequested(object? sender, EventArgs args)
    {
        if (sender is not IFileChangeMonitor monitor)
        {
            return;
        }

        lock (_refreshSync)
        {
            ActiveIndexSession? session = _activeSessions.FirstOrDefault(candidate => ReferenceEquals(candidate.Monitor, monitor));
            if (session is null)
            {
                return;
            }

            _lastRecovery = RecoverRootAsync(session, _lifetimeCancellation.Token);
        }
    }

    private async Task RecoverRootAsync(ActiveIndexSession session, CancellationToken cancellationToken)
    {
        if (session.Volume is null || _incremental is null)
        {
            return;
        }

        await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActiveSession(session))
            {
                return;
            }

            SetStatus(_status with { ActiveRoot = session.Root.Path, SynchronizationState = VolumeIndexState.CatchingUp });
            IncrementalSyncResult result = await _incremental.CatchUpAsync(session.Root, session.Volume, cancellationToken).ConfigureAwait(false);
            if (result.RequiresReconciliation)
            {
                JournalSnapshot baseline = await _incremental.QueryAsync(session.Volume.Descriptor, session.Root.Path, cancellationToken).ConfigureAwait(false);
                SetStatus(_status with { IsIndexing = true, SynchronizationState = VolumeIndexState.Reconciling });
                await ReconcileAsync(session.Root, session.Volume, baseline, null, cancellationToken).ConfigureAwait(false);
                if (baseline.IsAvailable)
                {
                    result = await _incremental.CatchUpAsync(session.Root, session.Volume, cancellationToken).ConfigureAwait(false);
                    if (result.RequiresReconciliation)
                    {
                        throw new InvalidOperationException(result.Reason);
                    }
                }
            }

            long count = await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            SetStatus(_status with
            {
                IndexedFiles = count,
                IsIndexing = false,
                SynchronizationState = VolumeIndexState.Ready,
                LastSynchronizedUtc = DateTime.UtcNow,
                LastError = null,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Background journal recovery failed for {RootPath}", session.Root.Path);
            SetStatus(_status with { IsIndexing = false, SynchronizationState = VolumeIndexState.Error, LastError = exception.Message });
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    private async Task RefreshCountAsync(CancellationToken cancellationToken)
    {
        try
        {
            long count = await _store.CountAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            SetStatus(_status with { IndexedFiles = count, LastError = null });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not refresh the index count");
        }
    }

    private async Task MarkActiveSessionsCleanAsync(CancellationToken cancellationToken)
    {
        foreach (ActiveIndexSession session in GetActiveSessionsSnapshot())
        {
            if (session.Volume is not null)
            {
                await _store.MarkSynchronizationStateAsync(
                    session.Root.Id,
                    session.Volume.Id,
                    VolumeIndexState.Ready,
                    true,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task StopActiveMonitorsAsync(CancellationToken cancellationToken)
    {
        ActiveIndexSession[] sessions = GetActiveSessionsSnapshot();
        foreach (ActiveIndexSession session in sessions)
        {
            await session.Monitor.StopAsync(cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(session.Monitor, _primaryMonitor))
            {
                UnsubscribeMonitor(session.Monitor);
                await session.Monitor.DisposeAsync().ConfigureAwait(false);
            }
        }

        lock (_refreshSync)
        {
            _activeSessions.Clear();
        }
        if (_primaryMonitor.IsRunning)
        {
            await _primaryMonitor.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void SubscribeMonitor(IFileChangeMonitor monitor)
    {
        monitor.IndexChanged += OnIndexChanged;
        monitor.RecoveryRequested += OnRecoveryRequested;
    }

    private void UnsubscribeMonitor(IFileChangeMonitor monitor)
    {
        monitor.IndexChanged -= OnIndexChanged;
        monitor.RecoveryRequested -= OnRecoveryRequested;
    }

    private ActiveIndexSession[] GetActiveSessionsSnapshot()
    {
        lock (_refreshSync)
        {
            return _activeSessions.ToArray();
        }
    }

    private bool IsActiveSession(ActiveIndexSession session)
    {
        lock (_refreshSync)
        {
            return _activeSessions.Contains(session);
        }
    }

    private static List<string> NormalizeRoots(IReadOnlyList<string> rootPaths)
    {
        ArgumentNullException.ThrowIfNull(rootPaths);
        var normalized = new List<string>();
        foreach (string rootPath in rootPaths)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                continue;
            }

            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            if (normalized.Any(existing => string.Equals(existing, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (normalized.Any(existing => IsSameOrDescendant(existing, fullPath)))
            {
                continue;
            }

            normalized.RemoveAll(existing => IsSameOrDescendant(fullPath, existing));
            normalized.Add(fullPath);
        }

        return normalized;
    }

    private static bool IsSameOrDescendant(string parent, string candidate)
    {
        if (string.Equals(parent, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string parentWithSeparator = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(parentWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private async Task IgnoreLifetimeCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
    }

    private void SetStatus(IndexStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(this, status);
    }

    private sealed record ActiveIndexSession(
        IndexRoot Root,
        IndexedVolume? Volume,
        IFileChangeMonitor Monitor,
        bool PreferJournal,
        JournalSnapshot? Journal);
}
