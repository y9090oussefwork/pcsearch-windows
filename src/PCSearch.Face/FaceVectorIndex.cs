using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.VectorSearch;

namespace PCSearch.Face;

public sealed class FaceVectorIndex : IAsyncDisposable
{
    private readonly IFaceIndexStore _store;
    private readonly IVectorSearchEngine _engine;
    private readonly VectorCollectionDescriptor _descriptor;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private volatile bool _initialized;

    public FaceVectorIndex(IFaceIndexStore store, FaceIndexingOptions options)
    {
        _store = store;
        _engine = VectorSearchEngineFactory.Create(options.VectorBackend);
        string path = options.VectorBackend == VectorSearchBackend.Zvec
            ? Path.ChangeExtension(Path.GetFullPath(options.VectorIndexPath), ".zvec")
            : Path.GetFullPath(options.VectorIndexPath);
        _descriptor = new VectorCollectionDescriptor("face_embeddings", LocalFaceCapabilities.Version, path,
            LocalFaceCapabilities.Dimensions, options.VectorAlgorithm, EfSearch: 160);
    }

    public int Count => _engine.Count;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            IReadOnlyList<StoredFaceEmbedding> faces = await _store.ReadFaceEmbeddingsAsync(cancellationToken).ConfigureAwait(false);
            await _engine.InitializeAsync(_descriptor, ToRecords(faces), cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _initializeGate.Release(); }
    }

    public async Task ApplyAsync(FaceStoreResult change, CancellationToken cancellationToken = default)
    {
        if (!change.Stored) return;
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _engine.ApplyAsync(change.RemovedFaceIds, ToRecords(change.AddedFaces), cancellationToken).ConfigureAwait(false);
    }

    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StoredFaceEmbedding> faces = await _store.ReadFaceEmbeddingsAsync(cancellationToken).ConfigureAwait(false);
        await _engine.RebuildAsync(ToRecords(faces), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FaceEmbeddingMatch>> SearchAsync(float[] query, int limit, bool groupBySource = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<VectorSearchHit> hits = await _engine.SearchAsync(query, limit, groupBySource, cancellationToken).ConfigureAwait(false);
        return hits.Select(static hit => new FaceEmbeddingMatch(hit.Id, hit.Similarity)).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_initialized) await _engine.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        await _engine.DisposeAsync().ConfigureAwait(false); _initializeGate.Dispose();
    }

    private static VectorSearchRecord[] ToRecords(IEnumerable<StoredFaceEmbedding> faces) =>
        faces.Select(static face => new VectorSearchRecord(face.Id, face.Embedding, face.DocumentId)).ToArray();
}
