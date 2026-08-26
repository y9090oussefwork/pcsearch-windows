using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Duplicates;
using PCSearch.Organizer;

namespace PCSearch.Organizer.Tests;

public sealed class OrganizerAcceptanceTests
{
    [Fact]
    public async Task AnalysisGroupsSharedContextAndNeverGroupsByExtensionAlone()
    {
        using var workspace = new OrganizerTestWorkspace();
        string first = await workspace.WriteAsync("Acme budget.xlsx", "budget");
        string second = await workspace.WriteAsync("Acme brief.docx", "brief");
        string unrelatedOne = await workspace.WriteAsync("holiday.jpg", "one");
        string unrelatedTwo = await workspace.WriteAsync("portrait.jpg", "two");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);

        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);

        Assert.True(analysis.Safety.IsAllowed, analysis.Safety.Message);
        Assert.Equal(4, analysis.IndexedCandidateCount);
        Assert.Equal(["Acme brief.docx", "Acme budget.xlsx"], analysis.Suggestions.Select(static item => item.Candidate.Name).Order().ToArray());
        Assert.All(analysis.Suggestions, item => Assert.Equal("Acme", item.Context));
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(unrelatedOne));
        Assert.True(File.Exists(unrelatedTwo));
        Assert.False(Directory.Exists(Path.Combine(workspace.Path, OrganizerCapabilities.DestinationFolderName)));
    }

    [Fact]
    public async Task DryRunIsReadOnlyAndApplyRequiresExplicitApproval()
    {
        using var workspace = new OrganizerTestWorkspace();
        string first = await workspace.WriteAsync("Orion plan.txt", "one");
        string second = await workspace.WriteAsync("Orion notes.md", "two");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);
        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);

        OrganizerDryRun dryRun = await service.DryRunAsync(workspace.Path, analysis.Suggestions);
        OrganizerExecutionResult rejected = await service.ApplyAsync(dryRun, explicitUserApproval: false);

        Assert.True(dryRun.CanApply);
        Assert.All(dryRun.Items, static item => Assert.False(string.IsNullOrWhiteSpace(item.IdentityHash)));
        Assert.Null(rejected.OperationId);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.False(Directory.Exists(Path.Combine(workspace.Path, OrganizerCapabilities.DestinationFolderName)));
        Assert.Empty(await service.GetHistoryAsync());
    }

    [Fact]
    public async Task ApplyAndUndoPreserveBytesAndPersistCompleteOperationLog()
    {
        using var workspace = new OrganizerTestWorkspace();
        string first = await workspace.WriteAsync("Atlas proposal.txt", "proposal contents");
        string second = await workspace.WriteAsync("Atlas costs.csv", "cost,42");
        string firstHash = await HashAsync(first);
        string secondHash = await HashAsync(second);
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);
        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);
        OrganizerDryRun dryRun = await service.DryRunAsync(workspace.Path, analysis.Suggestions);

        OrganizerExecutionResult applied = await service.ApplyAsync(dryRun, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.Applied, applied.Status);
        Assert.Equal(2, applied.AppliedCount);
        Assert.All(dryRun.Items, static item => Assert.True(File.Exists(item.Suggestion.DestinationPath)));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.Equal(firstHash, await HashAsync(dryRun.Items.Single(item => item.Suggestion.Candidate.FullPath == first).Suggestion.DestinationPath));
        Assert.Equal(secondHash, await HashAsync(dryRun.Items.Single(item => item.Suggestion.Candidate.FullPath == second).Suggestion.DestinationPath));

        OrganizerOperation log = Assert.Single(await service.GetHistoryAsync());
        Assert.Equal(applied.OperationId, log.OperationId);
        Assert.Equal(OrganizerOperationStatus.Applied, log.Status);
        Assert.All(log.Items, static item =>
        {
            Assert.Equal(OrganizerMoveStatus.Applied, item.Status);
            Assert.False(string.IsNullOrWhiteSpace(item.IdentityHash));
            Assert.NotEqual(item.OriginalPath, item.NewPath);
        });

        OrganizerExecutionResult undone = await service.UndoAsync(log.OperationId, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.Undone, undone.Status);
        Assert.Equal(2, undone.AppliedCount);
        Assert.Equal(firstHash, await HashAsync(first));
        Assert.Equal(secondHash, await HashAsync(second));
        Assert.All(dryRun.Items, static item => Assert.False(File.Exists(item.Suggestion.DestinationPath)));
        OrganizerOperation finalLog = Assert.Single(await service.GetHistoryAsync());
        Assert.All(finalLog.Items, static item => Assert.Equal(OrganizerMoveStatus.Undone, item.Status));
    }

    [Fact]
    public async Task UndoRefusesChangedDestinationAndOriginalPathCollision()
    {
        using var workspace = new OrganizerTestWorkspace();
        await workspace.WriteAsync("Nova first.txt", "first");
        await workspace.WriteAsync("Nova second.txt", "second");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);
        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);
        OrganizerDryRun dryRun = await service.DryRunAsync(workspace.Path, [analysis.Suggestions[0]]);
        OrganizerExecutionResult applied = await service.ApplyAsync(dryRun, explicitUserApproval: true);
        OrganizerDryRunItem item = Assert.Single(dryRun.Items);
        await File.WriteAllTextAsync(item.Suggestion.DestinationPath, "changed after apply");
        await File.WriteAllTextAsync(item.Suggestion.Candidate.FullPath, "collision");

        OrganizerExecutionResult undo = await service.UndoAsync(applied.OperationId!.Value, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.PartiallyUndone, undo.Status);
        Assert.Equal(0, undo.AppliedCount);
        Assert.True(File.Exists(item.Suggestion.DestinationPath));
        Assert.Equal("changed after apply", await File.ReadAllTextAsync(item.Suggestion.DestinationPath));
        Assert.Equal("collision", await File.ReadAllTextAsync(item.Suggestion.Candidate.FullPath));
        OrganizerOperation log = Assert.Single(await service.GetHistoryAsync());
        Assert.Equal(OrganizerMoveStatus.Applied, Assert.Single(log.Items).Status);
    }

    [Fact]
    public async Task CollisionGetsNewNameAndProtectedContextsAreRejected()
    {
        using var workspace = new OrganizerTestWorkspace();
        await workspace.WriteAsync("Lumen alpha.txt", "alpha");
        await workspace.WriteAsync("Lumen beta.txt", "beta");
        string collisionDirectory = Path.Combine(workspace.Path, OrganizerCapabilities.DestinationFolderName, "Lumen");
        Directory.CreateDirectory(collisionDirectory);
        await File.WriteAllTextAsync(Path.Combine(collisionDirectory, "Lumen alpha.txt"), "existing");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);

        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);

        OrganizerSuggestion collision = analysis.Suggestions.Single(item => item.Candidate.Name == "Lumen alpha.txt");
        Assert.EndsWith("Lumen alpha (2).txt", collision.DestinationPath, StringComparison.OrdinalIgnoreCase);
        string cache = Path.Combine(workspace.Path, "node_modules");
        Directory.CreateDirectory(cache);
        OrganizerSafetyPolicy policy = new(new OrganizerSafetyOptions([workspace.TestDataRoot]));
        OrganizerSafetyResult rejected = policy.EvaluateRoot(cache);
        Assert.False(rejected.IsAllowed);
        Assert.Equal("protected_context", rejected.Code);
        OrganizerSafetyResult windows = new OrganizerSafetyPolicy().EvaluateRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Assert.False(windows.IsAllowed);
    }

    [Fact]
    public async Task OrganizerIdentityUsesTheIsolatedOrdinaryUserWorker()
    {
        using var workspace = new OrganizerTestWorkspace();
        string path = await workspace.WriteAsync("worker identity.txt", "offline organizer identity");
        FileInfo info = new(path);
        string workerDll = Path.Combine(
            workspace.RepositoryRoot,
            "src",
            "PCSearch.DuplicateWorker",
            "bin",
            "Debug",
            "net10.0-windows",
            "win-x64",
            "PCSearch.DuplicateWorker.dll");
        string dotnet = Path.Combine(workspace.RepositoryRoot, ".tools", "dotnet", "dotnet.exe");
        var worker = new DuplicateHashWorkerClient(new DuplicateHashingOptions(
            workerDll,
            HashTimeout: TimeSpan.FromSeconds(20),
            WorkerHostPath: dotnet));
        var identity = new DuplicateWorkerOrganizerIdentityService(worker);

        string hash = await identity.ComputeFullHashAsync(path, info.Length, info.LastWriteTimeUtc);

        Assert.Equal(await HashAsync(path), hash);
        await Assert.ThrowsAsync<OrganizerIdentityException>(() =>
            identity.ComputeFullHashAsync(path, info.Length + 1, info.LastWriteTimeUtc));
    }

    [Fact]
    public async Task ApplyRechecksCollisionAndNeverOverwritesAfterDryRun()
    {
        using var workspace = new OrganizerTestWorkspace();
        string source = await workspace.WriteAsync("Helios one.txt", "source-one");
        await workspace.WriteAsync("Helios two.txt", "source-two");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);
        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);
        OrganizerDryRun dryRun = await service.DryRunAsync(workspace.Path, [analysis.Suggestions.Single(item => item.Candidate.FullPath == source)]);
        string destination = Assert.Single(dryRun.Items).Suggestion.DestinationPath;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllTextAsync(destination, "existing-destination");

        OrganizerExecutionResult result = await service.ApplyAsync(dryRun, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.Failed, result.Status);
        Assert.Equal("source-one", await File.ReadAllTextAsync(source));
        Assert.Equal("existing-destination", await File.ReadAllTextAsync(destination));
        OrganizerOperation log = Assert.Single(await service.GetHistoryAsync());
        Assert.Equal(OrganizerMoveStatus.Failed, Assert.Single(log.Items).Status);
    }

    [Fact]
    public async Task InterruptedMoveIsRecoveredFromPathsAndVerifiedIdentity()
    {
        using var workspace = new OrganizerTestWorkspace();
        string source = await workspace.WriteAsync("Vega one.txt", "recover-one");
        await workspace.WriteAsync("Vega two.txt", "recover-two");
        await using SqliteIndexStore store = await workspace.CreateIndexedStoreAsync();
        OrganizerService service = CreateService(workspace, store);
        OrganizerAnalysis analysis = await service.AnalyzeAsync(workspace.Path);
        OrganizerDryRun dryRun = await service.DryRunAsync(workspace.Path, [analysis.Suggestions.Single(item => item.Candidate.FullPath == source)]);
        OrganizerDryRunItem preview = Assert.Single(dryRun.Items);
        Guid operationId = Guid.NewGuid();
        var item = new OrganizerOperationItem(
            operationId,
            0,
            source,
            preview.Suggestion.DestinationPath,
            DateTime.UtcNow,
            preview.IdentityHash!,
            preview.Suggestion.Candidate.Size,
            preview.Suggestion.Candidate.ModifiedUtc,
            OrganizerMoveStatus.Prepared);
        await store.CreateOrganizerOperationAsync(new OrganizerOperation(
            operationId,
            workspace.Path,
            DateTime.UtcNow,
            OrganizerOperationStatus.Applying,
            [item]));
        Directory.CreateDirectory(Path.GetDirectoryName(item.NewPath)!);
        File.Move(item.OriginalPath, item.NewPath, false);

        int recovered = await service.RecoverInterruptedOperationsAsync();

        Assert.Equal(1, recovered);
        OrganizerOperation log = Assert.Single(await service.GetHistoryAsync());
        Assert.Equal(OrganizerOperationStatus.Applied, log.Status);
        Assert.Equal(OrganizerMoveStatus.Applied, Assert.Single(log.Items).Status);
        Assert.Equal(OrganizerOperationStatus.Undone, (await service.UndoAsync(operationId, true)).Status);
        Assert.Equal("recover-one", await File.ReadAllTextAsync(source));
    }

    private static OrganizerService CreateService(OrganizerTestWorkspace workspace, SqliteIndexStore store)
    {
        var safety = new OrganizerSafetyPolicy(new OrganizerSafetyOptions([workspace.TestDataRoot]));
        return new OrganizerService(
            store,
            new OrganizerAnalyzer(store, safety),
            safety,
            new TestIdentityService(),
            NullLogger<OrganizerService>.Instance);
    }

    private static async Task<string> HashAsync(string path) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));

    private sealed class TestIdentityService : IOrganizerIdentityService
    {
        public async Task<string> ComputeFullHashAsync(
            string path,
            long expectedSize,
            DateTime expectedModifiedUtc,
            CancellationToken cancellationToken = default)
        {
            FileInfo before = new(path);
            if (before.Length != expectedSize || before.LastWriteTimeUtc.Ticks != expectedModifiedUtc.ToUniversalTime().Ticks)
            {
                throw new OrganizerIdentityException("source_changed", "Source changed.");
            }

            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
            FileInfo after = new(path);
            if (after.Length != expectedSize || after.LastWriteTimeUtc.Ticks != expectedModifiedUtc.ToUniversalTime().Ticks)
            {
                throw new OrganizerIdentityException("source_changed", "Source changed.");
            }

            return Convert.ToHexString(hash);
        }
    }

    private sealed class OrganizerTestWorkspace : IDisposable
    {
        public OrganizerTestWorkspace()
        {
            RepositoryRoot = FindRepositoryRoot();
            TestDataRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(RepositoryRoot, "test-data"));
            Path = System.IO.Path.Combine(TestDataRoot, "organizer-tests", Guid.NewGuid().ToString("N"));
            if (!OrganizerSafetyPolicy.IsWithin(Path, TestDataRoot))
            {
                throw new InvalidOperationException("Organizer tests must remain inside the repository test-data folder.");
            }

            Directory.CreateDirectory(Path);
        }

        public string RepositoryRoot { get; }
        public string TestDataRoot { get; }
        public string Path { get; }

        public async Task<string> WriteAsync(string name, string contents)
        {
            string path = System.IO.Path.Combine(Path, name);
            await File.WriteAllTextAsync(path, contents);
            return path;
        }

        public async Task<SqliteIndexStore> CreateIndexedStoreAsync()
        {
            var store = new SqliteIndexStore(System.IO.Path.Combine(Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
            await store.InitializeAsync();
            IndexRoot root = await store.GetOrCreateRootAsync(Path);
            long scan = await store.BeginScanAsync(root.Id);
            foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.TopDirectoryOnly)
                         .Where(static file => !string.Equals(System.IO.Path.GetExtension(file), ".db", StringComparison.OrdinalIgnoreCase)
                            && !file.Contains(".db-", StringComparison.OrdinalIgnoreCase)))
            {
                FileInfo info = new(file);
                await store.UpsertAsync(root.Id, scan, new FileMetadata(
                    info.Name,
                    info.FullName,
                    PathNormalizer.NormalizeSearchText(info.Name),
                    PathNormalizer.NormalizePath(info.FullName),
                    info.Extension.ToUpperInvariant(),
                    info.Length,
                    info.CreationTimeUtc,
                    info.LastWriteTimeUtc,
                    DateTime.UtcNow,
                    info.Attributes,
                    false));
            }

            await store.CompleteScanAsync(root.Id, scan);
            return store;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path) && OrganizerSafetyPolicy.IsWithin(Path, TestDataRoot))
            {
                Directory.Delete(Path, true);
            }
        }

        private static string FindRepositoryRoot()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "PCSearch.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
        }
    }
}
