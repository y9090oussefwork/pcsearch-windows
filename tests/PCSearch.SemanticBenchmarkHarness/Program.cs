using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Semantic;

const int vectorCount = 1_000;
const int vectorQueries = 100;
string repositoryRoot = FindRepositoryRoot();
string configuration = AppContext.BaseDirectory.Contains(
    $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
    StringComparison.OrdinalIgnoreCase)
    ? "Release"
    : "Debug";
string workerPath = Path.Combine(repositoryRoot, "src", "PCSearch.SemanticWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.SemanticWorker.dll");
string modelRoot = Path.Combine(repositoryRoot, "models", "semantic", "multilingual-e5-small");
string temporaryRoot = Path.Combine(Path.GetTempPath(), "PCSearch.SemanticBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporaryRoot);

try
{
    var options = new SemanticIndexingOptions(
        workerPath,
        Path.Combine(modelRoot, LocalSemanticCapabilities.ModelFileName),
        Path.Combine(modelRoot, LocalSemanticCapabilities.TokenizerFileName),
        Path.Combine(temporaryRoot, "semantic.hnsw"),
        InferenceTimeout: TimeSpan.FromSeconds(30),
        BackgroundRateLimit: TimeSpan.Zero,
        WorkerIdleTimeout: TimeSpan.FromMinutes(2),
        WorkerHostPath: Path.Combine(repositoryRoot, ".tools", "dotnet", "dotnet.exe"));

    await using var worker = new SemanticWorkerClient(options);
    var coldWatch = Stopwatch.StartNew();
    SemanticWorkerResponse cold = await worker.EmbedAsync(
        SemanticEmbeddingKind.Query,
        "كيفية دفع فاتورة الكهرباء المنزلية");
    coldWatch.Stop();
    Ensure(cold.Success, $"Cold semantic inference failed: {cold.ErrorCode}");

    Process? workerProcess = worker.ActiveWorkerProcessId is int workerId ? Process.GetProcessById(workerId) : null;
    TimeSpan cpuBefore = workerProcess?.TotalProcessorTime ?? TimeSpan.Zero;
    string[] queries =
    [
        "local electricity bill",
        "تقرير الطاقة الشمسية",
        "project delivery schedule",
        "ملخص اجتماع الفريق",
        "offline document search",
    ];
    var warmLatencies = new List<double>(25);
    for (int index = 0; index < 25; index++)
    {
        var watch = Stopwatch.StartNew();
        SemanticWorkerResponse response = await worker.EmbedAsync(
            SemanticEmbeddingKind.Query,
            queries[index % queries.Length]);
        watch.Stop();
        Ensure(response.Success, $"Warm semantic inference failed: {response.ErrorCode}");
        warmLatencies.Add(watch.Elapsed.TotalMilliseconds);
    }

    workerProcess?.Refresh();
    TimeSpan cpuAfter = workerProcess?.TotalProcessorTime ?? TimeSpan.Zero;
    long peakWorkingSetBytes = workerProcess?.PeakWorkingSet64 ?? 0;

    await using var store = new SqliteIndexStore(
        Path.Combine(temporaryRoot, "index.db"),
        NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(temporaryRoot, "files"));
    DateTime modified = DateTime.UtcNow;
    string filePath = Path.Combine(root.Path, "benchmark.txt");
    long scan = await store.BeginScanAsync(root.Id);
    await store.UpsertAsync(root.Id, scan, new FileMetadata(
        "benchmark.txt",
        filePath,
        PathNormalizer.NormalizeSearchText("benchmark.txt"),
        PathNormalizer.NormalizePath(filePath),
        ".TXT",
        1_000,
        modified,
        modified,
        modified,
        FileAttributes.Normal,
        false,
        EmbeddingNeedsReindex: true));
    await store.CompleteScanAsync(root.Id, scan);
    SemanticIndexCandidate candidate = AssertSingle(await store.GetPendingSemanticAsync("benchmark-model"));

    var random = new Random(42);
    var vectors = new float[vectorCount][];
    var chunks = new SemanticChunkInput[vectorCount];
    for (int index = 0; index < vectorCount; index++)
    {
        vectors[index] = RandomUnitVector(random);
        chunks[index] = new SemanticChunkInput(index, index, index + 1, $"benchmark chunk {index}", vectors[index]);
    }

    SemanticStoreResult stored = await store.StoreSemanticEmbeddingsAsync(new SemanticEmbeddingDocument(
        candidate.ContentKey,
        candidate.Size,
        candidate.ModifiedUtc,
        "BENCHMARK-HASH",
        "benchmark-model",
        chunks));
    Ensure(stored.Stored, "Benchmark embeddings were rejected by the store.");
    await using var vectorIndex = new SemanticVectorIndex(store, options);
    var buildWatch = Stopwatch.StartNew();
    await vectorIndex.EnsureInitializedAsync();
    buildWatch.Stop();

    var vectorLatencies = new List<double>(vectorQueries);
    double recallSum = 0;
    for (int queryIndex = 0; queryIndex < vectorQueries; queryIndex++)
    {
        float[] query = vectors[(queryIndex * 37) % vectorCount];
        long[] exact = stored.AddedChunks
            .Select((chunk, index) => (chunk.Id, Similarity: Dot(query, vectors[index])))
            .OrderByDescending(static item => item.Similarity)
            .Take(10)
            .Select(static item => item.Id)
            .ToArray();
        var watch = Stopwatch.StartNew();
        IReadOnlyList<SemanticChunkMatch> approximate = await vectorIndex.SearchAsync(query, 10);
        watch.Stop();
        vectorLatencies.Add(watch.Elapsed.TotalMilliseconds);
        recallSum += approximate.Select(static match => match.ChunkId).Intersect(exact).Count() / 10d;
    }

    var result = new
    {
        completedUtc = DateTime.UtcNow,
        model = LocalSemanticCapabilities.ModelId,
        modelRevision = LocalSemanticCapabilities.ModelRevision,
        modelVersion = LocalSemanticCapabilities.Version,
        dimensions = LocalSemanticCapabilities.Dimensions,
        coldQueryMilliseconds = coldWatch.Elapsed.TotalMilliseconds,
        warmQueryP50Milliseconds = Percentile(warmLatencies, 0.50),
        warmQueryP95Milliseconds = Percentile(warmLatencies, 0.95),
        warmQueriesPerSecond = 1000d / warmLatencies.Average(),
        workerCpuMillisecondsForWarmQueries = (cpuAfter - cpuBefore).TotalMilliseconds,
        workerPeakWorkingSetBytes = peakWorkingSetBytes,
        vectorCount,
        vectorBuildMilliseconds = buildWatch.Elapsed.TotalMilliseconds,
        vectorQueryP50Milliseconds = Percentile(vectorLatencies, 0.50),
        vectorQueryP95Milliseconds = Percentile(vectorLatencies, 0.95),
        recallAt10 = recallSum / vectorQueries,
    };

    string outputDirectory = Path.Combine(repositoryRoot, "artifacts", "benchmarks");
    Directory.CreateDirectory(outputDirectory);
    string outputPath = Path.Combine(outputDirectory, "phase5-semantic.json");
    await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(outputPath);

    Ensure(result.recallAt10 >= 0.90, $"HNSW recall@10 was {result.recallAt10:P1}.");
    Ensure(result.vectorQueryP95Milliseconds < 20, $"HNSW P95 query latency was {result.vectorQueryP95Milliseconds:F2} ms.");
}
finally
{
    if (Directory.Exists(temporaryRoot))
    {
        Directory.Delete(temporaryRoot, true);
    }
}

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
}

static SemanticIndexCandidate AssertSingle(IReadOnlyList<SemanticIndexCandidate> values) => values.Count == 1
    ? values[0]
    : throw new InvalidOperationException($"Expected one semantic candidate, found {values.Count}.");

static float[] RandomUnitVector(Random random)
{
    var vector = new float[LocalSemanticCapabilities.Dimensions];
    double normSquared = 0;
    for (int index = 0; index < vector.Length; index++)
    {
        vector[index] = (float)((random.NextDouble() * 2d) - 1d);
        normSquared += vector[index] * vector[index];
    }

    float inverseNorm = (float)(1d / Math.Sqrt(normSquared));
    for (int index = 0; index < vector.Length; index++)
    {
        vector[index] *= inverseNorm;
    }

    return vector;
}

static float Dot(float[] left, float[] right)
{
    float value = 0;
    for (int index = 0; index < left.Length; index++)
    {
        value += left[index] * right[index];
    }

    return value;
}

static double Percentile(IReadOnlyList<double> values, double percentile)
{
    double[] ordered = values.OrderBy(static value => value).ToArray();
    int index = (int)Math.Ceiling(percentile * ordered.Length) - 1;
    return ordered[Math.Clamp(index, 0, ordered.Length - 1)];
}

static void Ensure(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
