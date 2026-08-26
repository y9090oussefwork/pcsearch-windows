using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.IntegrationTests;

public sealed class ProcessCrashRecoveryTests
{
    [Fact(Timeout = 30_000)]
    public async Task ProcessTerminationBeforeCheckpointReplaysWithoutLostChanges()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string databasePath = Path.Combine(folder.Path, "index.db");
        await PrepareBaselineAsync(databasePath, rootPath);
        string harness = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "PCSearch.CrashHarness", "bin", "Debug", "net10.0", "PCSearch.CrashHarness.exe"));
        Assert.True(File.Exists(harness), $"Crash harness was not built: {harness}");
        var start = new ProcessStartInfo(harness)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(databasePath);
        start.ArgumentList.Add(rootPath);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Crash harness did not start.");
        await process.WaitForExitAsync();
        Assert.NotEqual(0, process.ExitCode);

        await using var recovered = NewStore(databasePath);
        await recovered.InitializeAsync();
        IndexRoot root = await recovered.GetOrCreateRootAsync(rootPath);
        IndexedVolume volume = await recovered.UpsertVolumeAsync(Volume(rootPath));
        Assert.Equal(0, await recovered.CountAsync(root.Id));
        Assert.Equal(100, (await recovered.GetSynchronizationStateAsync(root.Id))?.LastProcessedUsn);

        IndexMutation replay = Mutation(rootPath);
        await recovered.ApplyJournalBatchAsync(root.Id, volume.Id, 55, 200, [replay]);
        Assert.Single(await recovered.SearchAsync("crash-replay"));
        Assert.Equal(200, (await recovered.GetSynchronizationStateAsync(root.Id))?.LastProcessedUsn);
    }

    private static async Task PrepareBaselineAsync(string databasePath, string rootPath)
    {
        await using var store = NewStore(databasePath);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        IndexedVolume volume = await store.UpsertVolumeAsync(Volume(rootPath));
        await store.AssociateRootWithVolumeAsync(root.Id, volume.Id);
        long scan = await store.BeginScanAsync(root.Id);
        await store.CompleteScanWithCheckpointAsync(
            root.Id,
            scan,
            volume.Id,
            new JournalSnapshot(JournalAvailability.Available, 55, 0, 100, 0),
            VolumeIndexState.Ready);
    }

    private static VolumeDescriptor Volume(string rootPath) => new(
        "CRASH-TEST|12345678",
        "\\\\?\\Volume{99999999-8888-7777-6666-555555555555}\\",
        "NTFS",
        "12345678",
        Path.GetPathRoot(rootPath)!,
        "Crash Test",
        true,
        false,
        false,
        true);

    private static IndexMutation Mutation(string rootPath)
    {
        DateTime now = DateTime.UtcNow;
        string path = Path.Combine(rootPath, "crash-replay.txt");
        var metadata = new FileMetadata(
            "crash-replay.txt",
            path,
            PathNormalizer.NormalizeSearchText("crash-replay.txt"),
            PathNormalizer.NormalizePath(path),
            ".TXT",
            1,
            now,
            now,
            now,
            FileAttributes.Normal,
            false,
            "000000000000CAFE");
        return new IndexMutation(IndexMutationKind.Upsert, metadata.FileReference!, metadata);
    }

    private static SqliteIndexStore NewStore(string databasePath) =>
        new(databasePath, NullLogger<SqliteIndexStore>.Instance);

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.CrashTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
