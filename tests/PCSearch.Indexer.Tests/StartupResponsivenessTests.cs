using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class StartupResponsivenessTests
{
    [Fact]
    public async Task InitializeAsyncReturnsWithoutBlockingCallerWhileSqliteIsBusy()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "startup.db");
        await using (var seed = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance))
        {
            await seed.InitializeAsync();
        }

        SqliteConnection.ClearAllPools();
        await using var blocker = new SqliteConnection($"Data Source={databasePath}");
        await blocker.OpenAsync();
        await using (SqliteCommand begin = blocker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }

        var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await using var coordinator = new IndexCoordinator(
            store,
            new IdleScanner(),
            new IdleMonitor(),
            NullLogger<IndexCoordinator>.Instance);

        var stopwatch = Stopwatch.StartNew();
        Task initialization = coordinator.InitializeAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"InitializeAsync blocked its caller for {stopwatch.Elapsed.TotalMilliseconds:N0} ms.");
        await Task.Delay(100);
        Assert.False(initialization.IsCompleted);

        await using (SqliteCommand rollback = blocker.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK;";
            await rollback.ExecuteNonQueryAsync();
        }

        await initialization.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class IdleScanner : IFileScanner
    {
        public Task ScanAsync(IndexRoot root, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IndexScanResult> ScanForCheckpointAsync(
            IndexRoot root,
            JournalSnapshot? baseline = null,
            IProgress<IndexProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new IndexScanResult(root.ScanVersion, baseline, false));

        public Task UpsertPathAsync(IndexRoot root, string path, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public bool TryCreateMetadata(string path, out FileMetadata? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class IdleMonitor : IFileChangeMonitor
    {
        public event EventHandler? IndexChanged { add { } remove { } }
        public event EventHandler? RecoveryRequested { add { } remove { } }
        public bool IsRunning => false;
        public Task StartAsync(IndexRootContext root, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.StartupTests", Guid.NewGuid().ToString("N"));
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
