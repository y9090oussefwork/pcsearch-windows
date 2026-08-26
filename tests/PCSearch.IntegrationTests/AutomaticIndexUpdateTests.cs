using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.IntegrationTests;

public sealed class AutomaticIndexUpdateTests
{
    [Fact(Timeout = 20_000)]
    public async Task WatcherTracksCreateRenameAndDeleteWithoutAFullRestart()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string initialFile = Path.Combine(rootPath, "existing-report.txt");
        await File.WriteAllTextAsync(initialFile, "metadata only");

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);
        Assert.Single(await coordinator.SearchAsync("existing-report"));

        string createdFile = Path.Combine(rootPath, "ملف جديد.txt");
        await File.WriteAllTextAsync(createdFile, "not searchable by content");
        await EventuallyAsync(async () => (await coordinator.SearchAsync("ملف جديد")).Count == 1);

        string renamedFile = Path.Combine(rootPath, "renamed-invoice.txt");
        File.Move(createdFile, renamedFile);
        await EventuallyAsync(async () =>
            (await coordinator.SearchAsync("renamed-invoice")).Count == 1
            && (await coordinator.SearchAsync("ملف جديد")).Count == 0);

        File.Delete(renamedFile);
        await EventuallyAsync(async () => (await coordinator.SearchAsync("renamed-invoice")).Count == 0);
    }

    [Fact(Timeout = 20_000)]
    public async Task WatcherTracksDirectoryTreeMoveWithoutStaleDescendants()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        string oldDirectory = Path.Combine(rootPath, "OldName", "nested");
        Directory.CreateDirectory(oldDirectory);
        await File.WriteAllTextAsync(Path.Combine(oldDirectory, "tree-child.txt"), "metadata");
        await using IndexCoordinator coordinator = await CreateCoordinatorAsync(folder.Path, rootPath);

        string newDirectory = Path.Combine(rootPath, "NewName");
        Directory.Move(Path.Combine(rootPath, "OldName"), newDirectory);

        await EventuallyAsync(async () =>
        {
            IReadOnlyList<SearchResult> children = await coordinator.SearchAsync("tree-child");
            return children.Count == 1
                && children[0].FullPath.Contains("NewName", StringComparison.Ordinal)
                && (await coordinator.SearchAsync("OldName")).Count == 0;
        });
    }

    [Fact(Timeout = 20_000)]
    public async Task WatcherConvergesAfterAtomicSaveReplacement()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string document = Path.Combine(rootPath, "document.txt");
        await File.WriteAllTextAsync(document, "old");
        await using IndexCoordinator coordinator = await CreateCoordinatorAsync(folder.Path, rootPath);

        string temporary = Path.Combine(rootPath, "document.tmp");
        await File.WriteAllTextAsync(temporary, "new");
        File.Delete(document);
        File.Move(temporary, document);

        await EventuallyAsync(async () =>
            (await coordinator.SearchAsync("document.txt")).Count == 1
            && (await coordinator.SearchAsync("document.tmp")).Count == 0);
    }

    [Fact(Timeout = 20_000)]
    public async Task WatcherTracksMoveBetweenDirectoriesAndCaseChange()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        string sourceDirectory = Path.Combine(rootPath, "source");
        string targetDirectory = Path.Combine(rootPath, "target");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "case-file.txt");
        await File.WriteAllTextAsync(source, "move");
        await using IndexCoordinator coordinator = await CreateCoordinatorAsync(folder.Path, rootPath);

        string target = Path.Combine(targetDirectory, "Case-File.txt");
        File.Move(source, target);

        await EventuallyAsync(async () =>
        {
            SearchResult result = Assert.Single(await coordinator.SearchAsync("Case-File"));
            return string.Equals(result.FullPath, target, StringComparison.Ordinal)
                && !File.Exists(source);
        });
    }

    private static async Task<IndexCoordinator> CreateCoordinatorAsync(string basePath, string rootPath)
    {
        var store = new SqliteIndexStore(Path.Combine(basePath, "data", $"{Guid.NewGuid():N}.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);
        return coordinator;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(6))
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The filesystem change did not reach the index within six seconds.");
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.IntegrationTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
