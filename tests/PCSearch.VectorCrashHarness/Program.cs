using PCSearch.VectorSearch;

string path = args.Length == 1 ? Path.GetFullPath(args[0]) : throw new ArgumentException("Expected the Zvec collection path.");
var descriptor = new VectorCollectionDescriptor("crash_vectors", "crash-test-v1", path, 8);
await using var engine = new ZvecVectorEngine();
await engine.InitializeAsync(descriptor, [Record(1)]);

for (int batch = 0; batch < 10_000; batch++)
{
    long firstId = 2L + (batch * 1_000L);
    VectorSearchRecord[] records = Enumerable.Range(0, 1_000)
        .Select(index => Record(firstId + index))
        .ToArray();
    await engine.ApplyAsync([], records);
    if (batch == 0)
    {
        Console.WriteLine("INSERTING");
        Console.Out.Flush();
    }
}

static VectorSearchRecord Record(long id)
{
    var embedding = new float[8];
    embedding[(int)(id % embedding.Length)] = 1f;
    return new VectorSearchRecord(id, embedding, id);
}
