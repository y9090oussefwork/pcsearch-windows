using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Media;

string repository = FindRepository();
string output = args.Length > 0 ? Path.GetFullPath(args[0])
    : Path.Combine(repository, "artifacts", "benchmarks", "phase9-media.json");
string generatedRoot = Path.Combine(repository, "test-data", "media-benchmark", Guid.NewGuid().ToString("N"));
string allowedRoot = Path.GetFullPath(Path.Combine(repository, "test-data", "media-benchmark")) + Path.DirectorySeparatorChar;
if (!Path.GetFullPath(generatedRoot).StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Benchmark path escaped test-data.");
Directory.CreateDirectory(generatedRoot);
try
{
    string worker = Path.Combine(repository, "src", "PCSearch.MediaWorker", "bin", "Release", "net10.0-windows", "win-x64", "PCSearch.MediaWorker.dll");
    string dotnet = Path.Combine(repository, ".tools", "dotnet", "dotnet.exe");
    string model = Path.Combine(repository, "models", "media", "whisper-tiny-q5_1", LocalMediaCapabilities.ModelFileName);
    string fixture = Path.Combine(repository, "test-data", "media-fixtures", "remote-config-meeting.wav");
    string sourcePath = Path.Combine(generatedRoot, "meeting.wav");
    File.Copy(fixture, sourcePath);
    string sourceHash = Hash(sourcePath);
    string modelHash = Hash(model);
    FileInfo source = new(sourcePath);
    var options = new MediaIndexingOptions(worker, model, InferenceTimeout: TimeSpan.FromMinutes(2),
        BackgroundRateLimit: TimeSpan.Zero, WorkerIdleTimeout: TimeSpan.FromMinutes(2), WorkerHostPath: dotnet);
    await using var client = new MediaWorkerClient(options);

    double cold = await MeasureAsync(async () => Require(await client.TranscribeAsync(sourcePath, source.Length, source.LastWriteTimeUtc)));
    var warm = new List<double>();
    for (int i = 0; i < 7; i++)
        warm.Add(await MeasureAsync(async () => Require(await client.TranscribeAsync(sourcePath, source.Length, source.LastWriteTimeUtc))));
    long? peakWorkingSet = ReadPeakWorkingSet(client.ActiveWorkerProcessId);

    const int documentCount = 1_000;
    string databasePath = Path.Combine(generatedRoot, "index.db");
    await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(generatedRoot, "synthetic"));
    long scan = await store.BeginScanAsync(root.Id);
    DateTime modified = DateTime.UtcNow.AddMinutes(-1);
    var metadata = Enumerable.Range(0, documentCount).Select(index =>
    {
        string path = Path.Combine(root.Path, $"meeting-{index:D4}.mp4");
        return new FileMetadata(Path.GetFileName(path), path, PathNormalizer.NormalizeSearchText(Path.GetFileName(path)),
            PathNormalizer.NormalizePath(path), ".MP4", 1_000_000 + index, modified, modified, DateTime.UtcNow,
            FileAttributes.Normal, false);
    }).ToArray();
    for (int offset = 0; offset < metadata.Length; offset += 500)
        await store.UpsertBatchAsync(root.Id, scan, metadata.Skip(offset).Take(500).ToArray());
    await store.CompleteScanAsync(root.Id, scan);
    var ingest = Stopwatch.StartNew();
    int stored = 0;
    while (stored < documentCount)
    {
        IReadOnlyList<MediaIndexCandidate> candidates = await store.GetPendingMediaAsync([".MP4"], "benchmark-v1", 16);
        if (candidates.Count == 0) break;
        foreach (MediaIndexCandidate candidate in candidates)
        {
            await store.StoreMediaTranscriptAsync(new MediaTranscriptDocument(candidate.ContentKey, candidate.Size,
                candidate.ModifiedUtc, "benchmark-v1", TimeSpan.FromMinutes(20),
                [new MediaTranscriptSegment(TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(42),
                    TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(48),
                    $"Firebase Remote Config rollout meeting {stored}")]));
            stored++;
        }
    }
    ingest.Stop();
    if (stored != documentCount) throw new InvalidOperationException($"Stored {stored} of {documentCount} transcripts.");
    var searches = new List<double>();
    for (int i = 0; i < 100; i++) searches.Add(await MeasureAsync(async () =>
    {
        IReadOnlyList<SearchResult> results = await store.SearchMediaAsync("Remote Config", 100);
        if (results.Count != 100 || results.Any(result => result.MatchTimestamp != TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(42)))
            throw new InvalidOperationException("Media search returned an unexpected result set.");
    }));

    var report = new
    {
        completedUtc = DateTime.UtcNow,
        machine = new { Environment.ProcessorCount, runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString() },
        model = new { LocalMediaCapabilities.ModelId, LocalMediaCapabilities.ModelRevision, LocalMediaCapabilities.Version, cpuOnly = true },
        source = new { source.Length, durationMilliseconds = 8_953, unchangedSha256 = sourceHash == Hash(sourcePath) },
        modelIntegrity = modelHash == Hash(model),
        inference = new
        {
            coldMilliseconds = cold,
            warmP50Milliseconds = Percentile(warm, 0.50),
            warmP95Milliseconds = Percentile(warm, 0.95),
            realTimeFactorP95 = Percentile(warm, 0.95) / 8_953,
            workerPeakWorkingSetBytes = peakWorkingSet,
        },
        transcriptIndex = new
        {
            documentCount,
            ingestMilliseconds = ingest.Elapsed.TotalMilliseconds,
            searchP50Milliseconds = Percentile(searches, 0.50),
            searchP95Milliseconds = Percentile(searches, 0.95),
            databaseBytes = new FileInfo(databasePath).Length,
        },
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

static void Require(MediaWorkerResponse response)
{
    if (!response.Success || response.Segments is null || response.Segments.Count == 0)
        throw new InvalidOperationException($"Media inference failed: {response.ErrorCode}: {response.ErrorMessage}");
}

static async Task<double> MeasureAsync(Func<Task> action) { var timer = Stopwatch.StartNew(); await action(); return timer.Elapsed.TotalMilliseconds; }
static double Percentile(List<double> values, double percentile) { values.Sort(); return values[(int)Math.Ceiling(values.Count * percentile) - 1]; }
static string Hash(string path) { using FileStream stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
static long? ReadPeakWorkingSet(int? id)
{
    if (id is null) return null;
    try { using Process process = Process.GetProcessById(id.Value); return process.PeakWorkingSet64; }
    catch (ArgumentException) { return null; }
}

static string FindRepository()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}
