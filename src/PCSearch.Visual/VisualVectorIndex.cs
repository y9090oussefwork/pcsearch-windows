using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.VectorSearch;

namespace PCSearch.Visual;

public sealed class VisualVectorIndex : IAsyncDisposable
{
    private readonly IIndexStore _store;
    private readonly IVectorSearchEngine _engine;
    private readonly VectorCollectionDescriptor _descriptor;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private volatile bool _initialized;

    public VisualVectorIndex(IIndexStore store, VisualIndexingOptions options)
    {
        _store = store;
        _engine = VectorSearchEngineFactory.Create(options.VectorBackend);
        _descriptor = new VectorCollectionDescriptor(
            "image_embeddings",
            LocalVisualCapabilities.Version,
            ResolvePath(options.VectorIndexPath, options.VectorBackend),
            LocalVisualCapabilities.Dimensions,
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
            IReadOnlyList<StoredVisualEmbedding> embeddings = await _store.ReadVisualEmbeddingsAsync(cancellationToken).ConfigureAwait(false);
            await _engine.InitializeAsync(_descriptor, ToRecords(embeddings), cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _initializeGate.Release(); }
    }

    public async Task ApplyAsync(VisualStoreResult change, CancellationToken cancellationToken = default)
    {
        if (!change.Stored) return;
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        long[] removed = change.RemovedEmbeddingId is long id ? [id] : [];
        VectorSearchRecord[] added = change.AddedEmbedding is { } item ? [ToRecord(item)] : [];
        await _engine.ApplyAsync(removed, added, cancellationToken).ConfigureAwait(false);
    }

    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StoredVisualEmbedding> embeddings = await _store.ReadVisualEmbeddingsAsync(cancellationToken).ConfigureAwait(false);
        await _engine.RebuildAsync(ToRecords(embeddings), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<VisualEmbeddingMatch>> SearchAsync(float[] query, int limit, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<VectorSearchHit> hits = await _engine.SearchAsync(query, limit, cancellationToken: cancellationToken).ConfigureAwait(false);
        return hits.Select(static hit => new VisualEmbeddingMatch(hit.Id, hit.Similarity)).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_initialized) await _engine.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        await _engine.DisposeAsync().ConfigureAwait(false);
        _initializeGate.Dispose();
    }

    private static VectorSearchRecord ToRecord(StoredVisualEmbedding item) => new(item.Id, item.Embedding);
    private static VectorSearchRecord[] ToRecords(IEnumerable<StoredVisualEmbedding> items) => items.Select(ToRecord).ToArray();
    private static string ResolvePath(string path, VectorSearchBackend backend) => backend == VectorSearchBackend.Zvec
        ? Path.ChangeExtension(Path.GetFullPath(path), ".zvec")
        : Path.GetFullPath(path);
}
