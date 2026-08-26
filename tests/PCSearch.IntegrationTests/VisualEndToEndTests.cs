using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Visual;
using PCSearch.Windows.Ntfs;

namespace PCSearch.IntegrationTests;

public sealed class VisualEndToEndTests
{
    [Fact(Timeout = 120_000)]
    public async Task WatchedImagesHonorToggleAndConvergeAcrossModifyRenameDelete()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string carPath = Path.Combine(rootPath, "red-car-sea.png");
        string treePath = Path.Combine(rootPath, "green-tree.png");
        CreateScene(carPath, carScene: true);
        CreateScene(treePath, carScene: false);
        string originalCarHash = Hash(carPath);

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, identityProvider: new WindowsFileIdentityProvider());
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);

        Paths paths = Paths.Find();
        string settingsPath = Path.Combine(folder.Path, "data", "visual-settings.json");
        var settings = new JsonVisualSettingsStore(settingsPath);
        await settings.SaveAsync(new VisualSettings(false));
        var options = new VisualIndexingOptions(paths.Worker, paths.TextModel, paths.VisionModel, paths.Tokenizer,
            Path.Combine(folder.Path, "data", "visual.hnsw"), InferenceTimeout: TimeSpan.FromMinutes(2),
            BackgroundRateLimit: TimeSpan.Zero, WorkerIdleTimeout: TimeSpan.FromSeconds(5), WorkerHostPath: paths.DotNet);
        await using var client = new VisualWorkerClient(options);
        await using var vectors = new VisualVectorIndex(store, options);
        var service = new VisualIndexingService(store, client, vectors, options, settings, NullLogger<VisualIndexingService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(1_250);
            Assert.Empty(await store.ReadVisualEmbeddingsAsync());
            Assert.Empty(await service.SearchAsync("صورة فيها عربية حمرا على البحر"));

            await service.SetEnabledAsync(true);
            await EventuallyAsync(async () => (await store.ReadVisualEmbeddingsAsync()).Count == 2, "initial visual embeddings");
            Assert.Equal(originalCarHash, Hash(carPath));
            IReadOnlyList<SearchResult> visualResults = await service.SearchAsync("صورة فيها عربية حمرا على البحر");
            Assert.NotEmpty(visualResults);
            SearchResult best = visualResults[0];
            Assert.Equal("red-car-sea.png", best.Name);
            Assert.Equal(SearchMatchKind.Visual, best.MatchKind);

            StoredVisualEmbedding? before = null;
            foreach (StoredVisualEmbedding item in await store.ReadVisualEmbeddingsAsync())
            {
                if (Assert.Single(await store.GetVisualResultsAsync([new VisualEmbeddingMatch(item.Id, 1f)])).Name == "red-car-sea.png")
                {
                    before = item;
                    break;
                }
            }
            Assert.NotNull(before);
            await Task.Delay(30);
            CreateScene(carPath, carScene: false);
            await EventuallyAsync(async () =>
            {
                StoredVisualEmbedding? current = (await store.ReadVisualEmbeddingsAsync()).SingleOrDefault(item => item.ContentKey == before!.ContentKey);
                return current is not null && !current.Embedding.SequenceEqual(before.Embedding);
            }, "visual replacement after modification");

            string renamed = Path.Combine(rootPath, "renamed-tree.png");
            File.Move(carPath, renamed);
            await EventuallyAsync(async () => (await coordinator.SearchAsync("renamed-tree")).SingleOrDefault()?.Name == "renamed-tree.png", "rename metadata");
            await EventuallyAsync(async () =>
            {
                IReadOnlyList<StoredVisualEmbedding> currentEmbeddings = await store.ReadVisualEmbeddingsAsync();
                IReadOnlyList<SearchResult> mapped = await store.GetVisualResultsAsync(
                    currentEmbeddings.Select(item => new VisualEmbeddingMatch(item.Id, 1f)).ToArray());
                return mapped.Any(item => item.Name == "renamed-tree.png");
            }, "visual mapping after rename");

            File.Delete(renamed);
            await EventuallyAsync(async () => (await store.ReadVisualEmbeddingsAsync()).Count == 1, "deleted image cleanup");
            await service.SetEnabledAsync(false);
            Assert.Empty(await service.SearchAsync("green tree"));
            Assert.Single(await store.ReadVisualEmbeddingsAsync());
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string operation)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (await condition()) return;
            await Task.Delay(150);
        }
        Assert.Fail($"Timed out waiting for {operation}.");
    }

    private static void CreateScene(string path, bool carScene)
    {
        using var bitmap = new Bitmap(900, 900, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(carScene ? Color.LightSkyBlue : Color.LightYellow);
        if (carScene)
        {
            graphics.FillRectangle(Brushes.DodgerBlue, 0, 470, 900, 430);
            graphics.FillEllipse(Brushes.Gold, 665, 55, 150, 150);
            graphics.FillRectangle(Brushes.Red, 180, 500, 540, 210);
            graphics.FillPolygon(Brushes.DarkRed, [new Point(300, 500), new Point(390, 390), new Point(590, 390), new Point(670, 500)]);
            graphics.FillEllipse(Brushes.Black, 240, 650, 140, 140);
            graphics.FillEllipse(Brushes.Black, 550, 650, 140, 140);
        }
        else
        {
            graphics.FillRectangle(Brushes.ForestGreen, 0, 620, 900, 280);
            graphics.FillRectangle(Brushes.SaddleBrown, 410, 360, 80, 350);
            graphics.FillEllipse(Brushes.Green, 180, 60, 540, 500);
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed record Paths(string Worker, string DotNet, string TextModel, string VisionModel, string Tokenizer)
    {
        public static Paths Find()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
            Assert.NotNull(directory);
            string root = directory!.FullName;
            string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            string models = Path.Combine(root, "models", "visual", "siglip2-base-patch32-256");
            return new Paths(
                Path.Combine(root, "src", "PCSearch.VisualWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.VisualWorker.dll"),
                Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
                Path.Combine(models, LocalVisualCapabilities.TextModelFileName),
                Path.Combine(models, LocalVisualCapabilities.VisionModelFileName),
                Path.Combine(models, LocalVisualCapabilities.TokenizerFileName));
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.VisualIntegration", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path); }
        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
