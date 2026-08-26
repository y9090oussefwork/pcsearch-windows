using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Visual;

string repository = FindRepository();
string output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(repository, "artifacts", "benchmarks", "phase8-visual.json");
string generatedRoot = Path.Combine(repository, "test-data", "visual-benchmark", Guid.NewGuid().ToString("N"));
string allowedRoot = Path.GetFullPath(Path.Combine(repository, "test-data", "visual-benchmark")) + Path.DirectorySeparatorChar;
if (!Path.GetFullPath(generatedRoot).StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Benchmark path escaped test-data.");
Directory.CreateDirectory(generatedRoot);
try
{
    string configuration = "Release";
    string worker = Path.Combine(repository, "src", "PCSearch.VisualWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.VisualWorker.dll");
    string dotnet = Path.Combine(repository, ".tools", "dotnet", "dotnet.exe");
    string models = Path.Combine(repository, "models", "visual", "siglip2-base-patch32-256");
    string textModel = Path.Combine(models, LocalVisualCapabilities.TextModelFileName);
    string visionModel = Path.Combine(models, LocalVisualCapabilities.VisionModelFileName);
    string tokenizer = Path.Combine(models, LocalVisualCapabilities.TokenizerFileName);
    string image = Path.Combine(generatedRoot, "high-resolution-red-car.png");
    CreateImage(image);
    string sourceHash = Hash(image);
    FileInfo source = new(image);
    var options = new VisualIndexingOptions(worker, textModel, visionModel, tokenizer,
        Path.Combine(generatedRoot, "vectors.hnsw"), InferenceTimeout: TimeSpan.FromMinutes(2),
        BackgroundRateLimit: TimeSpan.Zero, WorkerIdleTimeout: TimeSpan.FromMinutes(2), WorkerHostPath: dotnet);
    await using var client = new VisualWorkerClient(options);

    double coldImage = await MeasureAsync(async () => Require(await client.EmbedImageAsync(image, source.Length, source.LastWriteTimeUtc)));
    var warmImages = new List<double>();
    for (int i = 0; i < 20; i++) warmImages.Add(await MeasureAsync(async () => Require(await client.EmbedImageAsync(image, source.Length, source.LastWriteTimeUtc))));
    double coldText = await MeasureAsync(async () => Require(await client.EmbedTextAsync("صورة فيها عربية حمرا على البحر")));
    var warmTexts = new List<double>();
    for (int i = 0; i < 20; i++) warmTexts.Add(await MeasureAsync(async () => Require(await client.EmbedTextAsync(i % 2 == 0 ? "صورة فيها عربية حمرا على البحر" : "a red car beside the sea"))));

    ProcessMetrics textProcess = ReadProcess(client.ActiveTextWorkerProcessId);
    ProcessMetrics imageProcess = ReadProcess(client.ActiveImageWorkerProcessId);

    const int vectorCount = 2_000;
    string databasePath = Path.Combine(generatedRoot, "index.db");
    await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(generatedRoot, "synthetic"));
    long scan = await store.BeginScanAsync(root.Id);
    DateTime modified = DateTime.UtcNow.AddMinutes(-1);
    var metadata = Enumerable.Range(0, vectorCount).Select(index =>
    {
        string path = Path.Combine(root.Path, $"image-{index:D5}.jpg");
        return new FileMetadata(Path.GetFileName(path), path, PathNormalizer.NormalizeSearchText(Path.GetFileName(path)),
            PathNormalizer.NormalizePath(path), ".JPG", 4_096 + index, modified, modified, DateTime.UtcNow,
            FileAttributes.Normal, false);
    }).ToArray();
    for (int offset = 0; offset < metadata.Length; offset += 500)
        await store.UpsertBatchAsync(root.Id, scan, metadata.Skip(offset).Take(500).ToArray());
    await store.CompleteScanAsync(root.Id, scan);
    var ingest = Stopwatch.StartNew();
    int vectorSeed = 100;
    int storedCount = 0;
    while (storedCount < vectorCount)
    {
        IReadOnlyList<VisualIndexCandidate> candidates = await store.GetPendingVisualAsync([".JPG"], "benchmark-v1", 32);
        if (candidates.Count == 0) break;
        foreach (VisualIndexCandidate candidate in candidates)
        {
            await store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(candidate.ContentKey, candidate.Size,
                candidate.ModifiedUtc, "benchmark-v1", RandomVector(vectorSeed++)));
            storedCount++;
        }
    }
    ingest.Stop();
    if (storedCount != vectorCount) throw new InvalidOperationException($"Stored {storedCount} of {vectorCount} benchmark vectors.");

    var build = Stopwatch.StartNew();
    var vectors = new VisualVectorIndex(store, options);
    await vectors.EnsureInitializedAsync();
    build.Stop();
    float[] query = RandomVector(120);
    var searches = new List<double>();
    for (int i = 0; i < 100; i++) searches.Add(await MeasureAsync(async () =>
    {
        IReadOnlyList<VisualEmbeddingMatch> matches = await vectors.SearchAsync(query, 100);
        if (matches.Count != 100) throw new InvalidOperationException("Persistent visual index returned the wrong result count.");
    }));

    await vectors.DisposeAsync();
    var reopen = Stopwatch.StartNew();
    await using var reopened = new VisualVectorIndex(store, options);
    await reopened.EnsureInitializedAsync();
    reopen.Stop();
    if (reopened.Count != vectorCount) throw new InvalidOperationException("Reopened visual index count changed.");

        var report = new
        {
            completedUtc = DateTime.UtcNow,
            machine = new { Environment.ProcessorCount, runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString() },
            model = new { LocalVisualCapabilities.ModelId, LocalVisualCapabilities.ModelRevision, LocalVisualCapabilities.Version,
                LocalVisualCapabilities.Dimensions, LocalVisualCapabilities.ImageSize, cpuOnly = true },
            source = new { source.Length, width = 2048, height = 1536, unchangedSha256 = sourceHash == Hash(image) },
            inference = new
            {
                coldImageMilliseconds = coldImage,
                warmImageP50Milliseconds = Percentile(warmImages, 0.50),
                warmImageP95Milliseconds = Percentile(warmImages, 0.95),
                coldArabicTextMilliseconds = coldText,
                warmTextP50Milliseconds = Percentile(warmTexts, 0.50),
                warmTextP95Milliseconds = Percentile(warmTexts, 0.95),
                textWorkerPeakWorkingSetBytes = textProcess.PeakWorkingSetBytes,
                imageWorkerPeakWorkingSetBytes = imageProcess.PeakWorkingSetBytes,
            },
            persistentIndex = new
            {
                vectorCount,
                sqliteStoreMilliseconds = ingest.Elapsed.TotalMilliseconds,
                hnswBuildMilliseconds = build.Elapsed.TotalMilliseconds,
                hnswQueryP50Milliseconds = Percentile(searches, 0.50),
                hnswQueryP95Milliseconds = Percentile(searches, 0.95),
                reopenMilliseconds = reopen.Elapsed.TotalMilliseconds,
                indexBytes = new FileInfo(options.VectorIndexPath).Length,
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

static void Require(VisualWorkerResponse response)
{
    if (!response.Success || response.Embedding?.Length != LocalVisualCapabilities.Dimensions)
        throw new InvalidOperationException($"Visual inference failed: {response.ErrorCode}: {response.ErrorMessage}");
}

static async Task<double> MeasureAsync(Func<Task> action) { var timer = Stopwatch.StartNew(); await action(); return timer.Elapsed.TotalMilliseconds; }
static double Percentile(List<double> values, double percentile) { values.Sort(); return values[(int)Math.Ceiling(values.Count * percentile) - 1]; }
static string Hash(string path) { using FileStream stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
static ProcessMetrics ReadProcess(int? id)
{
    if (id is null) return new ProcessMetrics(null);
    try { using Process process = Process.GetProcessById(id.Value); return new ProcessMetrics(process.PeakWorkingSet64); }
    catch (ArgumentException) { return new ProcessMetrics(null); }
}

static float[] RandomVector(int seed)
{
    var random = new Random(seed); var vector = new float[LocalVisualCapabilities.Dimensions]; double norm = 0;
    for (int i = 0; i < vector.Length; i++) { vector[i] = (float)(random.NextDouble() * 2 - 1); norm += vector[i] * vector[i]; }
    float scale = (float)(1 / Math.Sqrt(norm)); for (int i = 0; i < vector.Length; i++) vector[i] *= scale; return vector;
}

static void CreateImage(string path)
{
    using var bitmap = new Bitmap(2048, 1536, PixelFormat.Format24bppRgb); using Graphics graphics = Graphics.FromImage(bitmap);
    graphics.Clear(Color.LightSkyBlue); graphics.FillRectangle(Brushes.DodgerBlue, 0, 780, 2048, 756);
    graphics.FillRectangle(Brushes.Red, 420, 760, 1200, 360); graphics.FillEllipse(Brushes.Black, 560, 1020, 270, 270);
    graphics.FillEllipse(Brushes.Black, 1230, 1020, 270, 270); bitmap.Save(path, ImageFormat.Png);
}

static string FindRepository()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}

internal sealed record ProcessMetrics(long? PeakWorkingSetBytes);
