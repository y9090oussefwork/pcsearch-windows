using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class IncrementalRecoveryTests
{
    private const uint FileCreate = 0x00000100;
    private const uint FileDelete = 0x00000200;
    private const uint RenameOld = 0x00001000;
    private const uint RenameNew = 0x00002000;
    private const uint HardLinkChange = 0x00010000;

    [Fact(Timeout = 20_000)]
    public async Task RestartReplaysOfflineChangesWithoutAnotherFullScan()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string removedPath = Path.Combine(rootPath, "remove-me.txt");
        string oldPath = Path.Combine(rootPath, "old-name.txt");
        await File.WriteAllTextAsync(removedPath, "remove");
        await File.WriteAllTextAsync(oldPath, "rename");

        var identities = new FakeIdentityProvider();
        identities.Set(removedPath, 101);
        identities.Set(oldPath, 102);
        var journal = new FakeJournalReader(0xAABBCCDD, 100);
        VolumeDescriptor descriptor = CreateVolume(rootPath);
        string databasePath = Path.Combine(folder.Path, "data", "index.db");

        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);
        await using (var check = NewStore(databasePath))
        {
            await check.InitializeAsync();
            IndexRoot root = await check.GetOrCreateRootAsync(rootPath);
            Assert.Equal(1, await check.GetFullScanCountAsync(root.Id));
        }

        File.Delete(removedPath);
        string renamedPath = Path.Combine(rootPath, "renamed-تقرير.txt");
        File.Move(oldPath, renamedPath);
        identities.Move(oldPath, renamedPath);
        string createdPath = Path.Combine(rootPath, "😀 created.txt");
        await File.WriteAllTextAsync(createdPath, "created while stopped");
        identities.Set(createdPath, 103);
        journal.SetBatch(104,
        [
            Change(101, 100, FileDelete, null),
            Change(102, 101, RenameOld, null),
            Change(102, 102, RenameNew, renamedPath),
            Change(103, 103, FileCreate, createdPath),
        ]);

        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        IndexRoot indexedRoot = await verify.GetOrCreateRootAsync(rootPath);
        Assert.Equal(1, await verify.GetFullScanCountAsync(indexedRoot.Id));
        Assert.Empty(await verify.SearchAsync("remove-me"));
        Assert.Empty(await verify.SearchAsync("old-name"));
        Assert.Single(await verify.SearchAsync("renamed-تقرير"));
        Assert.Single(await verify.SearchAsync("😀 created"));
        RootSynchronizationState? state = await verify.GetSynchronizationStateAsync(indexedRoot.Id);
        Assert.Equal(104, state?.LastProcessedUsn);
        Assert.True(state?.JournalBatchCount > 0);
    }

    [Fact(Timeout = 20_000)]
    public async Task JournalIdMismatchTriggersSafeReconciliation()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string path = Path.Combine(rootPath, "before.txt");
        await File.WriteAllTextAsync(path, "before");
        var identities = new FakeIdentityProvider();
        identities.Set(path, 201);
        VolumeDescriptor descriptor = CreateVolume(rootPath);
        string databasePath = Path.Combine(folder.Path, "data", "index.db");

        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, new FakeJournalReader(1, 50));
        string afterPath = Path.Combine(rootPath, "after.txt");
        File.Move(path, afterPath);
        identities.Move(path, afterPath);

        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, new FakeJournalReader(2, 75));

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        IndexRoot indexedRoot = await verify.GetOrCreateRootAsync(rootPath);
        Assert.Equal(2, await verify.GetFullScanCountAsync(indexedRoot.Id));
        Assert.Empty(await verify.SearchAsync("before"));
        Assert.Single(await verify.SearchAsync("after"));
        Assert.Equal((ulong)2, (await verify.GetSynchronizationStateAsync(indexedRoot.Id))?.JournalId);
    }

    [Fact(Timeout = 30_000)]
    public async Task ThousandOfflineCreatesConvergeWithoutDuplicates()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        var identities = new FakeIdentityProvider();
        var journal = new FakeJournalReader(99, 1_000);
        VolumeDescriptor descriptor = CreateVolume(rootPath);
        string databasePath = Path.Combine(folder.Path, "data", "index.db");
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);

        var changes = new List<JournalChange>(1_100);
        for (int index = 0; index < 1_000; index++)
        {
            string path = Path.Combine(rootPath, $"bulk-{index:D4}-تجربة.txt");
            await File.WriteAllTextAsync(path, index.ToString(CultureInfo.InvariantCulture));
            ulong identity = (ulong)(10_000 + index);
            identities.Set(path, identity);
            changes.Add(Change(identity, 1_001 + index, FileCreate, path));
            if (index < 100)
            {
                changes.Add(Change(identity, 2_100 + index, FileCreate, path));
            }
        }

        journal.SetBatch(2_200, changes);
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        IndexRoot root = await verify.GetOrCreateRootAsync(rootPath);
        Assert.Equal(1_000, await verify.CountAsync(root.Id));
        Assert.Equal(1, await verify.GetFullScanCountAsync(root.Id));
    }

    [Fact(Timeout = 20_000)]
    public async Task WrappedJournalCheckpointTriggersReconciliation()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string oldPath = Path.Combine(rootPath, "wrapped-old.txt");
        await File.WriteAllTextAsync(oldPath, "old");
        var identities = new FakeIdentityProvider();
        identities.Set(oldPath, 900);
        VolumeDescriptor descriptor = CreateVolume(rootPath);
        string databasePath = Path.Combine(folder.Path, "data", "index.db");
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, new FakeJournalReader(77, 100));

        File.Delete(oldPath);
        string currentPath = Path.Combine(rootPath, "wrapped-current.txt");
        await File.WriteAllTextAsync(currentPath, "current");
        identities.Set(currentPath, 901);
        var wrapped = new FakeJournalReader(77, 300) { FirstUsn = 200 };
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, wrapped);

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        IndexRoot root = await verify.GetOrCreateRootAsync(rootPath);
        Assert.Equal(2, await verify.GetFullScanCountAsync(root.Id));
        Assert.Empty(await verify.SearchAsync("wrapped-old"));
        Assert.Single(await verify.SearchAsync("wrapped-current"));
    }

    [Fact(Timeout = 20_000)]
    public async Task NonNtfsVolumeUsesWatcherAndSafeScanFallback()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string path = Path.Combine(rootPath, "exfat-compatible.txt");
        await File.WriteAllTextAsync(path, "fallback");
        VolumeDescriptor descriptor = CreateVolume(rootPath) with { FileSystem = "exFAT", SupportsUsn = false };
        string databasePath = Path.Combine(folder.Path, "data", "index.db");
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, new FakeIdentityProvider(), new FakeJournalReader(0, 0));

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        Assert.Single(await verify.SearchAsync("exfat-compatible"));
    }

    [Fact(Timeout = 20_000)]
    public async Task HardLinkJournalChangeTriggersSafeReconciliationAtFreshCheckpoint()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string firstPath = Path.Combine(rootPath, "first-link.txt");
        await File.WriteAllTextAsync(firstPath, "same stream");
        var identities = new FakeIdentityProvider();
        identities.Set(firstPath, 501);
        var journal = new FakeJournalReader(7, 100);
        VolumeDescriptor descriptor = CreateVolume(rootPath);
        string databasePath = Path.Combine(folder.Path, "data", "index.db");
        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);

        string secondPath = Path.Combine(rootPath, "second-link.txt");
        await File.WriteAllTextAsync(secondPath, "same stream");
        identities.Set(secondPath, 501);
        journal.SetBatch(101, [Change(501, 101, HardLinkChange, secondPath)]);

        await RunCoordinatorAsync(databasePath, rootPath, descriptor, identities, journal);

        await using var verify = NewStore(databasePath);
        await verify.InitializeAsync();
        IndexRoot root = await verify.GetOrCreateRootAsync(rootPath);
        Assert.Equal(2, await verify.GetFullScanCountAsync(root.Id));
        Assert.Equal(2, await verify.CountAsync(root.Id));
        Assert.True((await new IndexVerificationService(verify).VerifyAsync(root)).IsConsistent);
    }

    private static async Task RunCoordinatorAsync(
        string databasePath,
        string rootPath,
        VolumeDescriptor descriptor,
        IFileIdentityProvider identities,
        IChangeJournalReader journal)
    {
        var store = NewStore(databasePath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, new IndexExclusionPolicy(), identities);
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromHours(1));
        var engine = new IncrementalSynchronizationEngine(store, journal, scanner, NullLogger<IncrementalSynchronizationEngine>.Instance);
        await using var coordinator = new IndexCoordinator(
            store,
            scanner,
            monitor,
            NullLogger<IndexCoordinator>.Instance,
            new FakeVolumeDiscovery(descriptor),
            engine);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);
    }

    private static SqliteIndexStore NewStore(string databasePath) =>
        new(databasePath, NullLogger<SqliteIndexStore>.Instance);

    private static VolumeDescriptor CreateVolume(string rootPath) => new(
        "TEST-VOLUME|00112233",
        "\\\\?\\Volume{11111111-2222-3333-4444-555555555555}\\",
        "NTFS",
        "00112233",
        Path.GetPathRoot(rootPath)!,
        "Test",
        true,
        false,
        false,
        true);

    private static JournalChange Change(ulong fileReference, long usn, uint reason, string? path) =>
        new(fileReference, 1, usn, reason, FileAttributes.Normal, path);

    private sealed class FakeVolumeDiscovery(VolumeDescriptor descriptor) : IVolumeDiscoveryService
    {
        public Task<IReadOnlyList<VolumeDescriptor>> DiscoverAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VolumeDescriptor>>([descriptor]);

        public Task<VolumeDescriptor?> FindForPathAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<VolumeDescriptor?>(descriptor);
    }

    private sealed class FakeJournalReader(ulong journalId, long nextUsn) : IChangeJournalReader
    {
        private IReadOnlyList<JournalChange> _changes = [];
        private long _batchStart = nextUsn;

        public ulong JournalId { get; private set; } = journalId;
        public long NextUsn { get; private set; } = nextUsn;
        public long FirstUsn { get; init; }

        public void SetBatch(long nextUsn, IReadOnlyList<JournalChange> changes)
        {
            _batchStart = NextUsn;
            NextUsn = nextUsn;
            _changes = changes;
        }

        public Task<JournalSnapshot> QueryAsync(VolumeDescriptor volume, string rootPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new JournalSnapshot(JournalAvailability.Available, JournalId, FirstUsn, NextUsn, FirstUsn));

        public Task<JournalBatch> ReadAsync(
            VolumeDescriptor volume,
            string rootPath,
            ulong requestedJournalId,
            long startUsn,
            int maxRecords,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(JournalId, requestedJournalId);
            Assert.Equal(_batchStart, startUsn);
            return Task.FromResult(new JournalBatch(JournalId, startUsn, NextUsn, _changes));
        }
    }

    private sealed class FakeIdentityProvider : IFileIdentityProvider
    {
        private readonly Dictionary<string, ulong> _identities = new(StringComparer.OrdinalIgnoreCase);
        private ulong _nextIdentity = 1_000_000;

        public void Set(string path, ulong identity) => _identities[Path.GetFullPath(path)] = identity;

        public void Move(string oldPath, string newPath)
        {
            ulong identity = _identities[Path.GetFullPath(oldPath)];
            _identities.Remove(Path.GetFullPath(oldPath));
            Set(newPath, identity);
        }

        public bool TryGetIdentity(string path, out FileIdentity? identity)
        {
            string fullPath = Path.GetFullPath(path);
            if (!_identities.TryGetValue(fullPath, out ulong value))
            {
                value = _nextIdentity++;
                _identities.Add(fullPath, value);
            }

            identity = new FileIdentity(value.ToString("X16", CultureInfo.InvariantCulture), null, "00112233");
            return true;
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.IncrementalTests", Guid.NewGuid().ToString("N"));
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
