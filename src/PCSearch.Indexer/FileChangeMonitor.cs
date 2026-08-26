using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Indexer;

public sealed class FileChangeMonitor : IFileChangeMonitor
{
    public const int QueueCapacity = 8192;
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(175);
    private readonly IIndexStore _store;
    private readonly IFileScanner _scanner;
    private readonly ILogger<FileChangeMonitor> _logger;
    private readonly TimeSpan _reconciliationInterval;
    private readonly bool _enablePerformanceMetrics;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _runCancellation;
    private Channel<FileChange>? _changes;
    private Task? _worker;
    private IndexRootContext? _root;
    private int _queueOverflowed;
    private readonly object _queueMetricsSync = new();
    private long _pendingEvents;
    private long _peakPendingEvents;
    private long _totalEnqueuedEvents;
    private long _droppedEvents;
    private long _maximumCoalescedBatch;
    private long _reconciliationRequests;

    public FileChangeMonitor(
        IIndexStore store,
        IFileScanner scanner,
        ILogger<FileChangeMonitor> logger,
        TimeSpan? reconciliationInterval = null,
        bool enablePerformanceMetrics = false)
    {
        _store = store;
        _scanner = scanner;
        _logger = logger;
        _reconciliationInterval = reconciliationInterval ?? TimeSpan.FromMinutes(15);
        _enablePerformanceMetrics = enablePerformanceMetrics;
    }

    public event EventHandler? IndexChanged;
    public event EventHandler? RecoveryRequested;

    public bool IsRunning => _watcher?.EnableRaisingEvents == true;

    public FileChangeMonitorMetrics GetMetrics()
    {
        lock (_queueMetricsSync)
        {
            return new FileChangeMonitorMetrics(
                QueueCapacity,
                _pendingEvents,
                _peakPendingEvents,
                _totalEnqueuedEvents,
                _droppedEvents,
                _maximumCoalescedBatch,
                _reconciliationRequests);
        }
    }

    public async Task StartAsync(IndexRootContext root, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(root.Path))
        {
            throw new DirectoryNotFoundException(root.Path);
        }

        await StopAsync(cancellationToken).ConfigureAwait(false);
        _root = root;
        Interlocked.Exchange(ref _queueOverflowed, 0);
        _changes = Channel.CreateBounded<FileChange>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        cancellationToken.ThrowIfCancellationRequested();
        _runCancellation = new CancellationTokenSource();

        _watcher = new FileSystemWatcher(root.Path)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite
                | NotifyFilters.Size
                | NotifyFilters.CreationTime,
        };
        _watcher.Created += OnCreated;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnDeleted;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;

        CancellationToken runToken = _runCancellation.Token;
        _worker = Task.WhenAll(ProcessChangesAsync(runToken), QueuePeriodicReconciliationAsync(runToken));
        _watcher.EnableRaisingEvents = true;
        _logger.LogInformation("Watching filesystem changes under {RootPath}", root.Path);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        FileSystemWatcher? watcher = _watcher;
        _watcher = null;
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnCreated;
            watcher.Changed -= OnChanged;
            watcher.Deleted -= OnDeleted;
            watcher.Renamed -= OnRenamed;
            watcher.Error -= OnError;
            watcher.Dispose();
        }

        if (_runCancellation is not null)
        {
            await _runCancellation.CancelAsync().ConfigureAwait(false);
        }

        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_runCancellation?.IsCancellationRequested == true)
            {
            }
        }

        _worker = null;
        _runCancellation?.Dispose();
        _runCancellation = null;
        _changes = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void OnCreated(object sender, FileSystemEventArgs args) => Queue(new FileChange(ChangeKind.Upsert, args.FullPath));
    private void OnChanged(object sender, FileSystemEventArgs args) => Queue(new FileChange(ChangeKind.Upsert, args.FullPath));
    private void OnDeleted(object sender, FileSystemEventArgs args) => Queue(new FileChange(ChangeKind.Delete, args.FullPath));
    private void OnRenamed(object sender, RenamedEventArgs args) => Queue(new FileChange(ChangeKind.Rename, args.FullPath, args.OldFullPath));
    private void OnError(object sender, ErrorEventArgs args)
    {
        _logger.LogWarning(args.GetException(), "Filesystem watcher reported an overflow or device error; scheduling reconciliation");
        Queue(new FileChange(ChangeKind.Reconcile, _root?.Path ?? string.Empty));
    }

    internal void SimulateWatcherOverflowForTesting()
    {
        Interlocked.Exchange(ref _queueOverflowed, 1);
        Queue(new FileChange(ChangeKind.Reconcile, _root?.Path ?? string.Empty));
    }

    private void Queue(FileChange change)
    {
        Channel<FileChange>? channel = _changes;
        if (channel is null)
        {
            return;
        }

        if (!_enablePerformanceMetrics)
        {
            if (channel.Writer.TryWrite(change))
            {
                return;
            }
        }
        else lock (_queueMetricsSync)
        {
            if (channel.Writer.TryWrite(change))
            {
                _pendingEvents++;
                _totalEnqueuedEvents++;
                _peakPendingEvents = Math.Max(_peakPendingEvents, _pendingEvents);
                return;
            }

            _droppedEvents++;
        }

        if (Interlocked.Exchange(ref _queueOverflowed, 1) == 0)
        {
            _logger.LogWarning("Filesystem event queue is full; scheduling reconciliation");
        }
    }

    private async Task ProcessChangesAsync(CancellationToken cancellationToken)
    {
        Channel<FileChange> channel = _changes ?? throw new InvalidOperationException("Monitor is not initialized.");
        while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var coalesced = new Dictionary<string, FileChange>(StringComparer.OrdinalIgnoreCase);
            Drain(channel.Reader, coalesced);
            await Task.Delay(DebounceWindow, cancellationToken).ConfigureAwait(false);
            Drain(channel.Reader, coalesced);
            if (_enablePerformanceMetrics) lock (_queueMetricsSync)
            {
                _maximumCoalescedBatch = Math.Max(_maximumCoalescedBatch, coalesced.Count);
            }

            if (Interlocked.Exchange(ref _queueOverflowed, 0) == 1
                || coalesced.Values.Any(change => change.Kind == ChangeKind.Reconcile))
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            IndexRoot root = await GetCurrentRootAsync(cancellationToken).ConfigureAwait(false);
            foreach (FileChange change in coalesced.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    switch (change.Kind)
                    {
                        case ChangeKind.Rename:
                            // Resolve the new identity first so same-volume moves preserve the indexed row
                            // and future derived-state flags. The old path cleanup is then idempotent.
                            await _scanner.UpsertPathAsync(root, change.Path, cancellationToken).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(change.OldPath))
                            {
                                await _store.DeletePathAsync(root.Id, change.OldPath, true, cancellationToken).ConfigureAwait(false);
                            }
                            break;
                        case ChangeKind.Delete:
                            await _store.DeletePathAsync(root.Id, change.Path, true, cancellationToken).ConfigureAwait(false);
                            break;
                        case ChangeKind.Upsert:
                            await _scanner.UpsertPathAsync(root, change.Path, cancellationToken).ConfigureAwait(false);
                            break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(exception, "Filesystem change became stale for {Path}", change.Path);
                }
            }

            IndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task QueuePeriodicReconciliationAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_reconciliationInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            Queue(new FileChange(ChangeKind.Reconcile, _root?.Path ?? string.Empty));
        }
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (_enablePerformanceMetrics) lock (_queueMetricsSync)
        {
            _reconciliationRequests++;
        }

        IndexRoot root = await GetCurrentRootAsync(cancellationToken).ConfigureAwait(false);
        if (_root?.PreferJournalRecovery == true)
        {
            _logger.LogInformation("Requesting USN recovery for {RootPath}", root.Path);
            RecoveryRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        _logger.LogInformation("Starting safety reconciliation for {RootPath}", root.Path);
        await _scanner.ScanAsync(root, cancellationToken: cancellationToken).ConfigureAwait(false);
        IndexChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<IndexRoot> GetCurrentRootAsync(CancellationToken cancellationToken)
    {
        IndexRootContext context = _root ?? throw new InvalidOperationException("Monitor has no active root.");
        return await _store.GetOrCreateRootAsync(context.Path, cancellationToken).ConfigureAwait(false);
    }

    private void Drain(ChannelReader<FileChange> reader, IDictionary<string, FileChange> changes)
    {
        while (reader.TryRead(out FileChange? change))
        {
            if (_enablePerformanceMetrics) lock (_queueMetricsSync)
            {
                _pendingEvents = Math.Max(0, _pendingEvents - 1);
            }

            string key = change.Kind == ChangeKind.Reconcile ? "*RECONCILE*" : change.Path;
            if (changes.TryGetValue(key, out FileChange? existing)
                && existing.Kind == ChangeKind.Rename
                && change.Kind == ChangeKind.Upsert)
            {
                continue;
            }

            changes[key] = change;
        }
    }

    private enum ChangeKind
    {
        Upsert,
        Delete,
        Rename,
        Reconcile,
    }

    private sealed record FileChange(ChangeKind Kind, string Path, string? OldPath = null);
}

public sealed record FileChangeMonitorMetrics(
    int QueueCapacity,
    long PendingEvents,
    long PeakPendingEvents,
    long TotalEnqueuedEvents,
    long DroppedEvents,
    long MaximumCoalescedBatch,
    long ReconciliationRequests);
