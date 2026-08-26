using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class MultiRootIndexingTests
{
    [Fact]
    public async Task IndexesAndWatchesEverySelectedRoot()
    {
        using var folder = new TemporaryFolder();
        string firstRoot = Path.Combine(folder.Path, "disk-a");
        string secondRoot = Path.Combine(folder.Path, "disk-b");
        Directory.CreateDirectory(firstRoot);
        Directory.CreateDirectory(secondRoot);
        await File.WriteAllTextAsync(Path.Combine(firstRoot, "alpha-اختبار.txt"), "alpha");
        await File.WriteAllTextAsync(Path.Combine(secondRoot, "beta-اختبار.txt"), "beta");

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "multi-root.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var primaryMonitor = new FileChangeMonitor(
            store,
            scanner,
            NullLogger<FileChangeMonitor>.Instance,
            TimeSpan.FromHours(1));
        var monitorFactory = new FileChangeMonitorFactory(store, scanner, NullLoggerFactory.Instance);
        await using var coordinator = new IndexCoordinator(
            store,
            scanner,
            primaryMonitor,
            NullLogger<IndexCoordinator>.Instance,
            monitorFactory: monitorFactory);

        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync([firstRoot, secondRoot]);

        Assert.True(coordinator.Status.IsWatching);
        Assert.Equal(2, coordinator.Status.ActiveRoots?.Count);
        Assert.Single(await coordinator.SearchAsync("alpha-اختبار"));
        Assert.Single(await coordinator.SearchAsync("beta-اختبار"));

        string created = Path.Combine(secondRoot, "live-created-ملف.txt");
        await File.WriteAllTextAsync(created, "created");
        await WaitUntilAsync(async () => (await coordinator.SearchAsync("live-created")).Count == 1);

        string renamed = Path.Combine(secondRoot, "live-renamed-ملف.txt");
        File.Move(created, renamed);
        await WaitUntilAsync(async () =>
            (await coordinator.SearchAsync("live-created")).Count == 0
            && (await coordinator.SearchAsync("live-renamed")).Count == 1);

        File.Delete(renamed);
        await WaitUntilAsync(async () => (await coordinator.SearchAsync("live-renamed")).Count == 0);

        await coordinator.StopWatchingAsync();
        Assert.False(coordinator.Status.IsWatching);
        Assert.Null(coordinator.Status.ActiveRoot);
        Assert.Empty(coordinator.Status.ActiveRoots!);
    }

    [Fact(Timeout = 10_000)]
    public async Task PersistsEverySelectedRootBeforeTheFirstScanCanBeCancelled()
    {
        using var folder = new TemporaryFolder();
        string firstRoot = Path.Combine(folder.Path, "disk-a");
        string secondRoot = Path.Combine(folder.Path, "disk-b");
        Directory.CreateDirectory(firstRoot);
        Directory.CreateDirectory(secondRoot);
        var store = new SqliteIndexStore(Path.Combine(folder.Path, "persist-before-scan.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new BlockingScanner();
        var primaryMonitor = new RecordingMonitor();
        await using var coordinator = new IndexCoordinator(
            store,
            scanner,
            primaryMonitor,
            NullLogger<IndexCoordinator>.Instance,
            monitorFactory: new RecordingMonitorFactory());
        await coordinator.InitializeAsync();
        using var cancellation = new CancellationTokenSource();

        Task indexing = coordinator.IndexAndWatchAsync([firstRoot, secondRoot], cancellationToken: cancellation.Token);
        await scanner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => indexing);

        IReadOnlyList<string> saved = await coordinator.GetSavedRootPathsAsync();
        Assert.Equal(2, saved.Count);
        Assert.Contains(Path.GetFullPath(firstRoot), saved, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFullPath(secondRoot), saved, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition())
        {
            await Task.Delay(100, timeout.Token);
        }
    }

    private sealed class BlockingScanner : IFileScanner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ScanAsync(
            IndexRoot root,
            IProgress<IndexProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _ = await ScanForCheckpointAsync(root, null, progress, cancellationToken);

        public async Task<IndexScanResult> ScanForCheckpointAsync(
            IndexRoot root,
            JournalSnapshot? baseline = null,
            IProgress<IndexProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocking test scan should only finish through cancellation.");
        }

        public Task UpsertPathAsync(IndexRoot root, string path, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public bool TryCreateMetadata(string path, out FileMetadata? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class RecordingMonitor : IFileChangeMonitor
    {
        public event EventHandler? IndexChanged { add { } remove { } }
        public event EventHandler? RecoveryRequested { add { } remove { } }
        public bool IsRunning { get; private set; }

        public Task StartAsync(IndexRootContext root, CancellationToken cancellationToken = default)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingMonitorFactory : IFileChangeMonitorFactory
    {
        public IFileChangeMonitor Create() => new RecordingMonitor();
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.MultiRootTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
