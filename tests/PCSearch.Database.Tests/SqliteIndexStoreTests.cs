using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class SqliteIndexStoreTests
{
    [Fact]
    public async Task SearchRanksExactNameBeforePrefixAndPathMatches()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(root.Path, "firebase", "firebase"),
            Metadata(root.Path, "FirebaseManager.kt", "FirebaseManager.kt"),
            Metadata(Path.Combine(root.Path, "firebase-project"), "notes.txt", "notes.txt"),
        ]);
        await store.CompleteScanAsync(root.Id, scan);

        IReadOnlyList<SearchResult> results = await store.SearchAsync("firebase");

        Assert.Equal(3, results.Count);
        Assert.Equal("firebase", results[0].Name);
        Assert.Equal(0, results[0].Rank);
        Assert.Equal("FirebaseManager.kt", results[1].Name);
        Assert.True(results[1].Rank < results[2].Rank);
    }

    [Fact]
    public async Task TrigramAccelerationTracksSubstringUnicodeRenameAndDelete()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        string arabicDirectory = Path.Combine(root.Path, "المشاريع", "عميل-دلتا");

        long firstScan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(
            root.Id,
            firstScan,
            Metadata(arabicDirectory, "prefix-Firebase-📁-invoice.txt", "prefix-Firebase-📁-invoice.txt"));
        await store.CompleteScanAsync(root.Id, firstScan);

        Assert.Single(await store.SearchAsync("base-📁-inv"));
        Assert.Single(await store.SearchAsync("عميل-دلتا"));
        Assert.Single(await store.SearchAsync("pr"));

        long renameScan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(
            root.Id,
            renameScan,
            Metadata(arabicDirectory, "renamed-التقرير-📁.txt", "renamed-التقرير-📁.txt"));
        await store.CompleteScanAsync(root.Id, renameScan);

        Assert.Empty(await store.SearchAsync("base-📁-inv"));
        Assert.Single(await store.SearchAsync("amed-التق"));

        long deleteScan = await store.BeginScanAsync(root.Id);
        await store.CompleteScanAsync(root.Id, deleteScan);

        Assert.Empty(await store.SearchAsync("amed-التق"));
        Assert.Equal(0, await store.CountAsync(root.Id));
    }

    [Fact]
    public async Task CompleteScanRemovesOnlyEntriesNotSeenInLatestSuccessfulScan()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));

        long firstScan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, firstScan,
        [
            Metadata(root.Path, "keep.txt", "keep.txt"),
            Metadata(root.Path, "remove.txt", "remove.txt"),
        ]);
        await store.CompleteScanAsync(root.Id, firstScan);

        long secondScan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, secondScan, Metadata(root.Path, "keep.txt", "keep.txt"));
        await store.CompleteScanAsync(root.Id, secondScan);

        Assert.Single(await store.SearchAsync("keep"));
        Assert.Empty(await store.SearchAsync("remove"));
        Assert.Equal(1, await store.CountAsync(root.Id));
    }

    [Fact]
    public async Task StaleWatcherScanVersionCannotClobberAnActiveReconciliation()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));

        long staleWatcherVersion = await store.BeginScanAsync(root.Id);
        await store.CompleteScanAsync(root.Id, staleWatcherVersion);
        long activeScanVersion = await store.BeginScanAsync(root.Id);

        await store.UpsertAsync(
            root.Id,
            staleWatcherVersion,
            Metadata(root.Path, "created-during-scan.txt", "created-during-scan.txt"));
        await store.UpsertAsync(
            root.Id,
            activeScanVersion,
            Metadata(root.Path, "seen-by-scanner.txt", "seen-by-scanner.txt"));
        await store.UpsertAsync(
            root.Id,
            staleWatcherVersion,
            Metadata(root.Path, "seen-by-scanner.txt", "seen-by-scanner.txt"));

        await store.CompleteScanAsync(root.Id, activeScanVersion);

        Assert.Single(await store.SearchAsync("created-during-scan"));
        Assert.Single(await store.SearchAsync("seen-by-scanner"));
        Assert.Equal(2, await store.CountAsync(root.Id));
    }

    [Fact]
    public async Task DeletePathRemovesDirectoryDescendantsWithoutPrefixCollisions()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        long scan = await store.BeginScanAsync(root.Id);
        string target = Path.Combine(root.Path, "docs_100%");
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(target, "inside.txt", "inside.txt"),
            Metadata(root.Path, "docs_100% copy.txt", "docs_100% copy.txt"),
        ]);
        await store.CompleteScanAsync(root.Id, scan);

        await store.DeletePathAsync(root.Id, target, true);

        Assert.Empty(await store.SearchAsync("inside"));
        Assert.Single(await store.SearchAsync("copy"));
    }

    [Fact]
    public async Task RemovingIndexLocationDeletesOnlyItsIndexAndKeepsOtherRootsAndSourceFiles()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        string firstPath = Path.Combine(folder.Path, "first");
        string secondPath = Path.Combine(folder.Path, "second");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        string firstFile = Path.Combine(firstPath, "remove-from-search.txt");
        string secondFile = Path.Combine(secondPath, "keep-in-search.txt");
        await File.WriteAllTextAsync(firstFile, "source remains");
        await File.WriteAllTextAsync(secondFile, "source remains");

        IndexRoot first = await store.GetOrCreateRootAsync(firstPath);
        IndexRoot second = await store.GetOrCreateRootAsync(secondPath);
        long firstScan = await store.BeginScanAsync(first.Id);
        await store.UpsertAsync(
            first.Id,
            firstScan,
            Metadata(first.Path, "remove-from-search.txt", "remove-from-search.txt") with { ContentNeedsReindex = true });
        await store.CompleteScanAsync(first.Id, firstScan);
        ContentIndexCandidate removedContent = Assert.Single(await store.GetPendingContentAsync([".TXT"], "test-v1"));
        Assert.True(await store.StoreExtractedContentAsync(new ExtractedContent(
            removedContent.ContentKey,
            removedContent.Size,
            removedContent.ModifiedUtc,
            "test-v1",
            "derived-content-must-be-removed")));
        long secondScan = await store.BeginScanAsync(second.Id);
        await store.UpsertAsync(second.Id, secondScan, Metadata(second.Path, "keep-in-search.txt", "keep-in-search.txt"));
        await store.CompleteScanAsync(second.Id, secondScan);

        await store.RemoveRootsAsync([first.Path]);

        IndexRoot remaining = Assert.Single(await store.GetIndexRootsAsync());
        Assert.Equal(second.Id, remaining.Id);
        Assert.Empty(await store.SearchAsync("remove-from-search"));
        Assert.Empty(await store.SearchAsync("derived-content-must-be-removed"));
        Assert.Equal(0, await store.CleanupOrphanedContentAsync());
        Assert.Single(await store.SearchAsync("keep-in-search"));
        Assert.True(File.Exists(firstFile));
        Assert.True(File.Exists(secondFile));
    }

    [Fact]
    public async Task ReplacingIndexLocationsPersistsEveryAdditionBeforeScanningAndRemovesOldRootsAsOneSet()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        string first = Path.Combine(folder.Path, "first");
        string second = Path.Combine(folder.Path, "second");
        string third = Path.Combine(folder.Path, "third");

        await store.EnsureIndexRootsAsync([first, second]);
        Assert.Equal(
            [Path.GetFullPath(first), Path.GetFullPath(second)],
            await store.GetEnabledRootPathsAsync());

        await store.ReplaceIndexRootsAsync([second, third]);

        IReadOnlyList<string> configured = await store.GetEnabledRootPathsAsync();
        Assert.Equal(2, configured.Count);
        Assert.Contains(Path.GetFullPath(second), configured, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFullPath(third), configured, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFullPath(first), configured, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnchangedReconciliationDoesNotQueueExtractedContentAgain()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        string rootPath = Path.Combine(Path.GetPathRoot(folder.Path)!, "PCSearch-Derived-Tests", Guid.NewGuid().ToString("N"));
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        FileMetadata metadata = Metadata(root.Path, "stable.txt", "stable.txt") with
        {
            ContentNeedsReindex = true,
            OcrNeedsReindex = true,
            EmbeddingNeedsReindex = true,
        };

        long firstScan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, firstScan, metadata);
        await store.CompleteScanAsync(root.Id, firstScan);
        ContentIndexCandidate candidate = Assert.Single(await store.GetPendingContentAsync([".TXT"], "test-extractor"));
        Assert.True(await store.MarkContentCurrentAsync(candidate));

        long secondScan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, secondScan, metadata with { LastSeenUtc = metadata.LastSeenUtc.AddMinutes(1) });
        await store.CompleteScanAsync(root.Id, secondScan);

        Assert.Empty(await store.GetPendingContentAsync([".TXT"], "test-extractor"));
    }

    [Fact]
    public async Task DerivedQueuesWaitUntilMetadataScanCompletes()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        string rootPath = Path.Combine(Path.GetPathRoot(folder.Path)!, "PCSearch-Derived-Tests", Guid.NewGuid().ToString("N"));
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        IndexScanSession scan = await store.BeginOrResumeScanAsync(root.Id, root.Path);
        FileMetadata metadata = Metadata(root.Path, "queued.txt", "queued.txt") with { ContentNeedsReindex = true };
        await store.UpsertAsync(root.Id, scan.ScanVersion, metadata);

        Assert.Empty(await store.GetPendingContentAsync([".TXT"], "test-extractor"));

        await store.CompleteScanAsync(root.Id, scan.ScanVersion);
        Assert.Single(await store.GetPendingContentAsync([".TXT"], "test-extractor"));
    }

    [Fact]
    public async Task ExplicitPausePersistsUntilTheScanIsResumed()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        string rootPath = Path.Combine(folder.Path, "files");
        Directory.CreateDirectory(rootPath);
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        IndexScanSession started = await store.BeginOrResumeScanAsync(root.Id, root.Path);

        await store.PauseActiveScanAsync(root.Id, userInitiated: true);
        Assert.True(await store.HasUserPausedScanAsync());

        IndexScanSession resumed = await store.BeginOrResumeScanAsync(root.Id, root.Path);
        Assert.True(resumed.IsResumed);
        Assert.Equal(started.ScanVersion, resumed.ScanVersion);
        Assert.False(await store.HasUserPausedScanAsync());
    }

    private static FileMetadata Metadata(string directory, string name, string relativeName)
    {
        string path = Path.Combine(directory, relativeName);
        DateTime now = DateTime.UtcNow;
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            Path.GetExtension(name).ToUpperInvariant(),
            12,
            now,
            now,
            now,
            FileAttributes.Normal,
            false);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.Tests", Guid.NewGuid().ToString("N"));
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
