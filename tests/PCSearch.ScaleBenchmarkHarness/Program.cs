using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

const int maximumRows = 1_000_000;
int[] checkpoints = [100_000, 500_000, maximumRows];
string repository = FindRepository();
string output = args.Length >= 2 && string.Equals(args[0], "--output", StringComparison.OrdinalIgnoreCase)
    ? Path.GetFullPath(args[1])
    : args.Length > 0
        ? Path.GetFullPath(args[0])
        : Path.Combine(repository, "artifacts", "benchmarks", "phase10-scale.json");
string generatedRoot = Path.Combine(repository, "test-data", "phase10-scale", Guid.NewGuid().ToString("N"));
string allowedRoot = Path.GetFullPath(Path.Combine(repository, "test-data", "phase10-scale")) + Path.DirectorySeparatorChar;
if (!Path.GetFullPath(generatedRoot).StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Scale path escaped test-data.");
Directory.CreateDirectory(generatedRoot);
try
{
    string databasePath = Path.Combine(generatedRoot, "scale.db");
    var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(generatedRoot, "synthetic"));
    long scan = await store.BeginScanAsync(root.Id);
    DateTime modified = DateTime.UtcNow.AddDays(-1);
    var checkpointReports = new List<object>();
    var totalIngest = Stopwatch.StartNew();
    var batch = new List<FileMetadata>(2_000);
    int nextCheckpoint = 0;
    for (int index = 0; index < maximumRows; index++)
    {
        string folder = Path.Combine(root.Path, $"bucket-{index / 10_000:D4}");
        string name = index % 97 == 0
            ? $"تقرير-📁-{index:D7}.txt"
            : $"item-{index:D7}.txt";
        string path = Path.Combine(folder, name);
        batch.Add(new FileMetadata(name, path, PathNormalizer.NormalizeSearchText(name), PathNormalizer.NormalizePath(path),
            ".TXT", 1_024 + index % 65_536, modified, modified, modified, FileAttributes.Normal, false,
            ContentNeedsReindex: index < 1_000));
        if (batch.Count == 2_000)
        {
            await store.UpsertBatchAsync(root.Id, scan, batch);
            batch.Clear();
            int completed = index + 1;
            if (nextCheckpoint < checkpoints.Length && completed == checkpoints[nextCheckpoint])
            {
                checkpointReports.Add(await CaptureCheckpointAsync(store, completed, totalIngest.Elapsed));
                nextCheckpoint++;
            }
        }
    }
    await store.CompleteScanAsync(root.Id, scan);
    totalIngest.Stop();

    var contentIngest = Stopwatch.StartNew();
    int contentRows = 0;
    while (contentRows < 1_000)
    {
        IReadOnlyList<ContentIndexCandidate> candidates = await store.GetPendingContentAsync([".TXT"], "phase10-v1", 256);
        if (candidates.Count == 0) break;
        foreach (ContentIndexCandidate candidate in candidates)
        {
            bool stored = await store.StoreExtractedContentAsync(new ExtractedContent(candidate.ContentKey,
                candidate.Size, candidate.ModifiedUtc, "phase10-v1",
                $"phase ten full text scale needle document {contentRows} العربية Unicode 📁"));
            if (!stored) throw new InvalidOperationException("A synthetic content row became stale.");
            contentRows++;
        }
    }
    contentIngest.Stop();
    if (contentRows != 1_000) throw new InvalidOperationException($"Stored {contentRows} of 1,000 content rows.");
    object metadataSearch = await MeasureSearchAsync(store, 150, index => (index % 3) switch
    {
        0 => $"item-{(index * 7_919) % maximumRows:D7}",
        1 => $"bucket-{(index * 37) % 100:D4}",
        _ => "تقرير 📁",
    });
    object fullTextSearch = await MeasureSearchAsync(store, 100, _ => "full text scale needle");
    long committedRows = await store.CountAsync(root.Id);
    await store.DisposeAsync();

    var reopen = Stopwatch.StartNew();
    await using var reopened = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await reopened.InitializeAsync();
    reopen.Stop();
    var firstSearch = Stopwatch.StartNew();
    IReadOnlyList<SearchResult> reopenedResults = await reopened.SearchAsync("item-0999999");
    firstSearch.Stop();
    if (reopenedResults.Count != 1) throw new InvalidOperationException("Reopened million-row index returned the wrong result.");

    using Process current = Process.GetCurrentProcess();
    var report = new
    {
        completedUtc = DateTime.UtcNow,
        machine = new { Environment.ProcessorCount, runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString() },
        maximumRows,
        committedRows,
        checkpoints = checkpointReports,
        totalIngestMilliseconds = totalIngest.Elapsed.TotalMilliseconds,
        totalRowsPerSecond = maximumRows / totalIngest.Elapsed.TotalSeconds,
        contentRows,
        contentIngestMilliseconds = contentIngest.Elapsed.TotalMilliseconds,
        metadataSearch,
        fullTextSearch,
        reopenMilliseconds = reopen.Elapsed.TotalMilliseconds,
        firstSearchAfterReopenMilliseconds = firstSearch.Elapsed.TotalMilliseconds,
        databaseBytes = new FileInfo(databasePath).Length,
        walBytes = File.Exists(databasePath + "-wal") ? new FileInfo(databasePath + "-wal").Length : 0,
        peakWorkingSetBytes = current.PeakWorkingSet64,
        managedHeapBytes = GC.GetTotalMemory(false),
    };
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(report));
}
finally
{
    string target = Path.GetFullPath(generatedRoot);
    if (Directory.Exists(target)) Directory.Delete(target, true);
}

static async Task<object> CaptureCheckpointAsync(SqliteIndexStore store, int rows, TimeSpan elapsed)
{
    object search = await MeasureSearchAsync(store, 30, index => $"item-{Math.Max(0, rows - 1 - index * 997):D7}");
    return new { rows, elapsedMilliseconds = elapsed.TotalMilliseconds, rowsPerSecond = rows / elapsed.TotalSeconds, search };
}

static async Task<object> MeasureSearchAsync(SqliteIndexStore store, int count, Func<int, string> query)
{
    await store.SearchAsync(query(0));
    var samples = new double[count];
    for (int index = 0; index < count; index++)
    {
        var timer = Stopwatch.StartNew();
        await store.SearchAsync(query(index));
        timer.Stop();
        samples[index] = timer.Elapsed.TotalMilliseconds;
    }
    Array.Sort(samples);
    return new
    {
        samples = count,
        p50Milliseconds = Percentile(samples, 0.50),
        p95Milliseconds = Percentile(samples, 0.95),
        p99Milliseconds = Percentile(samples, 0.99),
        maximumMilliseconds = samples[^1],
    };
}

static double Percentile(IReadOnlyList<double> sorted, double percentile) =>
    sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * percentile) - 1, 0, sorted.Count - 1)];

static string FindRepository()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}
