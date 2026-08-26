using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PCSearch.VectorSearch;

int count = ReadInt("--count", 100_000);
string kind = ReadString("--kind", "text").ToLowerInvariant();
int dimensions = kind switch
{
    "text" => 384,
    "image" => 768,
    _ => throw new ArgumentException("--kind must be text or image."),
};
string backendName = ReadString("--backend", "hnsw").ToLowerInvariant();
VectorSearchBackend backend = backendName switch
{
    "hnsw" => VectorSearchBackend.ExistingHnsw,
    "zvec" => VectorSearchBackend.Zvec,
    _ => throw new ArgumentException("--backend must be hnsw or zvec."),
};
int queryCount = ReadInt("--queries", 100);
int efSearch = ReadInt("--ef-search", 120);
int mutationCount = Math.Min(ReadInt("--mutations", 1_000), Math.Max(1, count / 4));
int postMutationCount = Math.Min(ReadInt("--post-mutations", 0), Math.Max(0, count / 4));
string output = Path.GetFullPath(ReadString("--output", Path.Combine(
    Environment.CurrentDirectory, "artifacts", "benchmarks", $"vector-{backendName}-{kind}-{count}.json")));
string existingIndex = ReadString("--existing-index", string.Empty);
bool reusedIndex = !string.IsNullOrWhiteSpace(existingIndex);
string scratchParent = Path.Combine(Path.GetTempPath(), "PCSearch.VectorBenchmark");
string scratch = Path.Combine(scratchParent, $"{backendName}-{kind}-{count}-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}");
string indexPath;
if (reusedIndex)
{
    indexPath = Path.GetFullPath(existingIndex);
    if (!File.Exists(indexPath) && !Directory.Exists(indexPath))
    {
        throw new FileNotFoundException("The existing benchmark index was not found.", indexPath);
    }
}
else
{
    Directory.CreateDirectory(scratchParent);
    if (Directory.Exists(scratch))
    {
        Directory.Delete(scratch, true);
    }
    Directory.CreateDirectory(scratch);
    indexPath = Path.Combine(scratch, backend == VectorSearchBackend.Zvec ? "vectors.zvec" : "vectors.hnsw");
}

var generationTimer = Stopwatch.StartNew();
var records = new VectorSearchRecord[count - postMutationCount];
Parallel.For(0, records.Length, index =>
{
    long id = index + 1L + postMutationCount;
    long embeddingId = postMutationCount > 0 && id <= postMutationCount * 2L ? id + 9_000_000_000L : id;
    records[index] = new VectorSearchRecord(id, CreateEmbedding(embeddingId, dimensions), id / 4);
});
generationTimer.Stop();

var descriptor = new VectorCollectionDescriptor(
    $"benchmark_{kind}_{count.ToString(CultureInfo.InvariantCulture)}",
    "vector-benchmark-v1",
    indexPath,
    dimensions,
    VectorIndexAlgorithm.Hnsw,
    M: 16,
    EfConstruction: 200,
    EfSearch: efSearch);

IVectorSearchEngine engine = VectorSearchEngineFactory.Create(backend);
var buildTimer = Stopwatch.StartNew();
await engine.InitializeAsync(descriptor, records);
await engine.FlushAsync();
buildTimer.Stop();

for (int index = 0; index < Math.Min(8, queryCount); index++)
{
    int recordIndex = QueryRecordIndex(index, records.Length);
    await engine.SearchAsync(records[recordIndex].Embedding, 10);
}

var latencies = new List<double>(queryCount);
int correctTopOne = 0;
int correctAtTen = 0;
for (int index = 0; index < queryCount; index++)
{
    int recordIndex = QueryRecordIndex(index + 19, records.Length);
    Stopwatch queryTimer = Stopwatch.StartNew();
    IReadOnlyList<VectorSearchHit> hits = await engine.SearchAsync(records[recordIndex].Embedding, 10);
    queryTimer.Stop();
    latencies.Add(queryTimer.Elapsed.TotalMilliseconds);
    if (hits.Count > 0 && hits[0].Id == records[recordIndex].Id)
    {
        correctTopOne++;
    }
    if (hits.Any(hit => hit.Id == records[recordIndex].Id))
    {
        correctAtTen++;
    }
}

await engine.DisposeAsync();
engine = VectorSearchEngineFactory.Create(backend);
var reopenTimer = Stopwatch.StartNew();
await engine.InitializeAsync(descriptor, records);
reopenTimer.Stop();

var deleteTimer = new Stopwatch();
var updateTimer = new Stopwatch();
if (mutationCount > 0)
{
    long[] removedIds = records.Take(mutationCount).Select(static record => record.Id).ToArray();
    deleteTimer.Start();
    await engine.ApplyAsync(removedIds, []);
    await engine.FlushAsync();
    deleteTimer.Stop();

    VectorSearchRecord[] updates = records.Skip(mutationCount).Take(mutationCount)
        .Select(record => record with { Embedding = CreateEmbedding(record.Id + 9_000_000_000L, dimensions) })
        .ToArray();
    updateTimer.Start();
    await engine.ApplyAsync([], updates);
    await engine.FlushAsync();
    updateTimer.Stop();
}

long diskBytes = Directory.Exists(indexPath)
    ? Directory.EnumerateFiles(indexPath, "*", SearchOption.AllDirectories).Sum(static path => new FileInfo(path).Length)
    : new FileInfo(indexPath).Length;
string manifestPath = indexPath + ".pcsearch.json";
if (File.Exists(manifestPath))
{
    diskBytes += new FileInfo(manifestPath).Length;
}

using Process process = Process.GetCurrentProcess();
var result = new
{
    schema = "pcsearch-vector-benchmark-v1",
    measuredUtc = DateTime.UtcNow,
    machine = new
    {
        processorCount = Environment.ProcessorCount,
        os = Environment.OSVersion.VersionString,
        framework = Environment.Version.ToString(),
        is64Bit = Environment.Is64BitProcess,
    },
    workload = new
    {
        backend = engine.BackendId,
        requestedBackend = backendName,
        algorithm = "HNSW",
        kind,
        count,
        durableCount = records.Length,
        dimensions,
        seed = 0x9E3779B97F4A7C15UL,
        m = descriptor.M,
        efConstruction = descriptor.EfConstruction,
        efSearch = descriptor.EfSearch,
        queries = queryCount,
        mutations = mutationCount,
        postMutationCount,
        reusedIndex,
    },
    measurements = new
    {
        generationSeconds = generationTimer.Elapsed.TotalSeconds,
        buildSeconds = buildTimer.Elapsed.TotalSeconds,
        insertVectorsPerSecond = records.Length / Math.Max(0.000001, buildTimer.Elapsed.TotalSeconds),
        queryP50Milliseconds = Percentile(latencies, 0.50),
        queryP95Milliseconds = Percentile(latencies, 0.95),
        queryP99Milliseconds = Percentile(latencies, 0.99),
        topOneRecall = correctTopOne / (double)queryCount,
        recallAt10 = correctAtTen / (double)queryCount,
        reopenMilliseconds = reopenTimer.Elapsed.TotalMilliseconds,
        deleteSeconds = deleteTimer.Elapsed.TotalSeconds,
        deletesPerSecond = mutationCount == 0 ? (double?)null : mutationCount / Math.Max(0.000001, deleteTimer.Elapsed.TotalSeconds),
        updateSeconds = updateTimer.Elapsed.TotalSeconds,
        updatesPerSecond = mutationCount == 0 ? (double?)null : mutationCount / Math.Max(0.000001, updateTimer.Elapsed.TotalSeconds),
        diskBytes,
        workingSetBytes = process.WorkingSet64,
        peakWorkingSetBytes = process.PeakWorkingSet64,
        managedHeapBytes = GC.GetTotalMemory(false),
    },
};

await engine.DisposeAsync();
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(output, json);
Console.WriteLine(json);

static float[] CreateEmbedding(long id, int dimensions)
{
    var values = new float[dimensions];
    ulong state = unchecked((ulong)id) ^ 0x9E3779B97F4A7C15UL;
    double squared = 0;
    for (int index = 0; index < dimensions; index++)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        ulong mixed = state * 0x2545F4914F6CDD1DUL;
        float value = ((mixed >> 40) / 8_388_607.5f) - 1f;
        values[index] = value;
        squared += value * value;
    }

    float inverse = (float)(1d / Math.Sqrt(squared));
    for (int index = 0; index < values.Length; index++)
    {
        values[index] *= inverse;
    }
    return values;
}

static int QueryRecordIndex(int sample, int count) => (int)(((long)sample * 104_729 + 65_537) % count);

static double Percentile(List<double> values, double percentile)
{
    values.Sort();
    if (values.Count == 0) return 0;
    int index = (int)Math.Ceiling(percentile * values.Count) - 1;
    return values[Math.Clamp(index, 0, values.Count - 1)];
}

string ReadString(string name, string fallback)
{
    for (int index = 0; index + 1 < args.Length; index++)
    {
        if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase)) return args[index + 1];
    }
    return fallback;
}

int ReadInt(string name, int fallback)
{
    string raw = ReadString(name, fallback.ToString(CultureInfo.InvariantCulture));
    return int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture);
}
