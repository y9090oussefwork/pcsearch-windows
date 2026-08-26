using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PCSearch.Core.Models;
using PCSearch.Face;
using PCSearch.VectorSearch;

string root = FindRepositoryRoot();
string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
    ? "Release" : "Debug";
string worker = Path.Combine(root, "src", "PCSearch.FaceWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.FaceWorker.dll");
string dotnet = Path.Combine(root, ".tools", "dotnet", "dotnet.exe");
string detector = Path.Combine(root, "models", "face", "yunet", LocalFaceCapabilities.DetectorFileName);
string recognizer = Path.Combine(root, "models", "face", "face-reidentification-retail-0095", LocalFaceCapabilities.RecognizerFileName);
string fixtures = Path.Combine(root, "test-data", "face-fixtures");
string[] sources =
[
    Path.Combine(fixtures, "fictional-person-a-front.png"),
    Path.Combine(fixtures, "fictional-person-a-variant.png"),
    Path.Combine(fixtures, "fictional-group-three.png"),
];
Dictionary<string, string> sourceHashes = sources.ToDictionary(static path => path, Hash, StringComparer.OrdinalIgnoreCase);
string temporary = Path.Combine(Path.GetTempPath(), "PCSearch.FaceBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);

var options = new FaceIndexingOptions(worker, detector, recognizer, Path.Combine(temporary, "faces.hnsw"),
    WorkerHostPath: dotnet, WorkerThreads: 1, WorkerIdleTimeout: TimeSpan.FromSeconds(30));
await using var client = new FaceWorkerClient(options);
var coldTimer = Stopwatch.StartNew();
FaceWorkerResponse cold = await ProcessAsync(client, sources[0]);
coldTimer.Stop();
Ensure(cold.Success, cold.ErrorCode ?? "cold face inference failed");

var warmLatencies = new List<double>();
var allFaces = new List<DetectedFaceEmbedding>();
for (int index = 0; index < 24; index++)
{
    string path = sources[index % sources.Length];
    Stopwatch timer = Stopwatch.StartNew();
    FaceWorkerResponse response = await ProcessAsync(client, path);
    timer.Stop();
    Ensure(response.Success, response.ErrorCode ?? "warm face inference failed");
    warmLatencies.Add(timer.Elapsed.TotalMilliseconds);
    if (index < sources.Length) allFaces.AddRange(response.Faces);
}

VectorSearchRecord[] records = allFaces.Select((face, index) =>
    new VectorSearchRecord(index + 1L, face.Embedding, index + 1L)).ToArray();
await using var vectors = new ExistingHnswVectorEngine();
await vectors.InitializeAsync(new VectorCollectionDescriptor("face_benchmark", LocalFaceCapabilities.Version,
    Path.Combine(temporary, "faces.hnsw"), LocalFaceCapabilities.Dimensions, EfSearch: 160), records);
var queryLatencies = new List<double>(500);
int correct = 0;
for (int index = 0; index < 500; index++)
{
    VectorSearchRecord expected = records[index % records.Length];
    Stopwatch timer = Stopwatch.StartNew();
    IReadOnlyList<VectorSearchHit> hits = await vectors.SearchAsync(expected.Embedding, Math.Min(5, records.Length));
    timer.Stop();
    queryLatencies.Add(timer.Elapsed.TotalMilliseconds);
    if (hits.Count > 0 && hits[0].Id == expected.Id) correct++;
}

foreach ((string path, string originalHash) in sourceHashes)
    Ensure(string.Equals(Hash(path), originalHash, StringComparison.Ordinal), "A face benchmark source image changed.");

using Process process = Process.GetCurrentProcess();
var result = new
{
    schema = "pcsearch-face-benchmark-v1",
    measuredUtc = DateTime.UtcNow,
    model = new
    {
        version = LocalFaceCapabilities.Version,
        detectorSha256 = LocalFaceCapabilities.DetectorSha256,
        recognizerSha256 = LocalFaceCapabilities.RecognizerSha256,
        dimensions = LocalFaceCapabilities.Dimensions,
    },
    inference = new
    {
        coldMilliseconds = coldTimer.Elapsed.TotalMilliseconds,
        warmP50Milliseconds = Percentile(warmLatencies, 0.50),
        warmP95Milliseconds = Percentile(warmLatencies, 0.95),
        imagesPerSecond = 1000d / warmLatencies.Average(),
        detectedFacesInRepresentativeSet = allFaces.Count,
    },
    vectorQuery = new
    {
        backend = vectors.BackendId,
        indexedFaces = records.Length,
        p50Milliseconds = Percentile(queryLatencies, 0.50),
        p95Milliseconds = Percentile(queryLatencies, 0.95),
        p99Milliseconds = Percentile(queryLatencies, 0.99),
        topOneRecall = correct / 500d,
    },
    peakWorkingSetBytes = process.PeakWorkingSet64,
    sourceIntegrity = true,
};

string output = Path.Combine(root, "artifacts", "benchmarks", "face-v1.1.json");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(output, json);
Console.WriteLine(json);

static async Task<FaceWorkerResponse> ProcessAsync(FaceWorkerClient client, string path)
{
    var file = new FileInfo(path);
    return await client.DetectAndEmbedAsync(path, file.Length, file.LastWriteTimeUtc);
}

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
}

static string Hash(string path)
{
    using FileStream stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static double Percentile(List<double> values, double percentile)
{
    values.Sort();
    int index = Math.Clamp((int)Math.Ceiling(values.Count * percentile) - 1, 0, values.Count - 1);
    return values[index];
}

static void Ensure(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
