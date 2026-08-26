using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;

Dictionary<string, string?> options = Parse(args);
if (!TryRequired(options, "app", out string appPath)
    || !TryRequired(options, "root", out string rootPath)
    || !TryRequired(options, "data-dir", out string dataDirectory)
    || !TryRequired(options, "output", out string outputPath)
    || !TryRequired(options, "app-metrics", out string appMetricsPath))
{
    Console.Error.WriteLine(
        "Usage: PCSearch.UiStressHarness --app <PCSearch.exe> --root <folder> --data-dir <folder> --output <json> --app-metrics <json> [--offline] [--idle] [--vector-backend zvec]");
    return 2;
}

appPath = Path.GetFullPath(appPath);
rootPath = Path.GetFullPath(rootPath);
dataDirectory = Path.GetFullPath(dataDirectory);
outputPath = Path.GetFullPath(outputPath);
appMetricsPath = Path.GetFullPath(appMetricsPath);
Directory.CreateDirectory(rootPath);
Directory.CreateDirectory(dataDirectory);
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
await SeedAsync(rootPath);
bool idleMode = options.ContainsKey("idle");
bool offlineMode = options.ContainsKey("offline");
string vectorBackend = options.TryGetValue("vector-backend", out string? requestedVectorBackend)
    && string.Equals(requestedVectorBackend, "zvec", StringComparison.OrdinalIgnoreCase)
        ? "zvec"
        : "hnsw";

using Process? journalService = Process.GetProcessesByName("PCSearch.JournalService").FirstOrDefault();
TimeSpan? serviceCpuBefore = TryGetTotalProcessorTime(journalService);
long? servicePeakWorkingSet = TryGetWorkingSet(journalService);
string? serviceMetricsDiagnostic = journalService is null
    ? "PCSearch.JournalService was not running."
    : serviceCpuBefore is null || servicePeakWorkingSet is null
        ? "Windows denied the unelevated harness access to LocalSystem process counters."
        : null;

var startInfo = new ProcessStartInfo(appPath) { UseShellExecute = false };
startInfo.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
    RuntimeEnvironment.GetRuntimeDirectory(),
    "..", "..", ".."));
if (offlineMode)
{
    const string deniedProxy = "http://127.0.0.1:9";
    startInfo.Environment["HTTP_PROXY"] = deniedProxy;
    startInfo.Environment["HTTPS_PROXY"] = deniedProxy;
    startInfo.Environment["ALL_PROXY"] = deniedProxy;
    startInfo.Environment["NO_PROXY"] = string.Empty;
}
startInfo.ArgumentList.Add("--data-dir");
startInfo.ArgumentList.Add(dataDirectory);
startInfo.ArgumentList.Add("--index-root");
startInfo.ArgumentList.Add(rootPath);
startInfo.ArgumentList.Add("--metrics-path");
startInfo.ArgumentList.Add(appMetricsPath);
if (vectorBackend == "zvec")
{
    startInfo.ArgumentList.Add("--vector-backend");
    startInfo.ArgumentList.Add("zvec");
}
using Process app = Process.Start(startInfo) ?? throw new InvalidOperationException("PCSearch could not be launched.");

bool gracefulExit = false;
var latencySamples = new List<double>();
var pumpSamples = new List<double>();
int pumpTimeouts = 0;
int stallsOver100Ms = 0;
int stallsOver250Ms = 0;
int stallsOver500Ms = 0;
long peakWorkingSet = 0;
int peakHandles = 0;
int peakThreads = 0;
double uiCpuMilliseconds = 0;
bool pathSearchCorrect = false;
bool rapidReplacementCorrect = false;
bool finalCreateVisible = false;
bool finalDeleteAbsent = false;
bool organizerEntryVisible = false;
bool visualToggleVisible = false;
bool mediaToggleVisible = false;
bool faceToggleVisible = false;
bool findPersonEntryVisible = false;
string? failure = null;
int filesystemOperations = idleMode ? 0 : 14_500;

try
{
    IntPtr windowHandle = await WaitForMainWindowAsync(app, TimeSpan.FromSeconds(30));
    AutomationElement window = AutomationElement.FromHandle(windowHandle);
    AutomationElement searchBox = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.NameProperty, "Search file names, paths, document text, related ideas, what appears in images, or audio and video transcripts")))
        ?? throw new InvalidOperationException("The WPF search box was not exposed to UI Automation.");
    var valuePattern = (ValuePattern)searchBox.GetCurrentPattern(ValuePattern.Pattern);
    await WaitForReadyStatusAsync(window, TimeSpan.FromSeconds(45));
    AutomationElement? organizerEntry = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Open Smart Organizer for this indexed folder")));
    organizerEntryVisible = organizerEntry is not null && organizerEntry.Current.IsEnabled;
    AutomationElement? visualToggle = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.NameProperty, "Enable local visual image search")));
    visualToggleVisible = visualToggle is not null && visualToggle.Current.IsEnabled;
    AutomationElement? mediaToggle = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.NameProperty, "Enable local audio and video transcript search")));
    mediaToggleVisible = mediaToggle is not null && mediaToggle.Current.IsEnabled;
    AutomationElement? faceToggle = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.NameProperty, "Enable local face search for the selected folder")));
    faceToggleVisible = faceToggle is not null && faceToggle.Current.IsEnabled;
    AutomationElement? findPersonEntry = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Choose a photo and find possible face matches")));
    findPersonEntryVisible = findPersonEntry is not null;

    valuePattern.SetValue("path-only-segment-07");
    pathSearchCorrect = await WaitForElementNameAsync(window, "path-result-07.txt", TimeSpan.FromSeconds(5));

    using var monitoringCancellation = new CancellationTokenSource();
    Task operations = idleMode
        ? Task.CompletedTask
        : Task.Run(() => RunFilesystemOperationsAsync(rootPath));
    Task messagePump = Task.Run(async () =>
    {
        while (!monitoringCancellation.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            IntPtr result;
            IntPtr ok = SendMessageTimeout(
                windowHandle,
                0,
                IntPtr.Zero,
                IntPtr.Zero,
                SendMessageTimeoutFlags.AbortIfHung,
                600,
                out result);
            stopwatch.Stop();
            lock (pumpSamples)
            {
                pumpSamples.Add(stopwatch.Elapsed.TotalMilliseconds);
                if (ok == IntPtr.Zero)
                {
                    pumpTimeouts++;
                }
                if (stopwatch.Elapsed.TotalMilliseconds > 100)
                {
                    stallsOver100Ms++;
                }
                if (stopwatch.Elapsed.TotalMilliseconds > 250)
                {
                    stallsOver250Ms++;
                }
                if (stopwatch.Elapsed.TotalMilliseconds > 500)
                {
                    stallsOver500Ms++;
                }
            }
            await Task.Delay(25, monitoringCancellation.Token);
        }
    });
    Task resources = Task.Run(async () =>
    {
        while (!monitoringCancellation.IsCancellationRequested)
        {
            app.Refresh();
            peakWorkingSet = Math.Max(peakWorkingSet, app.WorkingSet64);
            peakHandles = Math.Max(peakHandles, app.HandleCount);
            peakThreads = Math.Max(peakThreads, app.Threads.Count);
            uiCpuMilliseconds = Math.Max(uiCpuMilliseconds, app.TotalProcessorTime.TotalMilliseconds);
            if (journalService is not null)
            {
                long? currentServiceWorkingSet = TryGetWorkingSet(journalService);
                if (currentServiceWorkingSet is not null)
                {
                    servicePeakWorkingSet = Math.Max(servicePeakWorkingSet ?? 0, currentServiceWorkingSet.Value);
                }
            }
            await Task.Delay(50, monitoringCancellation.Token);
        }
    });

    valuePattern.SetValue("seed-document");
    if (!await WaitForNonZeroResultCountAsync(window, TimeSpan.FromSeconds(5)))
    {
        throw new InvalidOperationException("The many-results search did not return its first row.");
    }
    foreach (string partialQuery in new[] { "searchprobe-0", "searchprobe-00", "searchprobe-000", "searchprobe-0007" })
    {
        valuePattern.SetValue(partialQuery);
        await Task.Delay(20);
    }
    if (!await WaitForElementNameAsync(window, "searchprobe-0007.txt", TimeSpan.FromSeconds(5)))
    {
        throw new InvalidOperationException("The fast typing/backspacing control query did not converge.");
    }

    for (int index = 0; index < 40; index++)
    {
        string query = $"searchprobe-{index:D4}";
        string expected = query + ".txt";
        var stopwatch = Stopwatch.StartNew();
        valuePattern.SetValue(query);
        if (!await WaitForElementNameAsync(window, expected, TimeSpan.FromSeconds(5)))
        {
            throw new InvalidOperationException($"Search result {expected} did not appear during the stress run.");
        }
        stopwatch.Stop();
        latencySamples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }

    await operations.WaitAsync(TimeSpan.FromSeconds(90));
    monitoringCancellation.Cancel();
    await IgnoreCancellationAsync(messagePump);
    await IgnoreCancellationAsync(resources);

    if (idleMode)
    {
        finalCreateVisible = true;
        finalDeleteAbsent = true;
    }
    else
    {
        valuePattern.SetValue("stress-renamed-2499");
        finalCreateVisible = await WaitForElementNameAsync(window, "stress-renamed-2499.txt", TimeSpan.FromSeconds(30));
        valuePattern.SetValue("stress-renamed-0000");
        await Task.Delay(500);
        finalDeleteAbsent = !ElementNameExists(window, "stress-renamed-0000.txt");
    }

    valuePattern.SetValue("stale-query-result");
    if (!await WaitForElementNameAsync(window, "stale-query-result.txt", TimeSpan.FromSeconds(5)))
    {
        throw new InvalidOperationException("The stale-query control result did not appear.");
    }
    valuePattern.SetValue("final-query-result");
    bool finalReplacementVisible = await WaitForElementNameAsync(window, "final-query-result.txt", TimeSpan.FromSeconds(5));
    await Task.Delay(350);
    rapidReplacementCorrect = finalReplacementVisible && !ElementNameExists(window, "stale-query-result.txt");

    app.Refresh();
    peakWorkingSet = Math.Max(peakWorkingSet, app.PeakWorkingSet64);
    peakHandles = Math.Max(peakHandles, app.HandleCount);
    peakThreads = Math.Max(peakThreads, app.Threads.Count);
    uiCpuMilliseconds = Math.Max(uiCpuMilliseconds, app.TotalProcessorTime.TotalMilliseconds);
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

TimeSpan? serviceCpuAfter = serviceCpuBefore;
if (journalService is not null)
{
    serviceCpuAfter = TryGetTotalProcessorTime(journalService);
    long? finalServiceWorkingSet = TryGetWorkingSet(journalService);
    if (finalServiceWorkingSet is not null)
    {
        servicePeakWorkingSet = Math.Max(servicePeakWorkingSet ?? 0, finalServiceWorkingSet.Value);
    }
}

latencySamples.Sort();
pumpSamples.Sort();
var report = new
{
    root = rootPath,
    mode = idleMode ? "idle" : "stress",
    offlineEnvironment = offlineMode,
    vectorBackend,
    filesystemOperations,
    expectedFinalEntries = idleMode ? 2_628 : 4_128,
    search = new
    {
        samples = latencySamples.Count,
        p50Milliseconds = Percentile(latencySamples, 0.50),
        p95Milliseconds = Percentile(latencySamples, 0.95),
        p99Milliseconds = Percentile(latencySamples, 0.99),
        maximumMilliseconds = latencySamples.Count == 0 ? 0 : latencySamples[^1],
        pathSearchCorrect,
        rapidReplacementCorrect,
        finalCreateVisible,
        finalDeleteAbsent,
        organizerEntryVisible,
        visualToggleVisible,
        mediaToggleVisible,
        faceToggleVisible,
        findPersonEntryVisible,
    },
    responsiveness = new
    {
        samples = pumpSamples.Count,
        p95Milliseconds = Percentile(pumpSamples, 0.95),
        maximumMilliseconds = pumpSamples.Count == 0 ? 0 : pumpSamples[^1],
        stallsOver100Ms,
        stallsOver250Ms,
        stallsOver500Ms,
        timeoutsAt600Ms = pumpTimeouts,
    },
    resources = new
    {
        uiCpuMilliseconds,
        uiPeakWorkingSetBytes = peakWorkingSet,
        uiPeakHandles = peakHandles,
        uiPeakThreads = peakThreads,
        serviceCpuMilliseconds = serviceCpuBefore is not null && serviceCpuAfter is not null
            ? (serviceCpuAfter.Value - serviceCpuBefore.Value).TotalMilliseconds
            : (double?)null,
        servicePeakWorkingSetBytes = servicePeakWorkingSet,
        combinedPeakWorkingSetBytes = servicePeakWorkingSet is null
            ? (long?)null
            : peakWorkingSet + servicePeakWorkingSet.Value,
        serviceMetricsDiagnostic,
        databaseAndWalBytes = DatabaseAndWalBytes(dataDirectory),
    },
    gracefulExit,
    appMetricsWritten = File.Exists(appMetricsPath),
    failure,
};
await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));

bool passed = failure is null
    && gracefulExit
    && latencySamples.Count == 40
    && Percentile(latencySamples, 0.95) < 500
    && pumpTimeouts == 0
    && stallsOver500Ms == 0
    && pathSearchCorrect
    && rapidReplacementCorrect
    && finalCreateVisible
    && finalDeleteAbsent
    && organizerEntryVisible
    && visualToggleVisible
    && mediaToggleVisible
    && faceToggleVisible
    && findPersonEntryVisible
    && File.Exists(appMetricsPath);
return passed ? 0 : 5;

static async Task SeedAsync(string rootPath)
{
    string seedRoot = Path.Combine(rootPath, "seed");
    for (int bucket = 0; bucket < 20; bucket++)
    {
        Directory.CreateDirectory(Path.Combine(seedRoot, $"bucket-{bucket:D2}"));
    }
    for (int index = 0; index < 1_999; index++)
    {
        string path = Path.Combine(seedRoot, $"bucket-{index % 20:D2}", $"seed-document-{index:D4}.txt");
        await File.WriteAllTextAsync(path, "metadata-only seed");
    }

    string probes = Path.Combine(rootPath, "probes");
    Directory.CreateDirectory(probes);
    for (int index = 0; index < 100; index++)
    {
        await File.WriteAllTextAsync(Path.Combine(probes, $"searchprobe-{index:D4}.txt"), "probe");
    }
    await File.WriteAllTextAsync(Path.Combine(rootPath, "stale-query-result.txt"), "stale");
    await File.WriteAllTextAsync(Path.Combine(rootPath, "final-query-result.txt"), "final");
    for (int index = 0; index < 500; index++)
    {
        await File.WriteAllTextAsync(Path.Combine(rootPath, $"atomic-target-{index:D3}.txt"), "before atomic save");
    }
    string pathProbe = Path.Combine(rootPath, "path-only-segment-07");
    Directory.CreateDirectory(pathProbe);
    await File.WriteAllTextAsync(Path.Combine(pathProbe, "path-result-07.txt"), "path search");
    Directory.CreateDirectory(Path.Combine(rootPath, "bulk"));
    Directory.CreateDirectory(Path.Combine(rootPath, "directory-stress"));
    Directory.CreateDirectory(Path.Combine(rootPath, "moved"));
}

static async Task RunFilesystemOperationsAsync(string rootPath)
{
    string bulk = Path.Combine(rootPath, "bulk");
    for (int index = 0; index < 3_500; index++)
    {
        await File.WriteAllTextAsync(Path.Combine(bulk, $"stress-created-{index:D4}.txt"), "created");
    }
    for (int index = 0; index < 3_500; index++)
    {
        await File.AppendAllTextAsync(Path.Combine(bulk, $"stress-created-{index:D4}.txt"), " updated");
    }
    for (int index = 0; index < 2_500; index++)
    {
        File.Move(
            Path.Combine(bulk, $"stress-created-{index:D4}.txt"),
            Path.Combine(bulk, $"stress-renamed-{index:D4}.txt"));
    }
    for (int index = 0; index < 1_500; index++)
    {
        File.Delete(Path.Combine(bulk, $"stress-renamed-{index:D4}.txt"));
    }
    for (int index = 2_500; index < 3_000; index++)
    {
        File.Delete(Path.Combine(bulk, $"stress-created-{index:D4}.txt"));
    }

    string moved = Path.Combine(rootPath, "moved");
    for (int index = 3_000; index < 3_500; index++)
    {
        File.Move(
            Path.Combine(bulk, $"stress-created-{index:D4}.txt"),
            Path.Combine(moved, $"moved-stress-{index:D4}.txt"));
    }

    for (int index = 0; index < 500; index++)
    {
        string temporary = Path.Combine(rootPath, $"atomic-target-{index:D3}.tmp");
        string target = Path.Combine(rootPath, $"atomic-target-{index:D3}.txt");
        await File.WriteAllTextAsync(temporary, "atomic-save replacement");
        File.Move(temporary, target, overwrite: true);
    }

    string directoryStress = Path.Combine(rootPath, "directory-stress");
    for (int index = 0; index < 300; index++)
    {
        string directory = Path.Combine(directoryStress, $"folder-{index:D3}");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "child.txt"), "child");
    }
    for (int index = 0; index < 300; index++)
    {
        Directory.Move(
            Path.Combine(directoryStress, $"folder-{index:D3}"),
            Path.Combine(directoryStress, $"renamed-folder-{index:D3}"));
    }
    for (int index = 0; index < 300; index++)
    {
        string directory = Path.Combine(directoryStress, $"renamed-folder-{index:D3}");
        File.Delete(Path.Combine(directory, "child.txt"));
        Directory.Delete(directory);
    }
}

static async Task<IntPtr> WaitForMainWindowAsync(Process process, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (process.HasExited)
        {
            throw new InvalidOperationException($"PCSearch exited with code {process.ExitCode} before its window appeared.");
        }
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero)
        {
            return process.MainWindowHandle;
        }
        await Task.Delay(100);
    }
    throw new TimeoutException("The PCSearch main window did not appear.");
}

static async Task WaitForReadyStatusAsync(AutomationElement window, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        AutomationElementCollection texts = window.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        if (texts.Cast<AutomationElement>().Any(element =>
            element.Current.Name.Contains("items indexed", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        await Task.Delay(100);
    }
    throw new TimeoutException("The initial WPF index did not reach Ready state.");
}

static async Task<bool> WaitForElementNameAsync(AutomationElement window, string name, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (ElementNameExists(window, name))
        {
            return true;
        }
        await Task.Delay(10);
    }
    return false;
}

static async Task<bool> WaitForNonZeroResultCountAsync(AutomationElement window, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        AutomationElementCollection texts = window.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        if (texts.Cast<AutomationElement>().Any(element =>
            element.Current.Name.EndsWith(" results", StringComparison.OrdinalIgnoreCase)
            && !element.Current.Name.StartsWith("0 ", StringComparison.Ordinal)))
        {
            return true;
        }
        await Task.Delay(10);
    }
    return false;
}

static bool ElementNameExists(AutomationElement window, string name) =>
    window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is not null;

static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
{
    try
    {
        await process.WaitForExitAsync().WaitAsync(timeout);
        return true;
    }
    catch (TimeoutException)
    {
        return false;
    }
}

static async Task IgnoreCancellationAsync(Task task)
{
    try
    {
        await task;
    }
    catch (OperationCanceledException)
    {
    }
}

static double Percentile(IReadOnlyList<double> sortedValues, double percentile)
{
    if (sortedValues.Count == 0)
    {
        return 0;
    }
    int index = (int)Math.Ceiling(percentile * sortedValues.Count) - 1;
    return sortedValues[Math.Clamp(index, 0, sortedValues.Count - 1)];
}

static long DatabaseAndWalBytes(string dataDirectory)
{
    string databasePath = Path.Combine(dataDirectory, "Data", "pcsearch.db");
    return (File.Exists(databasePath) ? new FileInfo(databasePath).Length : 0)
        + (File.Exists(databasePath + "-wal") ? new FileInfo(databasePath + "-wal").Length : 0)
        + (File.Exists(databasePath + "-shm") ? new FileInfo(databasePath + "-shm").Length : 0);
}

static TimeSpan? TryGetTotalProcessorTime(Process? process)
{
    try
    {
        process?.Refresh();
        return process?.TotalProcessorTime;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return null;
    }
    catch (InvalidOperationException)
    {
        return null;
    }
}

static long? TryGetWorkingSet(Process? process)
{
    try
    {
        process?.Refresh();
        return process?.WorkingSet64;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return null;
    }
    catch (InvalidOperationException)
    {
        return null;
    }
}

static bool TryRequired(IReadOnlyDictionary<string, string?> options, string key, out string value)
{
    if (options.TryGetValue(key, out string? candidate) && !string.IsNullOrWhiteSpace(candidate))
    {
        value = candidate;
        return true;
    }
    value = string.Empty;
    return false;
}

static Dictionary<string, string?> Parse(IReadOnlyList<string> arguments)
{
    var parsed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    for (int index = 0; index < arguments.Count; index++)
    {
        if (!arguments[index].StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }
        string key = arguments[index][2..];
        parsed[key] = index + 1 < arguments.Count && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? arguments[++index]
            : null;
    }
    return parsed;
}

[DllImport("user32.dll", SetLastError = true)]
static extern IntPtr SendMessageTimeout(
    IntPtr windowHandle,
    uint message,
    IntPtr wordParameter,
    IntPtr longParameter,
    SendMessageTimeoutFlags flags,
    uint timeoutMilliseconds,
    out IntPtr result);

[Flags]
enum SendMessageTimeoutFlags : uint
{
    AbortIfHung = 0x0002,
}
