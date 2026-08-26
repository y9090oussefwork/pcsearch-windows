using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class WatcherOverflowTests
{
    [Fact(Timeout = 10_000)]
    public async Task OverflowRequestsJournalRecoveryInsteadOfBlindFullScan()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        await using var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromHours(1));
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.RecoveryRequested += (_, _) => requested.TrySetResult();
        await monitor.StartAsync(new PCSearch.Core.Services.IndexRootContext(root.Id, root.Path, root.ScanVersion, true));

        monitor.SimulateWatcherOverflowForTesting();
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(requested.Task.IsCompletedSuccessfully);
        Assert.Equal(0, await store.GetFullScanCountAsync(root.Id));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.OverflowTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
