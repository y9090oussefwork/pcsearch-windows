using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Duplicates;
using PCSearch.Organizer;

const int syntheticRows = 100_000;
const int realMoveFiles = 10;
string repositoryRoot = FindRepositoryRoot();
string testDataRoot = Path.GetFullPath(Path.Combine(repositoryRoot, "test-data"));
string workspace = Path.Combine(testDataRoot, "organizer-benchmark", Guid.NewGuid().ToString("N"));
if (!OrganizerSafetyPolicy.IsWithin(workspace, testDataRoot))
{
    throw new InvalidOperationException("Organizer benchmarks must remain inside test-data.");
}

Directory.CreateDirectory(workspace);
try
{
    string databasePath = Path.Combine(workspace, "index.db");
    await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
    await store.InitializeAsync();
    var safety = new OrganizerSafetyPolicy(new OrganizerSafetyOptions([testDataRoot]));
    var analyzer = new OrganizerAnalyzer(store, safety);

    string syntheticRoot = Path.Combine(workspace, "synthetic");
    Directory.CreateDirectory(syntheticRoot);
    IndexRoot syntheticIndexRoot = await store.GetOrCreateRootAsync(syntheticRoot);
    long scan = await store.BeginScanAsync(syntheticIndexRoot.Id);
    var ingestWatch = Stopwatch.StartNew();
    for (int offset = 0; offset < syntheticRows; offset += 1_000)
    {
        var batch = new List<FileMetadata>(1_000);
        for (int index = offset; index < Math.Min(syntheticRows, offset + 1_000); index++)
        {
            string name = $"Context{index % 100:D3} document {index:D6}.txt";
            string path = Path.Combine(syntheticRoot, name);
            DateTime modified = new(638900000000000000L + index, DateTimeKind.Utc);
            batch.Add(new FileMetadata(
                name,
                path,
                PathNormalizer.NormalizeSearchText(name),
                PathNormalizer.NormalizePath(path),
                ".TXT",
                4_096 + index,
                modified,
                modified,
                modified,
                FileAttributes.Normal,
                false));
        }

        await store.UpsertBatchAsync(syntheticIndexRoot.Id, scan, batch);
    }

    await store.CompleteScanAsync(syntheticIndexRoot.Id, scan);
    ingestWatch.Stop();
    var analysisWatch = Stopwatch.StartNew();
    OrganizerAnalysis largeAnalysis = await analyzer.AnalyzeAsync(syntheticRoot);
    analysisWatch.Stop();
    if (!largeAnalysis.WasLimited || largeAnalysis.Suggestions.Count != OrganizerCapabilities.MaximumCandidates)
    {
        throw new InvalidOperationException("The bounded 100,000-row analysis did not produce the expected 5,000-item preview.");
    }

    string moveRoot = Path.Combine(workspace, "moves");
    Directory.CreateDirectory(moveRoot);
    var originalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int index = 0; index < realMoveFiles; index++)
    {
        string path = Path.Combine(moveRoot, $"Aurora item {index:D2}.txt");
        await File.WriteAllTextAsync(path, $"phase-seven-offline-source-{index:D2}");
        originalHashes[path] = await HashAsync(path);
    }

    IndexRoot moveIndexRoot = await store.GetOrCreateRootAsync(moveRoot);
    long moveScan = await store.BeginScanAsync(moveIndexRoot.Id);
    var moveMetadata = new List<FileMetadata>();
    foreach (string path in originalHashes.Keys)
    {
        FileInfo info = new(path);
        moveMetadata.Add(new FileMetadata(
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

    await store.UpsertBatchAsync(moveIndexRoot.Id, moveScan, moveMetadata);
    await store.CompleteScanAsync(moveIndexRoot.Id, moveScan);
    string configuration = AppContext.BaseDirectory.Contains("\\Release\\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
    string workerDll = Path.Combine(repositoryRoot, "src", "PCSearch.DuplicateWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.DuplicateWorker.dll");
    string dotnet = Path.Combine(repositoryRoot, ".tools", "dotnet", "dotnet.exe");
    var worker = new DuplicateHashWorkerClient(new DuplicateHashingOptions(
        workerDll,
        HashTimeout: TimeSpan.FromSeconds(30),
        WorkerHostPath: dotnet));
    var organizer = new OrganizerService(
        store,
        analyzer,
        safety,
        new DuplicateWorkerOrganizerIdentityService(worker),
        NullLogger<OrganizerService>.Instance);
    OrganizerAnalysis moveAnalysis = await organizer.AnalyzeAsync(moveRoot);

    var dryRunWatch = Stopwatch.StartNew();
    OrganizerDryRun dryRun = await organizer.DryRunAsync(moveRoot, moveAnalysis.Suggestions);
    dryRunWatch.Stop();
    var applyWatch = Stopwatch.StartNew();
    OrganizerExecutionResult applied = await organizer.ApplyAsync(dryRun, explicitUserApproval: true);
    applyWatch.Stop();
    if (applied.Status != OrganizerOperationStatus.Applied)
    {
        throw new InvalidOperationException("The real organizer apply benchmark did not complete.");
    }

    foreach (OrganizerDryRunItem item in dryRun.Items)
    {
        if (await HashAsync(item.Suggestion.DestinationPath) != originalHashes[item.Suggestion.Candidate.FullPath])
        {
            throw new InvalidOperationException("A moved benchmark source changed contents.");
        }
    }

    var undoWatch = Stopwatch.StartNew();
    OrganizerExecutionResult undone = await organizer.UndoAsync(applied.OperationId!.Value, explicitUserApproval: true);
    undoWatch.Stop();
    if (undone.Status != OrganizerOperationStatus.Undone
        || originalHashes.Any(pair => !File.Exists(pair.Key) || HashAsync(pair.Key).GetAwaiter().GetResult() != pair.Value))
    {
        throw new InvalidOperationException("The organizer undo benchmark did not restore every unchanged source.");
    }

    OrganizerOperation operation = AssertSingle(await organizer.GetHistoryAsync());
    var report = new
    {
        generatedUtc = DateTime.UtcNow,
        environment = new
        {
            framework = Environment.Version.ToString(),
            logicalProcessors = Environment.ProcessorCount,
        },
        indexedAnalysis = new
        {
            rows = syntheticRows,
            ingestMilliseconds = ingestWatch.Elapsed.TotalMilliseconds,
            rowsPerSecond = syntheticRows / ingestWatch.Elapsed.TotalSeconds,
            analysisLimit = OrganizerCapabilities.MaximumCandidates,
            suggestions = largeAnalysis.Suggestions.Count,
            analysisMilliseconds = analysisWatch.Elapsed.TotalMilliseconds,
            databaseBytes = new FileInfo(databasePath).Length,
        },
        verifiedOperations = new
        {
            files = realMoveFiles,
            dryRunMilliseconds = dryRunWatch.Elapsed.TotalMilliseconds,
            applyMilliseconds = applyWatch.Elapsed.TotalMilliseconds,
            undoMilliseconds = undoWatch.Elapsed.TotalMilliseconds,
            sourceHashesUnchanged = true,
            operationId = operation.OperationId,
            finalStatus = operation.Status.ToString(),
            itemStatuses = operation.Items.Select(static item => item.Status.ToString()).Distinct().ToArray(),
            explicitApprovalRequired = true,
            overwriteAllowed = false,
        },
    };

    string output = args.Length > 0
        ? Path.GetFullPath(args[0])
        : Path.Combine(repositoryRoot, "artifacts", "benchmarks", "phase7-organizer.json");
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
}
finally
{
    if (Directory.Exists(workspace) && OrganizerSafetyPolicy.IsWithin(workspace, testDataRoot))
    {
        Directory.Delete(workspace, true);
    }
}

static async Task<string> HashAsync(string path) =>
    Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));

static OrganizerOperation AssertSingle(IReadOnlyList<OrganizerOperation> operations) =>
    operations.Count == 1 ? operations[0] : throw new InvalidOperationException("Expected one organizer operation log.");

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
}
