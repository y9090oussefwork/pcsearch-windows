using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Duplicates;

const int metadataCount = 100_000;
string outputPath = args.Length == 1
    ? Path.GetFullPath(args[0])
    : Path.Combine(FindRepositoryRoot(), "artifacts", "benchmarks", "phase6-collections.json");
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
string temporary = Path.Combine(Path.GetTempPath(), "PCSearch.CollectionBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
try
{
    string databasePath = Path.Combine(temporary, "benchmark.db");
    await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(temporary, "indexed-root"));
    long scan = await store.BeginScanAsync(root.Id);
    DateTime now = DateTime.UtcNow;
    string[] extensions = [".DOCX", ".PNG", ".MP4", ".MP3", ".CS", ".ZIP", ".MSI", ".BLOBX"];
    var batch = new List<FileMetadata>(1_000);
    var ingest = Stopwatch.StartNew();
    for (int index = 0; index < metadataCount; index++)
    {
        string folder = Path.Combine(root.Path, $"folder-{index / 1_000:D3}");
        if (index % 1_000 == 0)
        {
            batch.Add(Metadata(folder, 0, now, true));
        }

        string extension = extensions[index % extensions.Length];
        string name = index % 113 == 0 ? $"Screenshot-{index:D6}{extension}" : $"item-{index:D6}{extension}";
        long size = index % 997 == 0 ? 2L * 1024 * 1024 * 1024 : 4_096 + (index % 128) * 1_024L;
        DateTime modified = index % 991 == 0 ? now.AddDays(-500) : now.AddDays(-(index % 29));
        batch.Add(Metadata(Path.Combine(folder, name), size, modified, false));
        if (batch.Count >= 1_000)
        {
            await store.UpsertBatchAsync(root.Id, scan, batch);
            batch.Clear();
        }
    }

    if (batch.Count > 0)
    {
        await store.UpsertBatchAsync(root.Id, scan, batch);
    }

    await store.CompleteScanAsync(root.Id, scan);
    ingest.Stop();

    var collectionTimings = new Dictionary<string, object>(StringComparer.Ordinal);
    foreach (SmartCollectionKind kind in Enum.GetValues<SmartCollectionKind>().Where(static kind => kind != SmartCollectionKind.Duplicates))
    {
        await store.GetSmartCollectionResultsAsync(kind, limit: 500, utcNow: now);
        double[] samples = new double[20];
        int resultCount = 0;
        for (int sample = 0; sample < samples.Length; sample++)
        {
            var watch = Stopwatch.StartNew();
            IReadOnlyList<SearchResult> results = await store.GetSmartCollectionResultsAsync(kind, limit: 500, utcNow: now);
            watch.Stop();
            samples[sample] = watch.Elapsed.TotalMilliseconds;
            resultCount = results.Count;
        }

        Array.Sort(samples);
        collectionTimings[kind.ToString()] = new
        {
            returned = resultCount,
            p50Milliseconds = Percentile(samples, 0.50),
            p95Milliseconds = Percentile(samples, 0.95),
            maximumMilliseconds = samples[^1],
        };
    }

    var summaryWatch = Stopwatch.StartNew();
    IReadOnlyList<SmartCollectionSummary> summaries = await store.GetSmartCollectionSummariesAsync(now);
    summaryWatch.Stop();
    var candidateWatch = Stopwatch.StartNew();
    IReadOnlyList<DuplicateHashCandidate> candidates = await store.GetPendingDuplicateHashesAsync(DuplicateHashKind.Quick, 64);
    candidateWatch.Stop();

    string hashSource = Path.Combine(temporary, "hash-throughput.bin");
    const long hashBytes = 128L * 1024 * 1024;
    await CreateDeterministicFileAsync(hashSource, hashBytes);
    FileInfo source = new(hashSource);
    string sourceHashBefore = await ComputeFileHashAsync(hashSource);
    var request = new DuplicateHashWorkerRequest(
        hashSource,
        DuplicateHashKind.Quick,
        source.Length,
        source.LastWriteTimeUtc.Ticks);
    var quickWatch = Stopwatch.StartNew();
    DuplicateHashWorkerResponse quick = await DuplicateFileHasher.ComputeAsync(request);
    quickWatch.Stop();
    var fullWatch = Stopwatch.StartNew();
    DuplicateHashWorkerResponse full = await DuplicateFileHasher.ComputeAsync(request with { Kind = DuplicateHashKind.Full });
    fullWatch.Stop();
    string sourceHashAfter = await ComputeFileHashAsync(hashSource);

    var report = new
    {
        completedUtc = DateTime.UtcNow,
        machine = Environment.MachineName,
        processorCount = Environment.ProcessorCount,
        framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        metadataRows = metadataCount,
        ingestMilliseconds = ingest.Elapsed.TotalMilliseconds,
        ingestRowsPerSecond = metadataCount / ingest.Elapsed.TotalSeconds,
        databaseBytes = new FileInfo(databasePath).Length,
        collectionTimings,
        summaryMilliseconds = summaryWatch.Elapsed.TotalMilliseconds,
        summaries,
        duplicateCandidateSelectionMilliseconds = candidateWatch.Elapsed.TotalMilliseconds,
        duplicateCandidatesReturned = candidates.Count,
        hashing = new
        {
            sourceBytes = hashBytes,
            quickMilliseconds = quickWatch.Elapsed.TotalMilliseconds,
            quickBytesRead = quick.BytesRead,
            fullMilliseconds = fullWatch.Elapsed.TotalMilliseconds,
            fullMegabytesPerSecond = (hashBytes / 1024d / 1024d) / fullWatch.Elapsed.TotalSeconds,
            exactHashMatchesIndependentSha256 = full.Hash == sourceHashBefore,
            sourceUnchanged = sourceHashBefore == sourceHashAfter,
        },
    };
    string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    await File.WriteAllTextAsync(outputPath, json);
    Console.WriteLine(json);
}
finally
{
    if (Directory.Exists(temporary))
    {
        Directory.Delete(temporary, true);
    }
}

return 0;

static FileMetadata Metadata(string path, long size, DateTime modified, bool isDirectory)
{
    string name = Path.GetFileName(path);
    return new FileMetadata(
        name,
        path,
        PathNormalizer.NormalizeSearchText(name),
        PathNormalizer.NormalizePath(path),
        isDirectory ? string.Empty : Path.GetExtension(name).ToUpperInvariant(),
        size,
        modified,
        modified,
        modified,
        isDirectory ? FileAttributes.Directory : FileAttributes.Normal,
        isDirectory);
}

static async Task CreateDeterministicFileAsync(string path, long length)
{
    byte[] buffer = new byte[1024 * 1024];
    RandomNumberGenerator.Fill(buffer);
    await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true);
    long remaining = length;
    while (remaining > 0)
    {
        int count = (int)Math.Min(buffer.Length, remaining);
        await stream.WriteAsync(buffer.AsMemory(0, count));
        remaining -= count;
    }
}

static async Task<string> ComputeFileHashAsync(string path)
{
    await using FileStream stream = File.OpenRead(path);
    return Convert.ToHexString(await SHA256.HashDataAsync(stream));
}

static double Percentile(IReadOnlyList<double> sorted, double percentile)
{
    int index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
    return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
}

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
}
