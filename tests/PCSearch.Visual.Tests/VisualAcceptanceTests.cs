using System.Security.Cryptography;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Visual;
using PCSearch.VectorSearch;

namespace PCSearch.Visual.Tests;

public sealed class VisualAcceptanceTests
{
    [Fact(Timeout = 180_000)]
    public async Task WorkerEmbedsDownscaledImagesAndArabicTextWithoutChangingSourcesOrModels()
    {
        VisualTestPaths paths = VisualTestPaths.Find();
        using var folder = new TemporaryFolder();
        string carPath = Path.Combine(folder.Path, "red-car-sea.png");
        string treePath = Path.Combine(folder.Path, "green-tree.png");
        CreateScene(carPath, carScene: true);
        CreateScene(treePath, carScene: false);
        string carHash = Hash(carPath);
        string modelHash = Hash(paths.VisionModelPath);

        await using var client = new VisualWorkerClient(paths.CreateOptions());
        FileInfo car = new(carPath);
        FileInfo tree = new(treePath);
        VisualWorkerResponse query = await client.EmbedTextAsync("صورة فيها عربية حمرا على البحر");
        VisualWorkerResponse carResult = await client.EmbedImageAsync(car.FullName, car.Length, car.LastWriteTimeUtc);
        VisualWorkerResponse treeResult = await client.EmbedImageAsync(tree.FullName, tree.Length, tree.LastWriteTimeUtc);

        Assert.All([query, carResult, treeResult], response =>
        {
            Assert.True(response.Success, response.ErrorCode + ": " + response.ErrorMessage);
            Assert.Equal(LocalVisualCapabilities.Dimensions, response.Embedding?.Length);
            Assert.InRange(Norm(response.Embedding!), 0.999f, 1.001f);
        });
        Assert.Equal(9, query.InputUnits);
        Assert.True(Cosine(query.Embedding!, carResult.Embedding!) > Cosine(query.Embedding!, treeResult.Embedding!));
        Assert.Equal(carHash, Hash(carPath));
        Assert.Equal(modelHash, Hash(paths.VisionModelPath));

        VisualWorkerResponse stale = await client.EmbedImageAsync(car.FullName, car.Length + 1, car.LastWriteTimeUtc);
        Assert.False(stale.Success);
        Assert.Equal("source_changed", stale.ErrorCode);
    }

    [Fact(Timeout = 180_000)]
    public async Task CorruptImageFailsClosedWorkerRecoversAndUnloadsWhenIdle()
    {
        VisualTestPaths paths = VisualTestPaths.Find();
        using var folder = new TemporaryFolder();
        string corruptPath = Path.Combine(folder.Path, "corrupt-image.png");
        string validPath = Path.Combine(folder.Path, "recovery-image.png");
        await File.WriteAllBytesAsync(corruptPath, Enumerable.Range(0, 512).Select(static value => (byte)value).ToArray());
        CreateScene(validPath, carScene: true);
        FileInfo corrupt = new(corruptPath);
        FileInfo valid = new(validPath);

        await using var client = new VisualWorkerClient(paths.CreateOptions());
        VisualWorkerResponse failure = await client.EmbedImageAsync(corrupt.FullName, corrupt.Length, corrupt.LastWriteTimeUtc);
        Assert.False(failure.Success);
        Assert.Equal("inference_failed", failure.ErrorCode);
        int workerProcessId = Assert.IsType<int>(client.ActiveImageWorkerProcessId);

        VisualWorkerResponse recovered = await client.EmbedImageAsync(valid.FullName, valid.Length, valid.LastWriteTimeUtc);
        Assert.True(recovered.Success, recovered.ErrorCode + ": " + recovered.ErrorMessage);
        Assert.Equal(workerProcessId, client.ActiveImageWorkerProcessId);

        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Null(client.ActiveImageWorkerProcessId);
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(workerProcessId));
    }

    [Fact]
    public async Task VisualRowsArePersistentStaleSafeAndSeparateFromOcr()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow.AddMinutes(-1);
        string path = Path.Combine(root.Path, "scene.png");
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(path, 1024, modified));
        await store.CompleteScanAsync(root.Id, scan);

        VisualIndexCandidate candidate = Assert.Single(await store.GetPendingVisualAsync([".PNG"], "visual-v1"));
        VisualStoreResult stored = await store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "visual-v1", UnitVector(7)));
        Assert.True(stored.Stored);
        Assert.NotNull(stored.AddedEmbedding);
        Assert.Empty(await store.GetPendingVisualAsync([".PNG"], "visual-v1"));
        Assert.Single(await store.ReadVisualEmbeddingsAsync());
        SearchResult result = Assert.Single(await store.GetVisualResultsAsync([
            new VisualEmbeddingMatch(stored.AddedEmbedding!.Id, 0.52f),
        ]));
        Assert.Equal(SearchMatchKind.Visual, result.MatchKind);
        Assert.Equal("Visual match", result.Snippet);

        VisualStoreResult stale = await store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(
            candidate.ContentKey, candidate.Size + 1, candidate.ModifiedUtc, "visual-v1", UnitVector(8)));
        Assert.False(stale.Stored);

        VisualIndexCandidate upgraded = Assert.Single(await store.GetPendingVisualAsync([".PNG"], "visual-v2"));
        Assert.True((await store.RecordVisualFailureAsync(upgraded, "visual-v2", "decode_failed")).Stored);
        Assert.Empty(await store.GetPendingVisualAsync([".PNG"], "visual-v2"));
        Assert.Empty(await store.ReadVisualEmbeddingsAsync());
    }

    [Fact]
    public async Task VectorIndexReopensAndDisabledPreferencePersists()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "index.db");
        string vectorPath = Path.Combine(folder.Path, "visual.hnsw");
        await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow;
        string path = Path.Combine(root.Path, "photo.jpg");
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(path, 2048, modified));
        await store.CompleteScanAsync(root.Id, scan);
        VisualIndexCandidate candidate = Assert.Single(await store.GetPendingVisualAsync([".JPG"], "visual-v1"));
        VisualStoreResult stored = await store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "visual-v1", UnitVector(11)));
        VisualIndexingOptions options = new("unused.exe", "text.onnx", "vision.onnx", "tokenizer.model", vectorPath);
        await using (var index = new VisualVectorIndex(store, options))
        {
            await index.EnsureInitializedAsync();
            await index.ApplyAsync(stored);
            VisualEmbeddingMatch match = Assert.Single(await index.SearchAsync(UnitVector(11), 5));
            Assert.Equal(stored.AddedEmbedding!.Id, match.EmbeddingId);
            Assert.InRange(match.Similarity, 0.999f, 1.001f);
        }
        await using (var reopened = new VisualVectorIndex(store, options))
        {
            await reopened.EnsureInitializedAsync();
            Assert.Single(await reopened.SearchAsync(UnitVector(11), 5));
        }

        string settingsPath = Path.Combine(folder.Path, "visual-settings.json");
        var settings = new JsonVisualSettingsStore(settingsPath);
        await settings.SaveAsync(new VisualSettings(false));
        Assert.False((await settings.LoadAsync()).Enabled);
    }

    [Fact(Timeout = 180_000)]
    public async Task ImageQueryFindsNearDuplicateAndPreservesSourceBytes()
    {
        VisualTestPaths paths = VisualTestPaths.Find();
        using var folder = new TemporaryFolder();
        string files = Path.Combine(folder.Path, "صور الاختبار");
        Directory.CreateDirectory(files);
        string queryPath = Path.Combine(files, "سيارة أصلية.png");
        string similarPath = Path.Combine(files, "سيارة مشابهة.png");
        CreateScene(queryPath, carScene: true);
        File.Copy(queryPath, similarPath);
        string queryHash = Hash(queryPath);

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "image-query.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(files);
        long scan = await store.BeginScanAsync(root.Id);
        foreach (string path in new[] { queryPath, similarPath })
        {
            var info = new FileInfo(path);
            await store.UpsertAsync(root.Id, scan, Metadata(path, info.Length, info.LastWriteTimeUtc));
        }
        await store.CompleteScanAsync(root.Id, scan);

        VisualIndexingOptions options = paths.CreateOptions() with
        {
            VectorIndexPath = Path.Combine(folder.Path, "image-query.hnsw"),
            BackgroundRateLimit = TimeSpan.Zero,
        };
        await using var worker = new VisualWorkerClient(options);
        foreach (VisualIndexCandidate candidate in await store.GetPendingVisualAsync([".PNG"], LocalVisualCapabilities.Version, 10))
        {
            VisualWorkerResponse embedded = await worker.EmbedImageAsync(candidate.FullPath, candidate.Size, candidate.ModifiedUtc);
            Assert.True(embedded.Success, embedded.ErrorCode + ": " + embedded.ErrorMessage);
            Assert.True((await store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(
                candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, LocalVisualCapabilities.Version, embedded.Embedding!))).Stored);
        }

        await using var vectors = new VisualVectorIndex(store, options);
        var settings = new JsonVisualSettingsStore(Path.Combine(folder.Path, "visual-settings.json"));
        var service = new VisualIndexingService(store, worker, vectors, options, settings, NullLogger<VisualIndexingService>.Instance);
        SearchResult match = Assert.Single(await service.SearchByImageAsync(queryPath, 10));
        Assert.Equal(similarPath, match.FullPath, ignoreCase: true);
        Assert.Equal(SearchMatchKind.Visual, match.MatchKind);
        Assert.Equal(queryHash, Hash(queryPath));
    }

    private static FileMetadata Metadata(string path, long size, DateTime modified) => new(
        Path.GetFileName(path), path, PathNormalizer.NormalizeSearchText(Path.GetFileName(path)), PathNormalizer.NormalizePath(path),
        Path.GetExtension(path).ToUpperInvariant(), size, modified, modified, DateTime.UtcNow, FileAttributes.Normal, false);

    private static float[] UnitVector(int axis) { var vector = new float[LocalVisualCapabilities.Dimensions]; vector[axis] = 1; return vector; }
    private static float Norm(float[] vector) => MathF.Sqrt(vector.Sum(static value => value * value));
    private static float Cosine(float[] left, float[] right) { float sum = 0; for (int i = 0; i < left.Length; i++) sum += left[i] * right[i]; return sum; }
    private static string Hash(string path) { using FileStream stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }

    private static void CreateScene(string path, bool carScene)
    {
        const int size = 900;
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(carScene ? Brushes.LightSkyBlue : Brushes.LightYellow, null, new Rect(0, 0, size, size));
            if (carScene)
            {
                drawing.DrawRectangle(Brushes.DodgerBlue, null, new Rect(0, 470, size, 430));
                drawing.DrawEllipse(Brushes.Gold, null, new Point(740, 130), 75, 75);
                drawing.DrawRoundedRectangle(Brushes.Red, null, new Rect(180, 500, 540, 210), 38, 38);
                drawing.DrawPolygon(Brushes.DarkRed, [new Point(300, 500), new Point(390, 390), new Point(590, 390), new Point(670, 500)]);
                drawing.DrawEllipse(Brushes.Black, null, new Point(310, 720), 70, 70);
                drawing.DrawEllipse(Brushes.Black, null, new Point(620, 720), 70, 70);
            }
            else
            {
                drawing.DrawRectangle(Brushes.ForestGreen, null, new Rect(0, 620, size, 280));
                drawing.DrawRectangle(Brushes.SaddleBrown, null, new Rect(410, 360, 80, 350));
                drawing.DrawEllipse(Brushes.Green, null, new Point(450, 310), 270, 250);
            }
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path); encoder.Save(stream);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.VisualTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path); }
        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}

internal sealed record VisualTestPaths(string Root, string WorkerPath, string DotNetPath, string TextModelPath, string VisionModelPath, string TokenizerPath)
{
    public static VisualTestPaths Find()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string root = directory!.FullName;
        string worker = Path.Combine(root, "src", "PCSearch.VisualWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.VisualWorker.dll");
        string models = Path.Combine(root, "models", "visual", "siglip2-base-patch32-256");
        return new VisualTestPaths(root, worker, Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
            Path.Combine(models, LocalVisualCapabilities.TextModelFileName), Path.Combine(models, LocalVisualCapabilities.VisionModelFileName),
            Path.Combine(models, LocalVisualCapabilities.TokenizerFileName));
    }

    public VisualIndexingOptions CreateOptions() => new(WorkerPath, TextModelPath, VisionModelPath, TokenizerPath,
        Path.Combine(Path.GetTempPath(), "PCSearch.VisualTests", Guid.NewGuid().ToString("N"), "visual.hnsw"),
        InferenceTimeout: TimeSpan.FromMinutes(2), BackgroundRateLimit: TimeSpan.Zero,
        WorkerIdleTimeout: TimeSpan.FromSeconds(5), WorkerHostPath: DotNetPath);
}

internal static class DrawingContextExtensions
{
    public static void DrawPolygon(this DrawingContext context, Brush fill, IReadOnlyList<Point> points)
    {
        var geometry = new StreamGeometry();
        using StreamGeometryContext stream = geometry.Open();
        stream.BeginFigure(points[0], true, true); stream.PolyLineTo(points.Skip(1).ToArray(), true, false);
        geometry.Freeze(); context.DrawGeometry(fill, null, geometry);
    }
}
