using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;
using PCSearch.Windows.Ntfs;

Dictionary<string, string?> options = Parse(args);
if (!options.TryGetValue("root", out string? rootOption)
    || !options.TryGetValue("data-dir", out string? dataOption)
    || string.IsNullOrWhiteSpace(rootOption)
    || string.IsNullOrWhiteSpace(dataOption))
{
    Console.Error.WriteLine("Usage: PCSearch.AcceptanceHarness --root <path> --data-dir <path> [--require-incremental]");
    return 2;
}

string rootPath = Path.GetFullPath(rootOption);
string dataPath = Path.GetFullPath(dataOption);
Directory.CreateDirectory(rootPath);
Directory.CreateDirectory(dataPath);
var store = new SqliteIndexStore(Path.Combine(dataPath, "pcsearch.db"), NullLogger<SqliteIndexStore>.Instance);
var exclusions = new IndexExclusionPolicy([dataPath, AppContext.BaseDirectory]);
var identities = new WindowsFileIdentityProvider();
var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, exclusions, identities);
var monitor = new FileChangeMonitor(store, scanner, NullLogger<FileChangeMonitor>.Instance, TimeSpan.FromHours(1));
var discovery = new WindowsVolumeDiscoveryService();
var journal = new JournalPipeClient();
VolumeDescriptor diagnosticVolume = await discovery.FindForPathAsync(rootPath)
    ?? throw new InvalidOperationException("The acceptance root is not on a mounted volume.");
JournalSnapshot diagnosticSnapshot = await journal.QueryAsync(diagnosticVolume, rootPath);
var engine = new IncrementalSynchronizationEngine(store, journal, scanner, NullLogger<IncrementalSynchronizationEngine>.Instance);
await using var coordinator = new IndexCoordinator(
    store,
    scanner,
    monitor,
    NullLogger<IndexCoordinator>.Instance,
    discovery,
    engine);
await coordinator.InitializeAsync();
IndexRoot beforeRoot = await store.GetOrCreateRootAsync(rootPath);
long fullScansBefore = await store.GetFullScanCountAsync(beforeRoot.Id);
TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
var stopwatch = Stopwatch.StartNew();
await coordinator.IndexAndWatchAsync(rootPath);
stopwatch.Stop();
VolumeDescriptor volume = await discovery.FindForPathAsync(rootPath)
    ?? throw new InvalidOperationException("The acceptance root is not on a mounted volume.");
IndexedVolume indexedVolume = await store.UpsertVolumeAsync(volume);
IndexRoot root = await store.GetOrCreateRootForVolumeAsync(rootPath, indexedVolume.Id, volume.CurrentMountPath);
long fullScansAfter = await store.GetFullScanCountAsync(root.Id);
IndexVerificationReport verification = await new IndexVerificationService(store, exclusions).VerifyAsync(root);
RootSynchronizationState? sync = await store.GetSynchronizationStateAsync(root.Id);
using Process current = Process.GetCurrentProcess();
var report = new
{
    root = rootPath,
    fileCount = await store.CountAsync(root.Id),
    elapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
    cpuMilliseconds = (current.TotalProcessorTime - cpuBefore).TotalMilliseconds,
    peakWorkingSetBytes = current.PeakWorkingSet64,
    fullScansBefore,
    fullScansAfter,
    journalBatches = sync?.JournalBatchCount ?? 0,
    lastProcessedUsn = sync?.LastProcessedUsn,
    journalId = sync?.JournalId?.ToString("X16", CultureInfo.InvariantCulture),
    journalAvailability = diagnosticSnapshot.Availability.ToString(),
    journalDiagnostic = diagnosticSnapshot.Diagnostic,
    incrementalAvailable = coordinator.Status.IsIncrementalRecoveryAvailable,
    consistent = verification.IsConsistent,
    missing = verification.MissingPaths.Count,
    extra = verification.ExtraPaths.Count,
    wrongMetadata = verification.WrongMetadataPaths.Count,
    duplicatePaths = verification.DuplicatePaths.Count,
    missingPaths = verification.MissingPaths.Take(25),
    extraPaths = verification.ExtraPaths.Take(25),
    wrongMetadataPaths = verification.WrongMetadataPaths.Take(25),
    duplicatePathSamples = verification.DuplicatePaths.Take(25),
};
string reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(reportJson);
if (options.TryGetValue("output", out string? outputOption) && !string.IsNullOrWhiteSpace(outputOption))
{
    string outputPath = Path.GetFullPath(outputOption);
    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
    await File.WriteAllTextAsync(outputPath, reportJson);
}
if (!verification.IsConsistent)
{
    return 5;
}

if (options.ContainsKey("require-incremental"))
{
    if (!coordinator.Status.IsIncrementalRecoveryAvailable)
    {
        return 4;
    }

    if (fullScansAfter != fullScansBefore)
    {
        return 3;
    }
}

return 0;

static Dictionary<string, string?> Parse(IReadOnlyList<string> arguments)
{
    var parsed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    for (int index = 0; index < arguments.Count; index++)
    {
        string argument = arguments[index];
        if (!argument.StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        string key = argument[2..];
        string? value = index + 1 < arguments.Count && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? arguments[++index]
            : null;
        parsed[key] = value;
    }

    return parsed;
}
