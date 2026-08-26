using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Content;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Windows.Ntfs;

namespace PCSearch.IntegrationTests;

public sealed class FullTextEndToEndTests
{
    [Fact(Timeout = 30_000)]
    public async Task RealFolderContentAutomaticallyIndexesChangesAndDeletes()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string document = Path.Combine(rootPath, "ordinary-name.txt");
        await File.WriteAllTextAsync(document, "first-hidden-content-token");

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(
            store,
            NullLogger<FileSystemScanner>.Instance,
            identityProvider: new WindowsFileIdentityProvider());
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);

        var options = new ContentIndexingOptions(
            FindWorker(),
            ExtractionTimeout: TimeSpan.FromSeconds(10),
            MaximumConcurrency: 1);
        await using var client = new ContentWorkerClient(options);
        var service = new ContentIndexingService(
            store,
            client,
            options,
            NullLogger<ContentIndexingService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(async () =>
            {
                SearchResult? result = (await coordinator.SearchAsync("first-hidden-content-token")).SingleOrDefault();
                return result?.MatchKind == SearchMatchKind.Content && result.Snippet is not null;
            });

            await File.WriteAllTextAsync(document, "second-updated-content-token");
            await EventuallyAsync(async () =>
                (await coordinator.SearchAsync("first-hidden-content-token")).Count == 0
                && (await coordinator.SearchAsync("second-updated-content-token")).Count == 1);

            File.Delete(document);
            await EventuallyAsync(async () => (await coordinator.SearchAsync("second-updated-content-token")).Count == 0);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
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

            await Task.Delay(100);
        }

        Assert.Fail("The full-text index did not converge within ten seconds.");
    }

    private static string FindWorker()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        string path = Path.Combine(directory.FullName, "src", "PCSearch.ContentWorker", "bin", "Debug", "net10.0-windows", "PCSearch.ContentWorker.exe");
        Assert.True(File.Exists(path));
        return path;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.FullTextIntegration", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
