namespace PCSearch.VectorSearch;

public enum VectorSearchBackend
{
    ExistingHnsw,
    Zvec,
}

public enum VectorIndexAlgorithm
{
    Hnsw,
    Flat,
    Ivf,
}

public sealed record VectorCollectionDescriptor(
    string Name,
    string Version,
    string Path,
    int Dimensions,
    VectorIndexAlgorithm Algorithm = VectorIndexAlgorithm.Hnsw,
    int M = 16,
    int EfConstruction = 200,
    int EfSearch = 120,
    int IvfCentroids = 256,
    int IvfProbeCount = 8);

public sealed record VectorSearchRecord(
    long Id,
    float[] Embedding,
    long? GroupId = null);

public sealed record VectorSearchHit(
    long Id,
    float Similarity,
    long? GroupId = null);

public interface IVectorSearchEngine : IAsyncDisposable
{
    string BackendId { get; }

    int Count { get; }

    Task InitializeAsync(
        VectorCollectionDescriptor descriptor,
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default);

    Task ApplyAsync(
        IReadOnlyList<long> removedIds,
        IReadOnlyList<VectorSearchRecord> upserts,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        float[] query,
        int limit,
        bool groupBySource = false,
        CancellationToken cancellationToken = default);

    Task RebuildAsync(
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default);

    Task FlushAsync(CancellationToken cancellationToken = default);
}
