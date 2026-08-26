using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class ExclusionTests
{
    [Fact]
    public async Task ScannerNeverIndexesItsOwnDatabaseDirectory()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        string dataPath = Path.Combine(rootPath, "PCSearch-data");
        Directory.CreateDirectory(dataPath);
        await File.WriteAllTextAsync(Path.Combine(rootPath, "visible.txt"), "visible");
        string databasePath = Path.Combine(dataPath, "pcsearch.db");
        await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(
            store,
            NullLogger<FileSystemScanner>.Instance,
            new IndexExclusionPolicy([dataPath]));

        await scanner.ScanAsync(root);

        Assert.Single(await store.SearchAsync("visible"));
        Assert.Empty(await store.SearchAsync("pcsearch.db"));
        Assert.Empty(await store.SearchAsync("PCSearch-data"));
        Assert.Equal(1, await store.CountAsync(root.Id));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.ExclusionTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
