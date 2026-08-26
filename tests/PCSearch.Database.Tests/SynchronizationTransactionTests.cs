using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class SynchronizationTransactionTests
{
    [Fact]
    public async Task CheckpointDoesNotAdvanceWhenMutationTransactionFails()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "index.db");
        await using (var store = new SqliteIndexStore(
            databasePath,
            NullLogger<SqliteIndexStore>.Instance,
            applied =>
            {
                if (applied == 1)
                {
                    throw new InjectedFailureException();
                }
            }))
        {
            await store.InitializeAsync();
            (IndexRoot root, IndexedVolume volume) = await PrepareRootAsync(store, folder.Path, 100);
            IReadOnlyList<IndexMutation> mutations =
            [
                Upsert(root.Path, "one.txt", "0000000000000001"),
                Upsert(root.Path, "two.txt", "0000000000000002"),
            ];

            await Assert.ThrowsAsync<InjectedFailureException>(() =>
                store.ApplyJournalBatchAsync(root.Id, volume.Id, 7, 200, mutations));
            Assert.Equal(0, await store.CountAsync(root.Id));
            Assert.Equal(100, (await store.GetSynchronizationStateAsync(root.Id))?.LastProcessedUsn);
        }

        await using var recovered = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await recovered.InitializeAsync();
        IndexRoot recoveredRoot = await recovered.GetOrCreateRootAsync(Path.Combine(folder.Path, "root"));
        IndexedVolume recoveredVolume = await recovered.UpsertVolumeAsync(Volume(Path.GetPathRoot(folder.Path)!));
        await recovered.ApplyJournalBatchAsync(
            recoveredRoot.Id,
            recoveredVolume.Id,
            7,
            200,
            [
                Upsert(recoveredRoot.Path, "one.txt", "0000000000000001"),
                Upsert(recoveredRoot.Path, "two.txt", "0000000000000002"),
            ]);

        Assert.Equal(2, await recovered.CountAsync(recoveredRoot.Id));
        Assert.Equal(200, (await recovered.GetSynchronizationStateAsync(recoveredRoot.Id))?.LastProcessedUsn);
    }

    [Fact]
    public async Task DirectoryIdentityRenameUpdatesDescendantPathsInOneTransaction()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        (IndexRoot root, IndexedVolume volume) = await PrepareRootAsync(store, folder.Path, 10);
        string oldDirectory = Path.Combine(root.Path, "OldName");
        string oldChild = Path.Combine(oldDirectory, "child.txt");
        await store.ApplyJournalBatchAsync(
            root.Id,
            volume.Id,
            7,
            11,
            [
                new IndexMutation(IndexMutationKind.Upsert, "0000000000000100", Metadata(oldDirectory, true, "0000000000000100")),
                new IndexMutation(IndexMutationKind.Upsert, "0000000000000101", Metadata(oldChild, false, "0000000000000101", "0000000000000100")),
            ]);

        string newDirectory = Path.Combine(root.Path, "NewName");
        await store.ApplyJournalBatchAsync(
            root.Id,
            volume.Id,
            7,
            12,
            [new IndexMutation(IndexMutationKind.Upsert, "0000000000000100", Metadata(newDirectory, true, "0000000000000100"))]);

        SearchResult child = Assert.Single(await store.SearchAsync("child.txt"));
        Assert.Equal(Path.Combine(newDirectory, "child.txt"), child.FullPath);
        Assert.Equal(2, await store.CountAsync(root.Id));
    }

    [Fact]
    public async Task StableVolumeIdentitySurvivesDriveLetterChange()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        VolumeDescriptor first = Volume("E:\\");
        IndexedVolume e = await store.UpsertVolumeAsync(first);
        IndexedVolume h = await store.UpsertVolumeAsync(first with { CurrentMountPath = "H:\\" });

        Assert.Equal(e.Id, h.Id);
        Assert.Equal("H:\\", h.Descriptor.CurrentMountPath);
    }

    [Fact]
    public async Task ReconnectingVolumeAtNewMountRebindsRootAndDescendantPaths()
    {
        using var folder = new TemporaryFolder();
        string oldMount = Path.Combine(folder.Path, "old-mount");
        string newMount = Path.Combine(folder.Path, "new-mount");
        Directory.CreateDirectory(Path.Combine(oldMount, "Docs"));
        Directory.CreateDirectory(Path.Combine(newMount, "Docs"));
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexedVolume volume = await store.UpsertVolumeAsync(Volume(oldMount));
        IndexRoot oldRoot = await store.GetOrCreateRootForVolumeAsync(Path.Combine(oldMount, "Docs"), volume.Id, oldMount);
        long scan = await store.BeginScanAsync(oldRoot.Id);
        await store.UpsertAsync(
            oldRoot.Id,
            scan,
            Metadata(Path.Combine(oldRoot.Path, "report.txt"), false, "0000000000004444"));
        await store.CompleteScanWithCheckpointAsync(
            oldRoot.Id,
            scan,
            volume.Id,
            new JournalSnapshot(JournalAvailability.Available, 7, 0, 10, 0),
            VolumeIndexState.Ready);

        IndexRoot rebound = await store.GetOrCreateRootForVolumeAsync(Path.Combine(newMount, "Docs"), volume.Id, newMount);

        Assert.Equal(oldRoot.Id, rebound.Id);
        SearchResult result = Assert.Single(await store.SearchAsync("report"));
        Assert.Equal(Path.Combine(newMount, "Docs", "report.txt"), result.FullPath);
    }

    private static async Task<(IndexRoot Root, IndexedVolume Volume)> PrepareRootAsync(
        SqliteIndexStore store,
        string basePath,
        long checkpoint)
    {
        string rootPath = Path.Combine(basePath, "root");
        Directory.CreateDirectory(rootPath);
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        IndexedVolume volume = await store.UpsertVolumeAsync(Volume(Path.GetPathRoot(basePath)!));
        await store.AssociateRootWithVolumeAsync(root.Id, volume.Id);
        long scan = await store.BeginScanAsync(root.Id);
        await store.CompleteScanWithCheckpointAsync(
            root.Id,
            scan,
            volume.Id,
            new JournalSnapshot(JournalAvailability.Available, 7, 0, checkpoint, 0),
            VolumeIndexState.Ready);
        return (root with { VolumeId = volume.Id, ScanVersion = scan }, volume);
    }

    private static VolumeDescriptor Volume(string mountPath) => new(
        "VOLUME-GUID|AABBCCDD",
        "\\\\?\\Volume{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}\\",
        "NTFS",
        "AABBCCDD",
        mountPath,
        "Data",
        true,
        true,
        false,
        true);

    private static IndexMutation Upsert(string rootPath, string name, string identity)
    {
        string path = Path.Combine(rootPath, name);
        return new IndexMutation(IndexMutationKind.Upsert, identity, Metadata(path, false, identity));
    }

    private static FileMetadata Metadata(string path, bool directory, string identity, string? parentIdentity = null)
    {
        DateTime now = DateTime.UtcNow;
        string name = Path.GetFileName(path);
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            directory ? string.Empty : Path.GetExtension(path).ToUpperInvariant(),
            directory ? 0 : 12,
            now,
            now,
            now,
            directory ? FileAttributes.Directory : FileAttributes.Normal,
            directory,
            identity,
            parentIdentity);
    }

    private sealed class InjectedFailureException : Exception;

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.SyncDbTests", Guid.NewGuid().ToString("N"));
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
