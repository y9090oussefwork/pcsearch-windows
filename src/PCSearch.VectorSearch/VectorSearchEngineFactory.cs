namespace PCSearch.VectorSearch;

public static class VectorSearchEngineFactory
{
    public static IVectorSearchEngine Create(VectorSearchBackend backend) => backend switch
    {
        VectorSearchBackend.ExistingHnsw => new ExistingHnswVectorEngine(),
        VectorSearchBackend.Zvec => new ZvecVectorEngine(),
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };
}
