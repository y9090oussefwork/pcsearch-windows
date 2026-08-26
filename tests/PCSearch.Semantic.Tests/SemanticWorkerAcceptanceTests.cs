using System.Diagnostics;
using System.Security.Cryptography;
using PCSearch.Semantic;

namespace PCSearch.Semantic.Tests;

public sealed class SemanticWorkerAcceptanceTests
{
    [Fact(Timeout = 60_000)]
    public async Task BundledModelEmbedsArabicEnglishAndCrossLanguageWithoutChangingAssets()
    {
        SemanticTestPaths paths = SemanticTestPaths.Find();
        string modelHashBefore = Hash(paths.ModelPath);
        string tokenizerHashBefore = Hash(paths.TokenizerPath);
        await using var client = new SemanticWorkerClient(paths.CreateOptions(workerIdleTimeout: TimeSpan.FromSeconds(3)));

        SemanticWorkerResponse query = await client.EmbedAsync(
            SemanticEmbeddingKind.Query,
            "طريقة دفع فاتورة الكهرباء للمنزل");
        SemanticWorkerResponse arabic = await client.EmbedAsync(
            SemanticEmbeddingKind.Passage,
            "شرح دفع فاتورة الكهرباء المنزلية وترشيد استهلاك الطاقة");
        SemanticWorkerResponse english = await client.EmbedAsync(
            SemanticEmbeddingKind.Passage,
            "Instructions for paying a household electricity bill and reducing energy use");
        SemanticWorkerResponse unrelated = await client.EmbedAsync(
            SemanticEmbeddingKind.Passage,
            "A football training schedule and match results for the weekend");

        Assert.All([query, arabic, english, unrelated], response =>
        {
            Assert.True(response.Success, response.ErrorCode + ": " + response.ErrorMessage);
            Assert.Equal(LocalSemanticCapabilities.Dimensions, response.Embedding?.Length);
            Assert.InRange(Norm(response.Embedding!), 0.999f, 1.001f);
            Assert.InRange(response.TokenCount, 3, LocalSemanticCapabilities.MaximumTokens);
        });
        float unrelatedScore = Cosine(query.Embedding!, unrelated.Embedding!);
        Assert.True(Cosine(query.Embedding!, arabic.Embedding!) > unrelatedScore + 0.04f);
        Assert.True(Cosine(query.Embedding!, english.Embedding!) > unrelatedScore + 0.02f);
        Assert.Equal(LocalSemanticCapabilities.ModelSha256, modelHashBefore);
        Assert.Equal(LocalSemanticCapabilities.TokenizerSha256, tokenizerHashBefore);
        Assert.Equal(modelHashBefore, Hash(paths.ModelPath));
        Assert.Equal(tokenizerHashBefore, Hash(paths.TokenizerPath));
    }

    [Fact(Timeout = 20_000)]
    public async Task WorkerExitsAfterConfiguredIdlePeriodAndMissingWorkerFailsClosed()
    {
        SemanticTestPaths paths = SemanticTestPaths.Find();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = paths.DotNetPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        process.StartInfo.ArgumentList.Add(paths.WorkerPath);
        process.StartInfo.ArgumentList.Add("--serve");
        process.StartInfo.ArgumentList.Add("--model");
        process.StartInfo.ArgumentList.Add(paths.ModelPath);
        process.StartInfo.ArgumentList.Add("--tokenizer");
        process.StartInfo.ArgumentList.Add(paths.TokenizerPath);
        process.StartInfo.ArgumentList.Add("--idle-seconds");
        process.StartInfo.ArgumentList.Add("1");
        process.Start();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, process.ExitCode);

        SemanticIndexingOptions missing = paths.CreateOptions() with
        {
            WorkerExecutablePath = Path.Combine(paths.RepositoryRoot, "missing-semantic-worker.exe"),
        };
        await using var client = new SemanticWorkerClient(missing);
        SemanticWorkerResponse response = await client.EmbedAsync(SemanticEmbeddingKind.Query, "local search");
        Assert.False(response.Success);
        Assert.Equal("worker_failed", response.ErrorCode);
    }

    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static float Norm(float[] vector) => MathF.Sqrt(vector.Sum(static value => value * value));

    private static float Cosine(float[] left, float[] right)
    {
        float dot = 0;
        for (int index = 0; index < left.Length; index++)
        {
            dot += left[index] * right[index];
        }

        return dot;
    }
}

internal sealed record SemanticTestPaths(
    string RepositoryRoot,
    string WorkerPath,
    string DotNetPath,
    string ModelPath,
    string TokenizerPath)
{
    public static SemanticTestPaths Find()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        string configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string root = directory.FullName;
        string worker = Path.Combine(
            root,
            "src",
            "PCSearch.SemanticWorker",
            "bin",
            configuration,
            "net10.0-windows",
            "win-x64",
            "PCSearch.SemanticWorker.dll");
        string dotnet = Path.Combine(root, ".tools", "dotnet", "dotnet.exe");
        string modelRoot = Path.Combine(root, "models", "semantic", "multilingual-e5-small");
        Assert.True(File.Exists(worker), $"Semantic worker was not built at {worker}.");
        Assert.True(File.Exists(dotnet), $"Local .NET host was not found at {dotnet}.");
        return new SemanticTestPaths(
            root,
            worker,
            dotnet,
            Path.Combine(modelRoot, LocalSemanticCapabilities.ModelFileName),
            Path.Combine(modelRoot, LocalSemanticCapabilities.TokenizerFileName));
    }

    public SemanticIndexingOptions CreateOptions(TimeSpan? workerIdleTimeout = null) => new(
        WorkerPath,
        ModelPath,
        TokenizerPath,
        Path.Combine(Path.GetTempPath(), "PCSearch.SemanticTests", Guid.NewGuid().ToString("N"), "semantic.hnsw"),
        InferenceTimeout: TimeSpan.FromSeconds(30),
        BackgroundRateLimit: TimeSpan.Zero,
        WorkerIdleTimeout: workerIdleTimeout,
        WorkerHostPath: DotNetPath);
}
