using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Content;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Semantic;
using PCSearch.Windows.Ntfs;

namespace PCSearch.IntegrationTests;

public sealed class SemanticEndToEndTests
{
    [Fact(Timeout = 90_000)]
    public async Task RealFolderConvergesToCrossLanguageSemanticResultsAndTracksRenameModifyDelete()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string document = Path.Combine(rootPath, "energy-guide.txt");
        await File.WriteAllTextAsync(
            document,
            "Household electricity bill payment instructions and ways to reduce monthly energy consumption.");
        string originalHash = Hash(document);

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, identityProvider: new WindowsFileIdentityProvider());
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);
        IndexRoot indexedRoot = await store.GetOrCreateRootAsync(rootPath);
        Assert.False(await store.HasActiveScanAsync(indexedRoot.Id));
        Assert.Single(await store.GetPendingContentAsync(
            LocalContentExtractor.Extensions,
            LocalContentExtractor.Version,
            8));

        IntegrationPaths paths = IntegrationPaths.Find();
        var contentOptions = new ContentIndexingOptions(
            paths.ContentWorkerPath,
            ExtractionTimeout: TimeSpan.FromSeconds(15),
            MaximumConcurrency: 1);
        await using var contentClient = new ContentWorkerClient(contentOptions);
        var contentService = new ContentIndexingService(
            store,
            contentClient,
            contentOptions,
            NullLogger<ContentIndexingService>.Instance);

        var semanticOptions = new SemanticIndexingOptions(
            paths.SemanticWorkerPath,
            paths.ModelPath,
            paths.TokenizerPath,
            Path.Combine(folder.Path, "data", "semantic.hnsw"),
            InferenceTimeout: TimeSpan.FromSeconds(30),
            BackgroundRateLimit: TimeSpan.Zero,
            WorkerIdleTimeout: TimeSpan.FromSeconds(5),
            WorkerHostPath: paths.DotNetPath);
        await using var semanticClient = new SemanticWorkerClient(semanticOptions);
        await using var vectors = new SemanticVectorIndex(store, semanticOptions);
        var semanticService = new SemanticIndexingService(
            store,
            semanticClient,
            vectors,
            semanticOptions,
            NullLogger<SemanticIndexingService>.Instance);

        await contentService.StartAsync(CancellationToken.None);
        await semanticService.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(async () => (await store.ReadSemanticChunksAsync()).Count == 1, "initial semantic embedding");
            Assert.Equal(originalHash, Hash(document));

            SearchResult crossLanguage = Assert.Single(await semanticService.SearchAsync("كيفية دفع فاتورة الكهرباء المنزلية"));
            Assert.Equal("energy-guide.txt", crossLanguage.Name);
            Assert.Equal(SearchMatchKind.Semantic, crossLanguage.MatchKind);
            Assert.Contains("electricity bill", crossLanguage.Snippet, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await semanticService.SearchAsync("football training schedule and weekend match results"));

            string renamed = Path.Combine(rootPath, "renamed-energy-guide.txt");
            File.Move(document, renamed);
            await EventuallyAsync(async () =>
            {
                SearchResult? result = (await coordinator.SearchAsync("renamed-energy-guide")).SingleOrDefault();
                return result?.Name == "renamed-energy-guide.txt";
            }, "rename propagation");
            await EventuallyAsync(async () =>
            {
                IReadOnlyList<StoredSemanticChunk> chunks = await store.ReadSemanticChunksAsync();
                IReadOnlyList<SearchResult> mapped = await store.GetSemanticResultsAsync(
                    chunks.Select(static chunk => new SemanticChunkMatch(chunk.Id, 1f)).ToArray());
                return mapped.SingleOrDefault()?.Name == "renamed-energy-guide.txt";
            }, "semantic mapping after rename");
            SearchResult renamedResult = Assert.Single(await semanticService.SearchAsync("كيفية دفع فاتورة الكهرباء المنزلية"));
            Assert.Equal("renamed-energy-guide.txt", renamedResult.Name);

            await Task.Delay(30);
            await File.WriteAllTextAsync(renamed, "A garden planting calendar for tomatoes, herbs, and spring flowers.");
            await EventuallyAsync(async () =>
            {
                IReadOnlyList<StoredSemanticChunk> chunks = await store.ReadSemanticChunksAsync();
                return chunks.Any(chunk => chunk.Text.Contains("garden planting", StringComparison.OrdinalIgnoreCase));
            }, "semantic replacement after content modification");

            File.Delete(renamed);
            await EventuallyAsync(async () =>
                (await coordinator.SearchAsync("renamed-energy-guide")).Count == 0,
                "delete propagation");
            Assert.Empty(await semanticService.SearchAsync("garden planting calendar"));
        }
        finally
        {
            await semanticService.StopAsync(CancellationToken.None);
            semanticService.Dispose();
            await contentService.StopAsync(CancellationToken.None);
            contentService.Dispose();
        }
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string operation)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(25))
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(150);
        }

        Assert.Fail($"Timed out waiting for {operation}.");
    }

    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record IntegrationPaths(
        string ContentWorkerPath,
        string SemanticWorkerPath,
        string DotNetPath,
        string ModelPath,
        string TokenizerPath)
    {
        public static IntegrationPaths Find()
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
            string semanticOutput = Path.Combine(root, "src", "PCSearch.SemanticWorker", "bin", configuration, "net10.0-windows", "win-x64");
            string modelRoot = Path.Combine(root, "models", "semantic", "multilingual-e5-small");
            var result = new IntegrationPaths(
                Path.Combine(root, "src", "PCSearch.ContentWorker", "bin", configuration, "net10.0-windows", "PCSearch.ContentWorker.exe"),
                Path.Combine(semanticOutput, "PCSearch.SemanticWorker.dll"),
                Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
                Path.Combine(modelRoot, LocalSemanticCapabilities.ModelFileName),
                Path.Combine(modelRoot, LocalSemanticCapabilities.TokenizerFileName));
            Assert.True(File.Exists(result.ContentWorkerPath));
            Assert.True(File.Exists(result.SemanticWorkerPath));
            Assert.True(File.Exists(result.DotNetPath));
            return result;
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.SemanticIntegration", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
