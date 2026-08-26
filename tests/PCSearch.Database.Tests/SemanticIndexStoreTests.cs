using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class SemanticIndexStoreTests
{
    [Fact]
    public async Task SemanticChunksRoundTripAndReturnBestChunkPerFile()
    {
        using var folder = new TemporaryFolder();
        await using var store = await CreateStoreAsync(folder.Path, "manual.txt", "renewable solar energy for homes");

        SemanticIndexCandidate candidate = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));
        SemanticStoreResult stored = await store.StoreSemanticEmbeddingsAsync(new SemanticEmbeddingDocument(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            "HASH-A",
            "semantic-v1",
            [
                new SemanticChunkInput(0, 0, 15, "solar energy guide", UnitVector(0)),
                new SemanticChunkInput(1, 16, 35, "home battery notes", UnitVector(1)),
            ]));

        Assert.True(stored.Stored);
        Assert.Empty(stored.RemovedChunkIds);
        Assert.Equal(2, stored.AddedChunks.Count);
        Assert.Empty(await store.GetPendingSemanticAsync("semantic-v1"));
        Assert.Equal(2, (await store.ReadSemanticChunksAsync()).Count);

        SearchResult result = Assert.Single(await store.GetSemanticResultsAsync([
            new SemanticChunkMatch(stored.AddedChunks[0].Id, 0.88f),
            new SemanticChunkMatch(stored.AddedChunks[1].Id, 0.81f),
        ]));
        Assert.Equal(SearchMatchKind.Semantic, result.MatchKind);
        Assert.Equal("solar energy guide", result.Snippet);
    }

    [Fact]
    public async Task StaleEmbeddingIsRejectedAndReplacementRemovesOldChunks()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "index.db");
        await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow.AddMinutes(-2);
        long scan = await store.BeginScanAsync(root.Id);
        FileMetadata original = Metadata(root.Path, "changing.txt", 40, modified);
        await store.UpsertAsync(root.Id, scan, original);
        await store.CompleteScanAsync(root.Id, scan);
        await store.StoreExtractedContentAsync(new ExtractedContent(
            Assert.Single(await store.GetPendingContentAsync([".TXT"], "content-v1")).ContentKey,
            40,
            modified,
            "content-v1",
            "initial semantic body"));
        SemanticIndexCandidate stale = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));

        DateTime changed = modified.AddMinutes(1);
        await store.UpsertAsync(root.Id, scan, original with
        {
            Size = 55,
            ModifiedUtc = changed,
            ContentNeedsReindex = true,
            EmbeddingNeedsReindex = true,
        });
        SemanticStoreResult rejected = await store.StoreSemanticEmbeddingsAsync(new SemanticEmbeddingDocument(
            stale.ContentKey,
            stale.Size,
            stale.ModifiedUtc,
            "STALE",
            "semantic-v1",
            [new SemanticChunkInput(0, 0, 7, "stale", UnitVector(0))]));
        Assert.False(rejected.Stored);

        ContentIndexCandidate content = Assert.Single(await store.GetPendingContentAsync([".TXT"], "content-v1"));
        await store.StoreExtractedContentAsync(new ExtractedContent(
            content.ContentKey, content.Size, content.ModifiedUtc, "content-v1", "replacement semantic body"));
        SemanticIndexCandidate current = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));
        SemanticStoreResult first = await store.StoreSemanticEmbeddingsAsync(Document(current, "HASH-B", 1));
        Assert.True(first.Stored);

        await store.StoreExtractedContentAsync(new ExtractedContent(
            content.ContentKey, content.Size, content.ModifiedUtc, "content-v2", "replacement semantic body plus detail"));
        SemanticIndexCandidate refreshed = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));
        SemanticStoreResult replacement = await store.StoreSemanticEmbeddingsAsync(Document(refreshed, "HASH-C", 2));
        Assert.True(replacement.Stored);
        Assert.Equal(first.AddedChunks.Select(static chunk => chunk.Id), replacement.RemovedChunkIds);
        Assert.Single(await store.ReadSemanticChunksAsync());
    }

    [Fact]
    public async Task FailureDoesNotRetryUnchangedSourceButNewModelDoes()
    {
        using var folder = new TemporaryFolder();
        await using var store = await CreateStoreAsync(folder.Path, "failure.txt", "semantic failure source");
        SemanticIndexCandidate candidate = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));

        SemanticStoreResult failure = await store.RecordSemanticFailureAsync(
            candidate,
            "semantic-v1",
            "HASH-FAIL",
            "model_integrity_failed");

        Assert.True(failure.Stored);
        Assert.Empty(await store.GetPendingSemanticAsync("semantic-v1"));
        Assert.Single(await store.GetPendingSemanticAsync("semantic-v2"));
        Assert.Empty(await store.ReadSemanticChunksAsync());
    }

    private static async Task<SqliteIndexStore> CreateStoreAsync(string basePath, string name, string content)
    {
        var store = new SqliteIndexStore(Path.Combine(basePath, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(basePath, "files"));
        DateTime modified = DateTime.UtcNow;
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, name, content.Length, modified));
        await store.CompleteScanAsync(root.Id, scan);
        ContentIndexCandidate candidate = Assert.Single(await store.GetPendingContentAsync([".TXT"], "content-v1"));
        Assert.True(await store.StoreExtractedContentAsync(new ExtractedContent(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "content-v1", content)));
        return store;
    }

    private static SemanticEmbeddingDocument Document(SemanticIndexCandidate candidate, string hash, int axis) => new(
        candidate.ContentKey,
        candidate.Size,
        candidate.ModifiedUtc,
        hash,
        "semantic-v1",
        [new SemanticChunkInput(0, 0, candidate.SourceText.Length, candidate.SourceText, UnitVector(axis))]);

    private static float[] UnitVector(int axis)
    {
        var vector = new float[384];
        vector[axis] = 1;
        return vector;
    }

    private static FileMetadata Metadata(string directory, string name, long size, DateTime modified)
    {
        string path = Path.Combine(directory, name);
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            ".TXT",
            size,
            modified,
            modified,
            DateTime.UtcNow,
            FileAttributes.Normal,
            false,
            ContentNeedsReindex: true,
            EmbeddingNeedsReindex: true);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.SemanticDatabaseTests", Guid.NewGuid().ToString("N"));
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
