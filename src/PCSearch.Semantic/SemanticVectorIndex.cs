using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.VectorSearch;

namespace PCSearch.Semantic;

public sealed class SemanticVectorIndex : IAsyncDisposable
{
    private readonly IIndexStore _store;
    private readonly IVectorSearchEngine _engine;
    private readonly VectorCollectionDescriptor _descriptor;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private volatile bool _initialized;

    public SemanticVectorIndex(IIndexStore store, SemanticIndexingOptions options)
    {
        _store = store;
        _engine = VectorSearchEngineFactory.Create(options.VectorBackend);
        _descriptor = new VectorCollectionDescriptor(
            "text_embeddings",
            LocalSemanticCapabilities.Version,
            ResolvePath(options.VectorIndexPath, options.VectorBackend),
            LocalSemanticCapabilities.Dimensions,
            options.VectorAlgorithm);
    }

    public int Count => _engine.Count;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            IReadOnlyList<StoredSemanticChunk> chunks = await _store.ReadSemanticChunksAsync(cancellationToken).ConfigureAwait(false);
            await _engine.InitializeAsync(_descriptor, ToRecords(chunks), cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _initializeGate.Release(); }
    }

    public async Task ApplyAsync(SemanticStoreResult change, CancellationToken cancellationToken = default)
    {
        if (!change.Stored) return;
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _engine.ApplyAsync(change.RemovedChunkIds, ToRecords(change.AddedChunks), cancellationToken).ConfigureAwait(false);
    }

    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StoredSemanticChunk> chunks = await _store.ReadSemanticChunksAsync(cancellationToken).ConfigureAwait(false);
        await _engine.RebuildAsync(ToRecords(chunks), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SemanticChunkMatch>> SearchAsync(float[] query, int limit, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<VectorSearchHit> hits = await _engine.SearchAsync(query, limit, cancellationToken: cancellationToken).ConfigureAwait(false);
        return hits.Select(static hit => new SemanticChunkMatch(hit.Id, hit.Similarity)).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_initialized) await _engine.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        await _engine.DisposeAsync().ConfigureAwait(false);
        _initializeGate.Dispose();
    }

    private static VectorSearchRecord[] ToRecords(IEnumerable<StoredSemanticChunk> chunks) =>
        chunks.Select(static chunk => new VectorSearchRecord(chunk.Id, chunk.Embedding)).ToArray();

    private static string ResolvePath(string path, VectorSearchBackend backend) => backend == VectorSearchBackend.Zvec
        ? Path.ChangeExtension(Path.GetFullPath(path), ".zvec")
        : Path.GetFullPath(path);
}
