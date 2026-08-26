using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;
using PCSearch.Duplicates;
using PCSearch.Indexer;
using PCSearch.Organizer;

namespace PCSearch.IntegrationTests;

public sealed class OrganizerEndToEndTests
{
    [Fact(Timeout = 60_000)]
    public async Task ApprovedMovesAndUndoConvergeThroughTheLiveIndexWithoutChangingContents()
    {
        using var workspace = new OrganizerIntegrationWorkspace();
        string rootPath = Path.Combine(workspace.Path, "Test");
        Directory.CreateDirectory(rootPath);
        string first = Path.Combine(rootPath, "Cairo proposal.txt");
        string second = Path.Combine(rootPath, "Cairo budget.csv");
        await File.WriteAllTextAsync(first, "مرحبا من القاهرة");
        await File.WriteAllTextAsync(second, "item,cost\nlocal,42");
        string firstHash = await HashAsync(first);
        string secondHash = await HashAsync(second);

        var store = new SqliteIndexStore(Path.Combine(workspace.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromSeconds(30));
        await using var coordinator = new IndexCoordinator(store, scanner, monitor, NullLogger<IndexCoordinator>.Instance);
        await coordinator.InitializeAsync();
        await coordinator.IndexAndWatchAsync(rootPath);
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);

        (string workerDll, string dotnet) = workspace.FindWorker();
        var worker = new DuplicateHashWorkerClient(new DuplicateHashingOptions(
            workerDll,
            HashTimeout: TimeSpan.FromSeconds(20),
            WorkerHostPath: dotnet));
        var safety = new OrganizerSafetyPolicy(new OrganizerSafetyOptions([workspace.TestDataRoot]));
        var organizer = new OrganizerService(
            store,
            new OrganizerAnalyzer(store, safety),
            safety,
            new DuplicateWorkerOrganizerIdentityService(worker),
            NullLogger<OrganizerService>.Instance);

        OrganizerAnalysis analysis = await organizer.AnalyzeAsync(rootPath);
        OrganizerDryRun dryRun = await organizer.DryRunAsync(rootPath, analysis.Suggestions);
        OrganizerExecutionResult applied = await organizer.ApplyAsync(dryRun, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.Applied, applied.Status);
        Assert.Equal(2, applied.AppliedCount);
        await EventuallyAsync(async () =>
        {
            IReadOnlyList<IndexedEntrySnapshot> snapshot = await store.ReadSnapshotAsync(root.Id);
            return snapshot.Count(item => !item.IsDirectory && item.FullPath.Contains(OrganizerCapabilities.DestinationFolderName, StringComparison.OrdinalIgnoreCase)) == 2
                && snapshot.All(item => !string.Equals(item.FullPath, first, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(item.FullPath, second, StringComparison.OrdinalIgnoreCase));
        });
        Assert.Equal(firstHash, await HashAsync(dryRun.Items.Single(item => item.Suggestion.Candidate.FullPath == first).Suggestion.DestinationPath));
        Assert.Equal(secondHash, await HashAsync(dryRun.Items.Single(item => item.Suggestion.Candidate.FullPath == second).Suggestion.DestinationPath));

        OrganizerExecutionResult undone = await organizer.UndoAsync(applied.OperationId!.Value, explicitUserApproval: true);

        Assert.Equal(OrganizerOperationStatus.Undone, undone.Status);
        await EventuallyAsync(async () =>
        {
            IReadOnlyList<IndexedEntrySnapshot> snapshot = await store.ReadSnapshotAsync(root.Id);
            return snapshot.Any(item => string.Equals(item.FullPath, first, StringComparison.OrdinalIgnoreCase))
                && snapshot.Any(item => string.Equals(item.FullPath, second, StringComparison.OrdinalIgnoreCase))
                && snapshot.All(item => item.IsDirectory || !item.FullPath.Contains(OrganizerCapabilities.DestinationFolderName, StringComparison.OrdinalIgnoreCase));
        });
        Assert.Equal(firstHash, await HashAsync(first));
        Assert.Equal(secondHash, await HashAsync(second));
        OrganizerOperation log = Assert.Single(await organizer.GetHistoryAsync());
        Assert.Equal(OrganizerOperationStatus.Undone, log.Status);
        Assert.All(log.Items, static item => Assert.Equal(OrganizerMoveStatus.Undone, item.Status));
    }

    private static async Task<string> HashAsync(string path) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The live organizer/index state did not converge within twelve seconds.");
    }

    private sealed class OrganizerIntegrationWorkspace : IDisposable
    {
        public OrganizerIntegrationWorkspace()
        {
            RepositoryRoot = FindRepositoryRoot();
            TestDataRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(RepositoryRoot, "test-data"));
            Path = System.IO.Path.Combine(TestDataRoot, "organizer-integration", Guid.NewGuid().ToString("N"));
            if (!OrganizerSafetyPolicy.IsWithin(Path, TestDataRoot))
            {
                throw new InvalidOperationException("Organizer integration must stay inside test-data.");
            }

            Directory.CreateDirectory(Path);
        }

        public string RepositoryRoot { get; }
        public string TestDataRoot { get; }
        public string Path { get; }

        public (string WorkerDll, string Dotnet) FindWorker() =>
            (System.IO.Path.Combine(RepositoryRoot, "src", "PCSearch.DuplicateWorker", "bin", "Debug", "net10.0-windows", "win-x64", "PCSearch.DuplicateWorker.dll"),
             System.IO.Path.Combine(RepositoryRoot, ".tools", "dotnet", "dotnet.exe"));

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
