using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Content;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

string outputRoot = args.Length == 1
    ? Path.GetFullPath(args[0])
    : Path.Combine(Path.GetTempPath(), "PCSearch.Benchmarks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(outputRoot);
object oneThousand = await MeasureAsync(1_000, outputRoot);
object tenThousand = await MeasureAsync(10_000, outputRoot);
object contentExtraction = await MeasureContentExtractionAsync(1_000, outputRoot);
var report = new
{
    machine = Environment.MachineName,
    processorCount = Environment.ProcessorCount,
    framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
    oneThousand,
    tenThousand,
    contentExtraction,
};
string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(Path.Combine(outputRoot, "benchmark.json"), json);
Console.WriteLine(json);
return 0;

static async Task<object> MeasureAsync(int count, string outputRoot)
{
    string caseRoot = Path.Combine(outputRoot, count.ToString(CultureInfo.InvariantCulture));
    Directory.CreateDirectory(caseRoot);
    string databasePath = Path.Combine(caseRoot, "benchmark.db");
    if (File.Exists(databasePath))
    {
        File.Delete(databasePath);
    }

    await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(caseRoot);
    IndexedVolume volume = await store.UpsertVolumeAsync(new VolumeDescriptor(
        $"BENCHMARK-{count}",
        $"\\\\?\\Volume{{00000000-0000-0000-0000-{count:D12}}}\\",
        "NTFS",
        count.ToString("X8", CultureInfo.InvariantCulture),
        Path.GetPathRoot(caseRoot)!,
        "Benchmark",
        true,
        false,
        false,
        true));
    await store.AssociateRootWithVolumeAsync(root.Id, volume.Id);
    long scan = await store.BeginScanAsync(root.Id);
    await store.CompleteScanWithCheckpointAsync(
        root.Id,
        scan,
        volume.Id,
        new JournalSnapshot(JournalAvailability.Available, 1, 0, 1, 0),
        VolumeIndexState.Ready);
    DateTime now = DateTime.UtcNow;
    var mutations = new List<IndexMutation>(count);
    for (int index = 0; index < count; index++)
    {
        string name = $"benchmark-{index:D6}.txt";
        string path = Path.Combine(caseRoot, name);
        string identity = (index + 1L).ToString("X16", CultureInfo.InvariantCulture);
        var metadata = new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            ".TXT",
            index,
            now,
            now,
            now,
            FileAttributes.Normal,
            false,
            identity);
        mutations.Add(new IndexMutation(IndexMutationKind.Upsert, identity, metadata));
    }

    GC.Collect();
    long memoryBefore = GC.GetTotalMemory(true);
    var stopwatch = Stopwatch.StartNew();
    await store.ApplyJournalBatchAsync(root.Id, volume.Id, 1, count + 1L, mutations);
    stopwatch.Stop();
    long memoryAfter = GC.GetTotalMemory(false);
    object metadataSearch = await MeasureSearchAsync(
        store,
        Enumerable.Range(0, 250).Select(index => $"benchmark-{(index * 7919) % count:D6}").ToArray());

    FileMetadata contentMetadata = mutations[0].Metadata! with { ContentNeedsReindex = true };
    await store.ApplyJournalBatchAsync(
        root.Id,
        volume.Id,
        1,
        count + 2L,
        [new IndexMutation(IndexMutationKind.Upsert, mutations[0].FileReference, contentMetadata)]);
    ContentIndexCandidate candidate = AssertSingle(await store.GetPendingContentAsync([".TXT"], "benchmark-v1"));
    await store.StoreExtractedContentAsync(new ExtractedContent(
        candidate.ContentKey,
        candidate.Size,
        candidate.ModifiedUtc,
        "benchmark-v1",
        "pcsearch-fulltext-benchmark-needle local document contents"));
    object fullTextSearch = await MeasureSearchAsync(
        store,
        Enumerable.Repeat("fulltext-benchmark-needle", 100).ToArray());
    return new
    {
        mutations = count,
        elapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        mutationsPerSecond = count / stopwatch.Elapsed.TotalSeconds,
        managedMemoryDeltaBytes = memoryAfter - memoryBefore,
        databaseAndWalBytes = new FileInfo(databasePath).Length
            + (File.Exists(databasePath + "-wal") ? new FileInfo(databasePath + "-wal").Length : 0),
        committedRows = await store.CountAsync(root.Id),
        metadataSearch,
        fullTextSearch,
    };
}

static async Task<object> MeasureSearchAsync(SqliteIndexStore store, IReadOnlyList<string> queries)
{
    await store.SearchAsync(queries[0]);
    var samples = new double[queries.Count];
    for (int index = 0; index < queries.Count; index++)
    {
        var stopwatch = Stopwatch.StartNew();
        await store.SearchAsync(queries[index]);
        stopwatch.Stop();
        samples[index] = stopwatch.Elapsed.TotalMilliseconds;
    }

    Array.Sort(samples);
    return new
    {
        samples = samples.Length,
        p50Milliseconds = Percentile(samples, 0.50),
        p95Milliseconds = Percentile(samples, 0.95),
        p99Milliseconds = Percentile(samples, 0.99),
        maxMilliseconds = samples[^1],
    };
}

static double Percentile(IReadOnlyList<double> sorted, double percentile)
{
    int index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
    return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
}

static T AssertSingle<T>(IReadOnlyList<T> values) => values.Count == 1
    ? values[0]
    : throw new InvalidOperationException($"Expected one benchmark value, found {values.Count}.");

static async Task<object> MeasureContentExtractionAsync(int count, string outputRoot)
{
    string corpus = Path.Combine(outputRoot, "content-corpus");
    Directory.CreateDirectory(corpus);
    string body = string.Join(' ', Enumerable.Repeat("local searchable document content العربية café", 24));
    var paths = new string[count];
    for (int index = 0; index < count; index++)
    {
        string path = Path.Combine(corpus, $"document-{index:D6}.txt");
        await File.WriteAllTextAsync(path, $"{body} unique-token-{index:D6}");
        paths[index] = path;
    }

    string workerPath = FindWorker();
    var options = new ContentIndexingOptions(
        workerPath,
        MaximumFileBytes: 8 * 1024 * 1024,
        MaximumExtractedCharacters: 100_000,
        ExtractionTimeout: TimeSpan.FromSeconds(10),
        MaximumConcurrency: 1);
    await using var client = new ContentWorkerClient(options);
    ContentWorkerResponse warmup = await client.ExtractAsync(paths[0]);
    if (!warmup.Success)
    {
        throw new InvalidOperationException($"Content worker warmup failed: {warmup.ErrorCode}");
    }

    long totalCharacters = 0;
    var samples = new double[count];
    var total = Stopwatch.StartNew();
    for (int index = 0; index < paths.Length; index++)
    {
        var stopwatch = Stopwatch.StartNew();
        ContentWorkerResponse response = await client.ExtractAsync(paths[index]);
        stopwatch.Stop();
        if (!response.Success)
        {
            throw new InvalidOperationException($"Content extraction failed at {index}: {response.ErrorCode}");
        }

        samples[index] = stopwatch.Elapsed.TotalMilliseconds;
        totalCharacters += response.Text?.Length ?? 0;
    }

    total.Stop();
    Array.Sort(samples);
    return new
    {
        files = count,
        totalCharacters,
        elapsedMilliseconds = total.Elapsed.TotalMilliseconds,
        filesPerSecond = count / total.Elapsed.TotalSeconds,
        p50FileMilliseconds = Percentile(samples, 0.50),
        p95FileMilliseconds = Percentile(samples, 0.95),
        maximumFileMilliseconds = samples[^1],
    };
}

static string FindWorker()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
    {
        directory = directory.Parent;
    }

    return directory is null
        ? throw new InvalidOperationException("Repository root could not be found.")
        : Path.Combine(directory.FullName, "src", "PCSearch.ContentWorker", "bin", "Release", "net10.0-windows", "PCSearch.ContentWorker.exe");
}
