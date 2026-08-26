using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class SmartCollectionIndexStoreTests
{
    [Fact]
    public async Task CollectionsUseIndexedMetadataForTypesAgeAndSize()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        DateTime now = new(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "Test"));
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(root.Path, "report.docx", 120, now.AddDays(-2)),
            Metadata(root.Path, "Screenshot 2026-08-24.png", 300, now.AddHours(-1)),
            Metadata(root.Path, "movie.mp4", 2L * 1024 * 1024 * 1024, now.AddDays(-3)),
            Metadata(root.Path, "archive.iso", 800L * 1024 * 1024, now.AddDays(-500)),
            Metadata(root.Path, "mystery.blobx", 42, now.AddDays(-10)),
            DirectoryMetadata(root.Path, "Media", now.AddDays(-1)),
            Metadata(Path.Combine(root.Path, "Media"), "nested.bin", 1536L * 1024 * 1024, now.AddDays(-1)),
        ]);
        await store.CompleteScanAsync(root.Id, scan);

        Dictionary<SmartCollectionKind, SmartCollectionSummary> summaries = (await store
                .GetSmartCollectionSummariesAsync(now))
            .ToDictionary(static summary => summary.Kind);

        Assert.Equal(1, summaries[SmartCollectionKind.Documents].ItemCount);
        Assert.Equal(1, summaries[SmartCollectionKind.Images].ItemCount);
        Assert.Equal(1, summaries[SmartCollectionKind.Screenshots].ItemCount);
        Assert.Equal(1, summaries[SmartCollectionKind.Videos].ItemCount);
        Assert.Equal(3, summaries[SmartCollectionKind.LargeFiles].ItemCount);
        Assert.Equal(1, summaries[SmartCollectionKind.OldLargeFiles].ItemCount);
        Assert.Equal(2, summaries[SmartCollectionKind.Unsorted].ItemCount);
        IReadOnlyList<SearchResult> large = await store.GetSmartCollectionResultsAsync(
            SmartCollectionKind.LargeFiles,
            "Media",
            utcNow: now);
        SearchResult folderResult = Assert.Single(large, static result => result.IsDirectory);
        Assert.Equal("Media", folderResult.Name);
        Assert.Equal(1536L * 1024 * 1024, folderResult.Size);
        Assert.NotNull(folderResult.Snippet);
        Assert.Contains("no disk rescan", folderResult.Snippet, StringComparison.Ordinal);
        Assert.Equal("Screenshot 2026-08-24.png", Assert.Single(await store.GetSmartCollectionResultsAsync(
            SmartCollectionKind.Screenshots,
            "2026",
            utcNow: now)).Name);
    }

    [Fact]
    public async Task DuplicatePipelineHashesOnlyCandidateTiersAndDoesNotCountHardLinksTwice()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexedVolume volume = await store.UpsertVolumeAsync(new VolumeDescriptor(
            "phase6-volume", "phase6-guid", "NTFS", "6000", folder.Path, "Phase6", true, false, false, true));
        IndexRoot root = await store.GetOrCreateRootForVolumeAsync(Path.Combine(folder.Path, "Test"), volume.Id, folder.Path);
        DateTime modified = new(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(root.Path, "copy-a.bin", 100, modified, "AA"),
            Metadata(root.Path, "hard-link-a.bin", 100, modified, "AA"),
            Metadata(root.Path, "copy-b.bin", 100, modified, "BB"),
            Metadata(root.Path, "same-size-different.bin", 100, modified, "CC"),
        ]);
        await store.CompleteScanAsync(root.Id, scan);

        DuplicateHashCandidate[] quick = (await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Quick, 10)).ToArray();
        Assert.Equal(3, quick.Length);
        DuplicateHashCandidate physicalA = quick.Single(candidate => candidate.ContentKey.EndsWith(":AA", StringComparison.Ordinal));
        DuplicateHashCandidate physicalB = quick.Single(candidate => candidate.ContentKey.EndsWith(":BB", StringComparison.Ordinal));
        DuplicateHashCandidate different = quick.Single(candidate => candidate.ContentKey.EndsWith(":CC", StringComparison.Ordinal));
        await StoreAsync(store, physicalA, "QUICK-SAME");
        await StoreAsync(store, physicalB, "QUICK-SAME");
        await StoreAsync(store, different, "QUICK-DIFFERENT");

        DuplicateHashCandidate[] full = (await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Full, 10)).ToArray();
        Assert.Equal(2, full.Length);
        foreach (DuplicateHashCandidate candidate in full)
        {
            await StoreAsync(store, candidate, "FULL-SAME");
        }

        DuplicateGroup group = Assert.Single(await store.GetDuplicateGroupsAsync());
        Assert.Equal(2, group.PhysicalCopyCount);
        Assert.Equal(100, group.ReclaimableBytes);
        Assert.Equal(3, group.Locations.Count);
        Assert.Contains(group.Locations, result => result.Name == "hard-link-a.bin");

        IReadOnlyList<SearchResult> duplicateView = await store.GetSmartCollectionResultsAsync(SmartCollectionKind.Duplicates);
        Assert.Equal(3, duplicateView.Count);
        Assert.All(duplicateView, result => Assert.Contains("100 B reclaimable", result.Snippet, StringComparison.Ordinal));

        await store.MarkMissingVolumesOfflineAsync([]);
        IReadOnlyList<SearchResult> offline = await store.GetSmartCollectionResultsAsync(SmartCollectionKind.OfflineDrives);
        Assert.Equal(4, offline.Count);
        Assert.All(offline, static result => Assert.True(result.IsOffline));
    }

    [Fact]
    public async Task ModifiedSourceInvalidatesItsExactDuplicateWithoutDeletingCachedRows()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "Test"));
        DateTime first = new(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(root.Path, "a.bin", 50, first),
            Metadata(root.Path, "b.bin", 50, first),
        ]);
        await store.CompleteScanAsync(root.Id, scan);
        foreach (DuplicateHashCandidate candidate in await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Quick, 10))
        {
            await StoreAsync(store, candidate, "Q");
        }

        foreach (DuplicateHashCandidate candidate in await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Full, 10))
        {
            await StoreAsync(store, candidate, "F");
        }

        Assert.Single(await store.GetDuplicateGroupsAsync());
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "b.bin", 50, first.AddMinutes(1)));
        Assert.Empty(await store.GetDuplicateGroupsAsync());
        Assert.Contains(
            await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Quick, 10),
            candidate => candidate.FullPath.EndsWith("b.bin", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<bool> StoreAsync(SqliteIndexStore store, DuplicateHashCandidate candidate, string hash) =>
        store.StoreDuplicateHashAsync(new DuplicateHashResult(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            candidate.HashKind,
            hash,
            DateTime.UtcNow));

    private static FileMetadata Metadata(
        string directory,
        string name,
        long size,
        DateTime modified,
        string? fileReference = null)
    {
        string path = Path.Combine(directory, name);
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            Path.GetExtension(name).ToUpperInvariant(),
            size,
            modified,
            modified,
            modified,
            FileAttributes.Normal,
            false,
            fileReference);
    }

    private static FileMetadata DirectoryMetadata(string parent, string name, DateTime modified)
    {
        string path = Path.Combine(parent, name);
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            string.Empty,
            0,
            modified,
            modified,
            modified,
            FileAttributes.Directory,
            true);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.CollectionTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
