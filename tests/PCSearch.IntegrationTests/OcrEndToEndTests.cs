using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Ocr;
using PCSearch.Windows.Ntfs;

namespace PCSearch.IntegrationTests;

public sealed class OcrEndToEndTests
{
    [Fact(Timeout = 60_000)]
    public async Task WatchedImageOcrHonorsToggleAndTracksModifyRenameDelete()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string image = Path.Combine(rootPath, "ordinary-screenshot.png");
        CreateScreenshot(image, "FIRST OCR TOKEN 482761");
        string initialHash = Sha256(image);

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, identityProvider: new WindowsFileIdentityProvider());
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);

        string settingsPath = Path.Combine(folder.Path, "data", "ocr-settings.json");
        using var settings = new JsonOcrSettingsStore(settingsPath);
        await settings.SaveAsync(new OcrSettings(false));
        OcrIndexingOptions options = CreateOptions();
        await using var client = new OcrWorkerClient(options);
        var service = new OcrIndexingService(store, client, settings, options, NullLogger<OcrIndexingService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(1_250);
            Assert.Empty(await coordinator.SearchAsync("482761"));
            Assert.Equal(initialHash, Sha256(image));

            await service.SetEnabledAsync(true);
            await EventuallyAsync(async () =>
            {
                SearchResult? result = (await coordinator.SearchAsync("482761")).SingleOrDefault();
                return result?.MatchKind == SearchMatchKind.Ocr && result.Snippet is not null;
            });
            Assert.Equal(initialHash, Sha256(image));

            await Task.Delay(30);
            CreateScreenshot(image, "SECOND OCR TOKEN 927451");
            await EventuallyAsync(async () =>
                (await coordinator.SearchAsync("482761")).Count == 0
                && (await coordinator.SearchAsync("927451")).Count == 1);

            string renamed = Path.Combine(rootPath, "renamed-screenshot.png");
            File.Move(image, renamed);
            await EventuallyAsync(async () =>
            {
                SearchResult? result = (await coordinator.SearchAsync("927451")).SingleOrDefault();
                return result?.Name == "renamed-screenshot.png";
            });

            File.Delete(renamed);
            await EventuallyAsync(async () => (await coordinator.SearchAsync("927451")).Count == 0);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private static OcrIndexingOptions CreateOptions()
    {
        string root = FindRepositoryRoot();
        string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        return new OcrIndexingOptions(
            Path.Combine(root, "src", "PCSearch.OcrWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.OcrWorker.dll"),
            Path.Combine(root, "models", "ocr", "tessdata"),
            ExtractionTimeout: TimeSpan.FromSeconds(30),
            RateLimitDelay: TimeSpan.FromMilliseconds(10),
            WorkerHostPath: Path.Combine(root, ".tools", "dotnet", "dotnet.exe"));
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("The OCR index did not converge within fifteen seconds.");
    }

    private static void CreateScreenshot(string path, string text)
    {
        using var bitmap = new Bitmap(1800, 600, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Arial", 94, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.Black);
        graphics.DrawString(text, font, brush, new RectangleF(80, 180, 1640, 180));
        bitmap.Save(path, ImageFormat.Png);
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.OcrIntegration", Guid.NewGuid().ToString("N"));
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
