using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

Dictionary<string, string?> options = Parse(args);
if (!Required(options, "app", out string appPath)
    || !Required(options, "root", out string rootPath)
    || !Required(options, "data-dir", out string dataDirectory)
    || !Required(options, "output", out string outputPath))
{
    Console.Error.WriteLine("Usage: PCSearch.IdleSoakHarness --app <exe> --root <folder> --data-dir <folder> --output <json> [--seconds 300] [--settle-seconds 30]");
    return 2;
}

int durationSeconds = Integer(options, "seconds", 300, 30, 3_600);
int settleSeconds = Integer(options, "settle-seconds", 30, 5, 600);
appPath = Path.GetFullPath(appPath);
rootPath = Path.GetFullPath(rootPath);
dataDirectory = Path.GetFullPath(dataDirectory);
outputPath = Path.GetFullPath(outputPath);
Directory.CreateDirectory(rootPath);
Directory.CreateDirectory(dataDirectory);
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
await File.WriteAllBytesAsync(Path.Combine(rootPath, "idle-metadata-fixture.bin"), [0x50, 0x43, 0x53]);

string metricsPath = Path.Combine(dataDirectory, "idle-app-metrics.json");
var start = new ProcessStartInfo(appPath) { UseShellExecute = false };
start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
    RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
start.ArgumentList.Add("--data-dir");
start.ArgumentList.Add(dataDirectory);
start.ArgumentList.Add("--index-root");
start.ArgumentList.Add(rootPath);
start.ArgumentList.Add("--metrics-path");
start.ArgumentList.Add(metricsPath);
using Process app = Process.Start(start) ?? throw new InvalidOperationException("PCSearch could not be launched.");

string? failure = null;
bool gracefulExit = false;
double cpuMilliseconds = 0;
double normalizedCpuPercent = 0;
long readBytes = 0;
long writtenBytes = 0;
long otherBytes = 0;
long databaseGrowthBytes = 0;
long peakWorkingSet = 0;
int peakHandles = 0;
int peakThreads = 0;
var samples = new List<object>();
var workersSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
string[] workerNames =
[
    "PCSearch.ContentWorker", "PCSearch.OcrWorker", "PCSearch.SemanticWorker",
    "PCSearch.DuplicateWorker", "PCSearch.VisualWorker", "PCSearch.MediaWorker",
];

try
{
    IntPtr windowHandle = await WaitForWindowAsync(app, TimeSpan.FromSeconds(30));
    ShowWindow(windowHandle, 6);
    await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
    app.Refresh();
    TimeSpan cpuBefore = app.TotalProcessorTime;
    IoCounters? ioBefore = ReadIo(app);
    long databaseBefore = DatabaseBytes(dataDirectory);
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < TimeSpan.FromSeconds(durationSeconds))
    {
        app.Refresh();
        peakWorkingSet = Math.Max(peakWorkingSet, app.WorkingSet64);
        peakHandles = Math.Max(peakHandles, app.HandleCount);
        peakThreads = Math.Max(peakThreads, app.Threads.Count);
        foreach (string worker in workerNames)
        {
            using Process? process = Process.GetProcessesByName(worker).FirstOrDefault();
            if (process is not null) workersSeen.Add(worker);
        }
        samples.Add(new
        {
            elapsedSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1),
            workingSetBytes = app.WorkingSet64,
            handles = app.HandleCount,
            threads = app.Threads.Count,
        });
        await Task.Delay(TimeSpan.FromSeconds(5));
    }

    app.Refresh();
    cpuMilliseconds = (app.TotalProcessorTime - cpuBefore).TotalMilliseconds;
    normalizedCpuPercent = cpuMilliseconds / (durationSeconds * 1_000d * Environment.ProcessorCount) * 100d;
    IoCounters? ioAfter = ReadIo(app);
    if (ioBefore is not null && ioAfter is not null)
    {
        readBytes = checked((long)(ioAfter.Value.ReadTransferCount - ioBefore.Value.ReadTransferCount));
        writtenBytes = checked((long)(ioAfter.Value.WriteTransferCount - ioBefore.Value.WriteTransferCount));
        otherBytes = checked((long)(ioAfter.Value.OtherTransferCount - ioBefore.Value.OtherTransferCount));
    }
    databaseGrowthBytes = DatabaseBytes(dataDirectory) - databaseBefore;
    gracefulExit = app.CloseMainWindow() && await WaitForExitAsync(app, TimeSpan.FromSeconds(15));
}
catch (Exception exception)
{
    failure = exception.ToString();
}
finally
{
    if (!app.HasExited)
    {
        app.Kill(entireProcessTree: true);
        await app.WaitForExitAsync();
    }
}

string[] workersAliveAtEnd = workerNames.Where(name => Process.GetProcessesByName(name).Length > 0).ToArray();
bool passed = failure is null
    && gracefulExit
    && normalizedCpuPercent < 2d
    && writtenBytes < 10 * 1024 * 1024
    && databaseGrowthBytes < 10 * 1024 * 1024
    && workersAliveAtEnd.Length == 0;
var report = new
{
    durationSeconds,
    settleSeconds,
    samples = samples.Count,
    passed,
    gracefulExit,
    resources = new
    {
        cpuMilliseconds,
        normalizedCpuPercent,
        peakWorkingSetBytes = peakWorkingSet,
        peakHandles,
        peakThreads,
        readBytes,
        writtenBytes,
        otherBytes,
        databaseGrowthBytes,
    },
    workersSeen = workersSeen.Order().ToArray(),
    workersAliveAtEnd,
    appMetricsWritten = File.Exists(metricsPath),
    failure,
    sampleData = samples,
};
await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));
return passed ? 0 : 5;

static async Task<IntPtr> WaitForWindowAsync(Process process, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (process.HasExited) throw new InvalidOperationException($"PCSearch exited with code {process.ExitCode}.");
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
        await Task.Delay(100);
    }
    throw new TimeoutException("PCSearch did not show its window.");
}

static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
{
    try { await process.WaitForExitAsync().WaitAsync(timeout); return true; }
    catch (TimeoutException) { return false; }
}

static long DatabaseBytes(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
    .Where(path => path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase))
    .Sum(path => new FileInfo(path).Length);

static IoCounters? ReadIo(Process process) => GetProcessIoCounters(process.Handle, out IoCounters counters) ? counters : null;

static Dictionary<string, string?> Parse(string[] values)
{
    var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    for (int index = 0; index < values.Length; index++)
    {
        string value = values[index];
        if (!value.StartsWith("--", StringComparison.Ordinal)) continue;
        string key = value[2..];
        result[key] = index + 1 < values.Length && !values[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? values[++index]
            : null;
    }
    return result;
}

static bool Required(Dictionary<string, string?> values, string name, out string value)
{
    if (values.TryGetValue(name, out string? candidate) && !string.IsNullOrWhiteSpace(candidate))
    { value = candidate; return true; }
    value = string.Empty;
    return false;
}

static int Integer(Dictionary<string, string?> values, string name, int fallback, int minimum, int maximum) =>
    values.TryGetValue(name, out string? text) && int.TryParse(text, out int value)
        ? Math.Clamp(value, minimum, maximum)
        : fallback;

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters counters);

[DllImport("user32.dll")]
static extern bool ShowWindow(IntPtr windowHandle, int command);

[StructLayout(LayoutKind.Sequential)]
readonly struct IoCounters
{
    public readonly ulong ReadOperationCount;
    public readonly ulong WriteOperationCount;
    public readonly ulong OtherOperationCount;
    public readonly ulong ReadTransferCount;
    public readonly ulong WriteTransferCount;
    public readonly ulong OtherTransferCount;
}
