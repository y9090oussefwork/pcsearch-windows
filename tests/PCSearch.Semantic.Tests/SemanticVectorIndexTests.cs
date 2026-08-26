using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Semantic;

namespace PCSearch.Semantic.Tests;

public sealed class SemanticVectorIndexTests
{
    [Fact]
    public async Task EmptyIndexPersistsAndCorruptIndexRebuildsFromDatabase()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "index.db");
        string vectorPath = Path.Combine(folder.Path, "semantic.hnsw");
        await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        SemanticIndexingOptions options = Options(vectorPath);

        await using (var empty = new SemanticVectorIndex(store, options))
        {
            await empty.EnsureInitializedAsync();
            Assert.Equal(0, empty.Count);
            Assert.Empty(await empty.SearchAsync(UnitVector(0), 10));
        }
        Assert.True(File.Exists(vectorPath));

        SemanticStoreResult stored = await AddSemanticDocumentAsync(store, folder.Path);
        await using (var index = new SemanticVectorIndex(store, options))
        {
            await index.EnsureInitializedAsync();
            await index.ApplyAsync(stored);
            SemanticChunkMatch match = Assert.Single(await index.SearchAsync(UnitVector(4), 10));
            Assert.Equal(stored.AddedChunks[0].Id, match.ChunkId);
            Assert.InRange(match.Similarity, 0.999f, 1.001f);
        }

        await File.WriteAllTextAsync(vectorPath, "corrupt-index");
        await using var rebuilt = new SemanticVectorIndex(store, options);
        await rebuilt.EnsureInitializedAsync();
        Assert.Equal(1, rebuilt.Count);
        Assert.Single(await rebuilt.SearchAsync(UnitVector(4), 10));

        Task[] readers = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                for (int iteration = 0; iteration < 50; iteration++)
                {
                    Assert.Single(await rebuilt.SearchAsync(UnitVector(4), 10));
                }
            }))
            .ToArray();
        Task writer = Task.Run(async () =>
        {
            for (int iteration = 0; iteration < 10; iteration++)
            {
                await rebuilt.RebuildAsync();
            }
        });
        await Task.WhenAll(readers.Append(writer));
    }

    private static async Task<SemanticStoreResult> AddSemanticDocumentAsync(SqliteIndexStore store, string basePath)
    {
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(basePath, "files"));
        DateTime modified = DateTime.UtcNow;
        string path = Path.Combine(root.Path, "vector.txt");
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, new FileMetadata(
            "vector.txt",
            path,
            PathNormalizer.NormalizeSearchText("vector.txt"),
            PathNormalizer.NormalizePath(path),
            ".TXT",
            12,
            modified,
            modified,
            DateTime.UtcNow,
            FileAttributes.Normal,
            false,
            ContentNeedsReindex: true,
            EmbeddingNeedsReindex: true));
        await store.CompleteScanAsync(root.Id, scan);
        ContentIndexCandidate content = Assert.Single(await store.GetPendingContentAsync([".TXT"], "content-v1"));
        await store.StoreExtractedContentAsync(new ExtractedContent(
            content.ContentKey, content.Size, content.ModifiedUtc, "content-v1", "semantic vector text"));
        SemanticIndexCandidate candidate = Assert.Single(await store.GetPendingSemanticAsync("semantic-v1"));
        return await store.StoreSemanticEmbeddingsAsync(new SemanticEmbeddingDocument(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            "VECTOR-HASH",
            "semantic-v1",
            [new SemanticChunkInput(0, 0, candidate.SourceText.Length, candidate.SourceText, UnitVector(4))]));
    }

    private static SemanticIndexingOptions Options(string vectorPath) => new(
        "unused-worker.exe",
        "unused-model.onnx",
        "unused-tokenizer.model",
        vectorPath);

    private static float[] UnitVector(int axis)
    {
        var vector = new float[LocalSemanticCapabilities.Dimensions];
        vector[axis] = 1;
        return vector;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.SemanticVectorTests", Guid.NewGuid().ToString("N"));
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
