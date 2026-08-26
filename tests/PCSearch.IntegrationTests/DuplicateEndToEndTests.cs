using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Duplicates;
using PCSearch.Indexer;

namespace PCSearch.IntegrationTests;

public sealed class DuplicateEndToEndTests
{
    [Fact(Timeout = 40_000)]
    public async Task DuplicateViewConvergesAfterRenameModifyCreateAndDelete()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string first = Path.Combine(rootPath, "first-copy.txt");
        string second = Path.Combine(rootPath, "second-copy.txt");
        const string shared = "phase-six-exact-payload";
        await File.WriteAllTextAsync(first, shared);
        await File.WriteAllTextAsync(second, shared);

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);

        (string workerDll, string dotnet) = FindWorker();
        var options = new DuplicateHashingOptions(
            workerDll,
            HashTimeout: TimeSpan.FromSeconds(20),
            BackgroundRateLimit: TimeSpan.FromMilliseconds(10),
            WorkerHostPath: dotnet);
        var worker = new DuplicateHashWorkerClient(options);
        var service = new DuplicateHashingService(store, worker, options, NullLogger<DuplicateHashingService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(async () => (await store.GetDuplicateGroupsAsync()).Count == 1);

            string renamed = Path.Combine(rootPath, "renamed-copy.txt");
            File.Move(second, renamed);
            await EventuallyAsync(async () =>
            {
                DuplicateGroup? group = (await store.GetDuplicateGroupsAsync()).SingleOrDefault();
                return group is not null
                    && group.Locations.Any(location => string.Equals(location.FullPath, renamed, StringComparison.OrdinalIgnoreCase))
                    && group.Locations.All(location => !string.Equals(location.FullPath, second, StringComparison.OrdinalIgnoreCase));
            });

            await File.WriteAllTextAsync(renamed, "phase-six-other-payload");
            File.SetLastWriteTimeUtc(renamed, DateTime.UtcNow.AddSeconds(2));
            await EventuallyAsync(async () => (await store.GetDuplicateGroupsAsync()).Count == 0);

            string third = Path.Combine(rootPath, "third-copy.txt");
            await File.WriteAllTextAsync(third, shared);
            await EventuallyAsync(async () =>
            {
                DuplicateGroup? group = (await store.GetDuplicateGroupsAsync()).SingleOrDefault();
                return group is not null
                    && group.Locations.Any(location => string.Equals(location.FullPath, third, StringComparison.OrdinalIgnoreCase));
            });

            File.Delete(third);
            await EventuallyAsync(async () => (await store.GetDuplicateGroupsAsync()).Count == 0);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private static (string WorkerDll, string Dotnet) FindWorker()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        string root = directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
        return (
            Path.Combine(root, "src", "PCSearch.DuplicateWorker", "bin", "Debug", "net10.0-windows", "win-x64", "PCSearch.DuplicateWorker.dll"),
            Path.Combine(root, ".tools", "dotnet", "dotnet.exe"));
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The duplicate index did not converge within ten seconds.");
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.DuplicateIntegration", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
