using System.Security.Cryptography;
using PCSearch.Core.Models;
using PCSearch.Face;

namespace PCSearch.Face.Tests;

public sealed class FaceWorkerAcceptanceTests
{
    [Fact(Timeout = 180_000)]
    public async Task GeneratedFixturesDetectMultipleFacesAndSeparateSameFromDifferentPeople()
    {
        FaceTestPaths paths = FaceTestPaths.Find();
        string front = paths.Fixture("fictional-person-a-front.png");
        string variant = paths.Fixture("fictional-person-a-variant.png");
        string group = paths.Fixture("fictional-group-three.png");
        string frontHash = Hash(front), variantHash = Hash(variant), groupHash = Hash(group), detectorHash = Hash(paths.Detector);

        await using var client = new FaceWorkerClient(paths.Options());
        FaceWorkerResponse frontResponse = await Process(client, front);
        FaceWorkerResponse repeated = await Process(client, front);
        FaceWorkerResponse variantResponse = await Process(client, variant);
        FaceWorkerResponse groupResponse = await Process(client, group);

        DetectedFaceEmbedding first = Assert.Single(frontResponse.Faces);
        DetectedFaceEmbedding second = Assert.Single(variantResponse.Faces);
        Assert.Equal(3, groupResponse.Faces.Count);
        Assert.Equal(first.Embedding, Assert.Single(repeated.Faces).Embedding);
        Assert.InRange(Norm(first.Embedding), 0.999f, 1.001f);
        float same = Dot(first.Embedding, second.Embedding);
        float mostSimilarDifferent = groupResponse.Faces.Max(face => Dot(first.Embedding, face.Embedding));
        Assert.True(same > 0.85f, $"same-person similarity was {same}");
        Assert.True(mostSimilarDifferent < LocalFaceCapabilities.DefaultSearchThreshold,
            $"different-person similarity was {mostSimilarDifferent}");
        Assert.Equal(frontHash, Hash(front)); Assert.Equal(variantHash, Hash(variant));
        Assert.Equal(groupHash, Hash(group)); Assert.Equal(detectorHash, Hash(paths.Detector));
    }

    [Fact(Timeout = 180_000)]
    public async Task UnicodePathCorruptInputRecoveryAndIdleUnloadAreIsolated()
    {
        FaceTestPaths paths = FaceTestPaths.Find();
        using var folder = new TemporaryFolder();
        string unicode = Path.Combine(folder.Path, "صور عربية", "وجه تجريبي.png");
        Directory.CreateDirectory(Path.GetDirectoryName(unicode)!);
        File.Copy(paths.Fixture("fictional-person-a-front.png"), unicode);
        string corrupt = Path.Combine(folder.Path, "تالف.png"); await File.WriteAllBytesAsync(corrupt, [1, 2, 3, 4, 5]);

        await using var client = new FaceWorkerClient(paths.Options(idle: TimeSpan.FromSeconds(3)));
        FaceWorkerResponse failure = await Process(client, corrupt);
        Assert.False(failure.Success); Assert.Equal("inference_failed", failure.ErrorCode);
        FaceWorkerResponse recovered = await Process(client, unicode);
        Assert.True(recovered.Success, recovered.ErrorCode + ": " + recovered.ErrorMessage);
        Assert.Single(recovered.Faces);
        int processId = Assert.IsType<int>(client.ActiveWorkerProcessId);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Null(client.ActiveWorkerProcessId);
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(processId));
    }

    private static async Task<FaceWorkerResponse> Process(FaceWorkerClient client, string path)
    { var file = new FileInfo(path); return await client.DetectAndEmbedAsync(path, file.Length, file.LastWriteTimeUtc); }
    private static float Norm(float[] values) => MathF.Sqrt(values.Sum(static value => value * value));
    private static float Dot(float[] left, float[] right) { float value = 0; for (int i = 0; i < left.Length; i++) value += left[i] * right[i]; return value; }
    private static string Hash(string path) { using FileStream stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
}

internal sealed record FaceTestPaths(string Root, string Worker, string DotNet, string Detector, string Recognizer, string Fixtures)
{
    public static FaceTestPaths Find()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        string root = directory!.FullName;
        string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        return new(root,
            Path.Combine(root, "src", "PCSearch.FaceWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.FaceWorker.dll"),
            Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
            Path.Combine(root, "models", "face", "yunet", LocalFaceCapabilities.DetectorFileName),
            Path.Combine(root, "models", "face", "face-reidentification-retail-0095", LocalFaceCapabilities.RecognizerFileName),
            Path.Combine(root, "test-data", "face-fixtures"));
    }
    public string Fixture(string name) => Path.Combine(Fixtures, name);
    public FaceIndexingOptions Options(string? vectorPath = null, TimeSpan? idle = null) => new(
        Worker, Detector, Recognizer, vectorPath ?? Path.Combine(Path.GetTempPath(), "PCSearch.Face.Tests", Guid.NewGuid().ToString("N"), "faces.hnsw"),
        WorkerIdleTimeout: idle ?? TimeSpan.FromSeconds(10), WorkerHostPath: DotNet, WorkerThreads: 1);
}

internal sealed class TemporaryFolder : IDisposable
{
    public TemporaryFolder() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.Face.Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path); }
    public string Path { get; }
    public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
}
