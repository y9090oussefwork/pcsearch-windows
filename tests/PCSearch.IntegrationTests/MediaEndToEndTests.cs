using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Media;
using PCSearch.Windows.Ntfs;

namespace PCSearch.IntegrationTests;

public sealed class MediaEndToEndTests
{
    [Fact(Timeout = 120_000)]
    public async Task WatchedMediaHonorsOptInAndConvergesAcrossCreateRenameModifyDelete()
    {
        using var folder = new MediaIntegrationFolder();
        string rootPath = Path.Combine(folder.Path, "Test");
        Directory.CreateDirectory(rootPath);
        MediaIntegrationPaths paths = MediaIntegrationPaths.Find();
        string meeting = Path.Combine(rootPath, "meeting.wav");
        File.Copy(paths.AudioFixture, meeting);

        var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance,
            identityProvider: new WindowsFileIdentityProvider());
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);

        string settingsPath = Path.Combine(folder.Path, "data", "media-settings.json");
        var settings = new JsonMediaSettingsStore(settingsPath);
        await settings.SaveAsync(new MediaSettings(false));
        var options = new MediaIndexingOptions(paths.Worker, paths.Model,
            InferenceTimeout: TimeSpan.FromMinutes(2), BackgroundRateLimit: TimeSpan.Zero,
            WorkerIdleTimeout: TimeSpan.FromSeconds(5), WorkerHostPath: paths.DotNet);
        await using var client = new MediaWorkerClient(options);
        var service = new MediaIndexingService(store, client, options, settings, NullLogger<MediaIndexingService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(1_250);
            Assert.False(service.IsEnabled);
            Assert.Empty(await service.SearchAsync("Remote Config"));

            await service.SetEnabledAsync(true);
            await EventuallyAsync(async () => (await store.SearchMediaAsync("Remote Config")).Count == 1,
                "initial media transcript");

            string renamed = Path.Combine(rootPath, "renamed-meeting.wav");
            File.Move(meeting, renamed);
            await EventuallyAsync(async () => (await store.SearchMediaAsync("Remote Config")).SingleOrDefault()?.Name == "renamed-meeting.wav",
                "renamed media mapping");

            await Task.Delay(30);
            WriteSilentWave(renamed);
            File.SetLastWriteTimeUtc(renamed, DateTime.UtcNow);
            await EventuallyAsync(async () => (await store.SearchMediaAsync("Remote Config")).Count == 0,
                "transcript invalidation after media modification");

            File.Delete(renamed);
            await EventuallyAsync(async () => (await coordinator.SearchAsync("renamed-meeting")).Count == 0,
                "deleted media metadata cleanup");
            Assert.Empty(await store.SearchMediaAsync("Remote Config"));

            await service.SetEnabledAsync(false);
            Assert.False((await settings.LoadAsync()).Enabled);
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

    private static void WriteSilentWave(string path)
    {
        const int sampleRate = 16_000;
        const int sampleCount = sampleRate;
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + sampleCount * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(sampleCount * 2);
        writer.Write(new byte[sampleCount * 2]);
    }

    private sealed record MediaIntegrationPaths(string Worker, string DotNet, string Model, string AudioFixture)
    {
        public static MediaIntegrationPaths Find()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
            Assert.NotNull(directory);
            string root = directory!.FullName;
            string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            return new MediaIntegrationPaths(
                Path.Combine(root, "src", "PCSearch.MediaWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.MediaWorker.dll"),
                Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
                Path.Combine(root, "models", "media", "whisper-tiny-q5_1", LocalMediaCapabilities.ModelFileName),
                Path.Combine(root, "test-data", "media-fixtures", "remote-config-meeting.wav"));
        }
    }

    private sealed class MediaIntegrationFolder : IDisposable
    {
        public MediaIntegrationFolder()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
            if (directory is null) throw new InvalidOperationException("Repository root was not found.");
            Path = System.IO.Path.Combine(directory.FullName, "test-data", "generated", "MediaIntegration", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
