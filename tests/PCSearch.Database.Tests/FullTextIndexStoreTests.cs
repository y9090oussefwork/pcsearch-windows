using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class FullTextIndexStoreTests
{
    private static readonly string[] SupportedExtensions = [".TXT", ".DOCX", ".PDF"];

    [Fact]
    public async Task FullTextSupportsPhrasePrefixSnippetAndMetadataAuthority()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow;
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertBatchAsync(root.Id, scan,
        [
            Metadata(root.Path, "project-aurora.txt", 31, modified, true),
            Metadata(root.Path, "notes.txt", 42, modified, true),
        ]);
        await store.CompleteScanAsync(root.Id, scan);

        IReadOnlyList<ContentIndexCandidate> pending = await store.GetPendingContentAsync(SupportedExtensions, "test-v1");
        Assert.Equal(2, pending.Count);
        ContentIndexCandidate notes = Assert.Single(pending, item => item.FullPath.EndsWith("notes.txt", StringComparison.Ordinal));
        Assert.True(await store.StoreExtractedContentAsync(new ExtractedContent(
            notes.ContentKey,
            notes.Size,
            notes.ModifiedUtc,
            "test-v1",
            "Read [guide](offline.md) before the annual project aurora review with a distinctive nebula token.")));

        SearchResult phrase = Assert.Single(await store.SearchAsync("\"project aurora\""));
        Assert.Equal(SearchMatchKind.Content, phrase.MatchKind);
        string markedPhrase = $"{SearchSnippetMarkers.MatchStart}project aurora{SearchSnippetMarkers.MatchEnd}";
        Assert.Contains(markedPhrase, phrase.Snippet, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[guide]", phrase.Snippet, StringComparison.Ordinal);
        Assert.Single(await store.SearchAsync("nebul"));

        IReadOnlyList<SearchResult> authority = await store.SearchAsync("project");
        Assert.Equal("project-aurora.txt", authority[0].Name);
        Assert.Equal(SearchMatchKind.Metadata, authority[0].MatchKind);
        Assert.Contains(authority, item => item.Name == "notes.txt" && item.MatchKind == SearchMatchKind.Content);
    }

    [Fact]
    public async Task StaleExtractionCannotReplaceContentAfterSourceChanges()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime originalModified = DateTime.UtcNow.AddMinutes(-2);
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "race.txt", 10, originalModified, true));
        await store.CompleteScanAsync(root.Id, scan);
        ContentIndexCandidate stale = Assert.Single(await store.GetPendingContentAsync(SupportedExtensions, "test-v1"));

        DateTime changedModified = originalModified.AddMinutes(1);
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "race.txt", 20, changedModified, true));
        bool stored = await store.StoreExtractedContentAsync(new ExtractedContent(
            stale.ContentKey,
            stale.Size,
            stale.ModifiedUtc,
            "test-v1",
            "stale-only-token"));

        Assert.False(stored);
        Assert.Empty(await store.SearchAsync("stale-only-token"));
        ContentIndexCandidate current = Assert.Single(await store.GetPendingContentAsync(SupportedExtensions, "test-v1"));
        Assert.Equal(20, current.Size);
        Assert.True(current.RequiresExtraction);
    }

    [Fact]
    public async Task StableIdentityRenameReusesExistingContentWithoutReextraction()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        var descriptor = new VolumeDescriptor("test-volume", "test-guid", "NTFS", "1234", folder.Path, "Test", true, false, false, true);
        IndexedVolume volume = await store.UpsertVolumeAsync(descriptor);
        string rootPath = Path.Combine(folder.Path, "files");
        IndexRoot root = await store.GetOrCreateRootForVolumeAsync(rootPath, volume.Id, folder.Path);
        DateTime modified = DateTime.UtcNow;
        long scan = await store.BeginScanAsync(root.Id);
        FileMetadata original = Metadata(root.Path, "before.txt", 18, modified, true) with { FileReference = "000000000000BEEF" };
        await store.UpsertAsync(root.Id, scan, original);
        await store.CompleteScanAsync(root.Id, scan);
        ContentIndexCandidate candidate = Assert.Single(await store.GetPendingContentAsync(SupportedExtensions, "test-v1"));
        Assert.True(await store.StoreExtractedContentAsync(new ExtractedContent(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            "test-v1",
            "identity-preserved-token")));

        FileMetadata renamed = Metadata(root.Path, "after.txt", 18, modified, false) with { FileReference = original.FileReference };
        await store.ApplyJournalBatchAsync(
            root.Id,
            volume.Id,
            1,
            100,
            [new IndexMutation(IndexMutationKind.Upsert, original.FileReference!, renamed)]);

        SearchResult result = Assert.Single(await store.SearchAsync("identity-preserved-token"));
        Assert.Equal("after.txt", result.Name);
        Assert.Empty(await store.GetPendingContentAsync(SupportedExtensions, "test-v1"));
    }

    private static FileMetadata Metadata(string directory, string name, long size, DateTime modified, bool dirty)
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
            DateTime.UtcNow,
            FileAttributes.Normal,
            false,
            ContentNeedsReindex: dirty);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.FullTextTests", Guid.NewGuid().ToString("N"));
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
