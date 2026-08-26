using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Media;

namespace PCSearch.Media.Tests;

public sealed class MediaAcceptanceTests
{
    [Fact(Timeout = 180_000)]
    public async Task WorkerTranscribesRealAudioWithTimestampsWithoutChangingSourceOrModel()
    {
        MediaTestPaths paths = MediaTestPaths.Find();
        string sourceHash = Hash(paths.AudioPath);
        string modelHash = Hash(paths.ModelPath);
        FileInfo source = new(paths.AudioPath);

        await using var client = new MediaWorkerClient(paths.CreateOptions());
        MediaWorkerResponse response = await client.TranscribeAsync(source.FullName, source.Length, source.LastWriteTimeUtc);

        Assert.True(response.Success, response.ErrorCode + ": " + response.ErrorMessage);
        Assert.NotEmpty(response.Segments!);
        Assert.Contains(response.Segments!, segment => segment.Text.Contains("Remote Config", StringComparison.OrdinalIgnoreCase));
        Assert.All(response.Segments!, segment =>
        {
            Assert.True(segment.StartMilliseconds >= 0);
            Assert.True(segment.EndMilliseconds >= segment.StartMilliseconds);
            Assert.False(string.IsNullOrWhiteSpace(segment.Text));
        });
        Assert.InRange(response.DurationMilliseconds, 8_000, 10_000);
        Assert.Equal(sourceHash, Hash(paths.AudioPath));
        Assert.Equal(modelHash, Hash(paths.ModelPath));

        MediaWorkerResponse stale = await client.TranscribeAsync(source.FullName, source.Length + 1, source.LastWriteTimeUtc);
        Assert.False(stale.Success);
        Assert.Equal("source_changed", stale.ErrorCode);
    }

    [Fact(Timeout = 180_000)]
    public async Task CorruptMediaFailsClosedWorkerRecoversAndExitsWhenIdle()
    {
        MediaTestPaths paths = MediaTestPaths.Find();
        using var folder = new MediaTestFolder();
        string corruptPath = Path.Combine(folder.Path, "corrupt-input.wav");
        await File.WriteAllBytesAsync(corruptPath, Enumerable.Range(0, 256).Select(static value => (byte)value).ToArray());
        FileInfo corrupt = new(corruptPath);

        await using var client = new MediaWorkerClient(paths.CreateOptions());
        MediaWorkerResponse failure = await client.TranscribeAsync(corrupt.FullName, corrupt.Length, corrupt.LastWriteTimeUtc);

        Assert.False(failure.Success);
        Assert.True(failure.ErrorCode is "decode_or_transcription_failed" or "transcription_failed", failure.ErrorCode);
        int workerProcessId = Assert.IsType<int>(client.ActiveWorkerProcessId);

        FileInfo valid = new(paths.AudioPath);
        MediaWorkerResponse recovered = await client.TranscribeAsync(valid.FullName, valid.Length, valid.LastWriteTimeUtc);
        Assert.True(recovered.Success, recovered.ErrorCode + ": " + recovered.ErrorMessage);
        Assert.Equal(workerProcessId, client.ActiveWorkerProcessId);

        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Null(client.ActiveWorkerProcessId);
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(workerProcessId));
    }

    [Fact]
    public async Task TranscriptRowsArePersistentSearchableTimestampedAndStaleSafe()
    {
        using var folder = new MediaTestFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow.AddMinutes(-1);
        string path = Path.Combine(root.Path, "meeting.mp4");
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(path, 4_096, modified));
        await store.CompleteScanAsync(root.Id, scan);

        MediaIndexCandidate candidate = Assert.Single(await store.GetPendingMediaAsync([".MP4"], "media-v1"));
        Assert.True(await store.StoreMediaTranscriptAsync(new MediaTranscriptDocument(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "media-v1", TimeSpan.FromMinutes(15),
            [new MediaTranscriptSegment(TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(42),
                TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(48),
                "Firebase Remote Config controls the feature rollout")])));

        Assert.Empty(await store.GetPendingMediaAsync([".MP4"], "media-v1"));
        SearchResult result = Assert.Single(await store.SearchMediaAsync("Remote Config"));
        Assert.Equal(SearchMatchKind.Media, result.MatchKind);
        Assert.Equal(TimeSpan.FromMinutes(13) + TimeSpan.FromSeconds(42), result.MatchTimestamp);
        Assert.StartsWith("13:42 · ", result.Snippet, StringComparison.Ordinal);

        Assert.False(await store.StoreMediaTranscriptAsync(new MediaTranscriptDocument(
            candidate.ContentKey, candidate.Size + 1, candidate.ModifiedUtc, "media-v1", TimeSpan.Zero, [])));
        MediaIndexCandidate upgraded = Assert.Single(await store.GetPendingMediaAsync([".MP4"], "media-v2"));
        Assert.True(await store.RecordMediaFailureAsync(upgraded, "media-v2", "decode_failed"));
        Assert.Empty(await store.GetPendingMediaAsync([".MP4"], "media-v2"));
        Assert.Empty(await store.SearchMediaAsync("Remote Config"));
    }

    [Fact]
    public async Task MediaTranscriptionIsDisabledByDefaultAndPreferencePersists()
    {
        using var folder = new MediaTestFolder();
        string path = Path.Combine(folder.Path, "media-settings.json");
        var store = new JsonMediaSettingsStore(path);

        Assert.False((await store.LoadAsync()).Enabled);
        await store.SaveAsync(new MediaSettings(true));
        Assert.True((await store.LoadAsync()).Enabled);
        await store.SaveAsync(new MediaSettings(false));
        Assert.False((await store.LoadAsync()).Enabled);
    }

    private static FileMetadata Metadata(string path, long size, DateTime modified) => new(
        Path.GetFileName(path), path, PathNormalizer.NormalizeSearchText(Path.GetFileName(path)), PathNormalizer.NormalizePath(path),
        Path.GetExtension(path).ToUpperInvariant(), size, modified, modified, DateTime.UtcNow, FileAttributes.Normal, false);

    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

internal sealed record MediaTestPaths(string Root, string WorkerPath, string DotNetPath, string ModelPath, string AudioPath)
{
    public static MediaTestPaths Find()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string root = directory!.FullName;
        return new MediaTestPaths(root,
            Path.Combine(root, "src", "PCSearch.MediaWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.MediaWorker.dll"),
            Path.Combine(root, ".tools", "dotnet", "dotnet.exe"),
            Path.Combine(root, "models", "media", "whisper-tiny-q5_1", LocalMediaCapabilities.ModelFileName),
            Path.Combine(root, "test-data", "media-fixtures", "remote-config-meeting.wav"));
    }

    public MediaIndexingOptions CreateOptions() => new(WorkerPath, ModelPath,
        InferenceTimeout: TimeSpan.FromMinutes(2), BackgroundRateLimit: TimeSpan.Zero,
        WorkerIdleTimeout: TimeSpan.FromSeconds(5), WorkerHostPath: DotNetPath);
}

internal sealed class MediaTestFolder : IDisposable
{
    public MediaTestFolder()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
        if (directory is null) throw new InvalidOperationException("Repository root was not found.");
        Path = System.IO.Path.Combine(directory.FullName, "test-data", "generated", "MediaTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }
    public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
}
