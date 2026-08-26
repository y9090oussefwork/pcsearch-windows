using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class IndexVerificationTests
{
    [Fact]
    public async Task VerificationReportsFilesystemDriftAndReturnsCleanAfterReconciliation()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string stale = Path.Combine(rootPath, "stale.txt");
        await File.WriteAllTextAsync(stale, "stale");
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var verifier = new IndexVerificationService(store);
        await scanner.ScanAsync(root);
        Assert.True((await verifier.VerifyAsync(root)).IsConsistent);

        File.Delete(stale);
        string missing = Path.Combine(rootPath, "missing-😀.txt");
        await File.WriteAllTextAsync(missing, "new");
        IndexVerificationReport drift = await verifier.VerifyAsync(root);
        Assert.Contains(stale, drift.ExtraPaths);
        Assert.Contains(missing, drift.MissingPaths);

        await scanner.ScanAsync(await store.GetOrCreateRootAsync(rootPath));
        Assert.True((await verifier.VerifyAsync(root)).IsConsistent);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.VerificationTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
