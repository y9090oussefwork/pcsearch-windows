using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;

Dictionary<string, string?> options = Parse(args);
if (!Required(options, "app", out string appPath)
    || !Required(options, "root", out string rootPath)
    || !Required(options, "base", out string baseDirectory)
    || !Required(options, "output", out string outputPath))
{
    Console.Error.WriteLine("Usage: PCSearch.FirstRunHarness --app <exe> --root <folder> --base <folder> --output <json>");
    return 2;
}

appPath = Path.GetFullPath(appPath);
rootPath = Path.GetFullPath(rootPath);
baseDirectory = Path.Combine(Path.GetFullPath(baseDirectory), "PCSearch");
outputPath = Path.GetFullPath(outputPath);
string bootstrapPath = Path.Combine(baseDirectory, "bootstrap-settings.json");
string databasePath = Path.Combine(baseDirectory, "Data", "pcsearch.db");
string language = options.TryGetValue("language", out string? requestedLanguage)
    && string.Equals(requestedLanguage, "ar", StringComparison.OrdinalIgnoreCase)
    ? "ar"
    : "en";
bool arabic = language == "ar";
Directory.CreateDirectory(rootPath);
Directory.CreateDirectory(baseDirectory);
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
string fixtureName = "first-run-اختبار-📁.txt";
await File.WriteAllTextAsync(Path.Combine(rootPath, fixtureName), "PCSearch first-run offline fixture");

bool onboardingShown = false;
bool progressiveResultVisible = false;
bool bootstrapWritten = false;
bool databaseWritten = false;
bool secondLaunchSkippedOnboarding = false;
bool preservedResultVisible = false;
bool indexManagementShown = false;
bool indexedLocationVisible = false;
bool firstGracefulExit = false;
bool secondGracefulExit = false;
bool explicitRemoveDataPassed = false;
string? selectedProfile = null;
string? failure = null;
var launchedProcessIds = new HashSet<int>();

try
{
    using (Process first = Start(appPath,
        "--first-run-base", baseDirectory,
        "--bootstrap-path", bootstrapPath,
        "--first-run-root", rootPath,
        "--ui-language", language,
        "--force-first-run"))
    {
        launchedProcessIds.Add(first.Id);
        IntPtr onboardingHandle = await WaitForWindowAsync(first, arabic ? "إعداد PCSearch" : "Set up PCSearch", TimeSpan.FromSeconds(30));
        onboardingShown = true;
        AutomationElement onboarding = AutomationElement.FromHandle(onboardingHandle);
        AutomationElement startButton = onboarding.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, arabic ? "حفظ الإعدادات وبدء PCSearch" : "Save settings and start PCSearch"))
            ?? throw new InvalidOperationException("The first-run Start button was not exposed to UI Automation.");
        ((InvokePattern)startButton.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        AutomationElement main = await WaitForMainSearchWindowAsync(first, arabic, TimeSpan.FromSeconds(45));
        progressiveResultVisible = await SearchAndWaitAsync(main, arabic, "first-run-اختبار", fixtureName, TimeSpan.FromSeconds(20));
        firstGracefulExit = first.CloseMainWindow() && await WaitForExitAsync(first, TimeSpan.FromSeconds(20));
    }

    bootstrapWritten = File.Exists(bootstrapPath);
    databaseWritten = File.Exists(databasePath);
    if (bootstrapWritten)
    {
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(bootstrapPath));
        selectedProfile = document.RootElement.GetProperty("Profile").ToString();
    }

    using (Process second = Start(appPath, "--bootstrap-path", bootstrapPath))
    {
        launchedProcessIds.Add(second.Id);
        AutomationElement main = await WaitForMainSearchWindowAsync(second, arabic, TimeSpan.FromSeconds(30));
        second.Refresh();
        string onboardingTitle = arabic ? "إعداد PCSearch" : "Set up PCSearch";
        secondLaunchSkippedOnboarding = !string.Equals(second.MainWindowTitle, onboardingTitle, StringComparison.Ordinal);
        preservedResultVisible = await SearchAndWaitAsync(main, arabic, "first-run-اختبار", fixtureName, TimeSpan.FromSeconds(15));
        (indexManagementShown, indexedLocationVisible) = await VerifyIndexManagementAsync(
            second,
            main,
            arabic,
            rootPath,
            TimeSpan.FromSeconds(15));
        await Task.Delay(200);
        second.Refresh();
        bool closeRequested = second.CloseMainWindow() || CloseAutomationWindow(main);
        secondGracefulExit = closeRequested && await WaitForExitAsync(second, TimeSpan.FromSeconds(20));
    }

    using (Process purge = Start(appPath, "--purge-user-data", "--bootstrap-path", bootstrapPath))
    {
        launchedProcessIds.Add(purge.Id);
        await purge.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        explicitRemoveDataPassed = purge.ExitCode == 0 && !Directory.Exists(baseDirectory);
    }
}
catch (Exception exception)
{
    failure = exception.ToString();
    foreach (int processId in launchedProcessIds)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }
}

bool passed = failure is null && onboardingShown && progressiveResultVisible && bootstrapWritten && databaseWritten
    && secondLaunchSkippedOnboarding && preservedResultVisible && indexManagementShown && indexedLocationVisible
    && firstGracefulExit && secondGracefulExit
    && explicitRemoveDataPassed;
var report = new
{
    passed,
    onboardingShown,
    progressiveResultVisible,
    bootstrapWritten,
    databaseWritten,
    selectedProfile,
    language,
    secondLaunchSkippedOnboarding,
    preservedResultVisible,
    indexManagementShown,
    indexedLocationVisible,
    firstGracefulExit,
    secondGracefulExit,
    explicitRemoveDataPassed,
    failure,
};
await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));
return passed ? 0 : 5;

static Process Start(string appPath, params string[] arguments)
{
    var start = new ProcessStartInfo(appPath) { UseShellExecute = false };
    start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    return Process.Start(start) ?? throw new InvalidOperationException("PCSearch could not be launched.");
}

static async Task<IntPtr> WaitForWindowAsync(Process process, string title, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (process.HasExited) throw new InvalidOperationException($"PCSearch exited with code {process.ExitCode}.");
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero && string.Equals(process.MainWindowTitle, title, StringComparison.Ordinal))
            return process.MainWindowHandle;
        await Task.Delay(100);
    }
    throw new TimeoutException($"The expected window '{title}' did not appear.");
}

static async Task<AutomationElement> WaitForMainSearchWindowAsync(Process process, bool arabic, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (process.HasExited) throw new InvalidOperationException($"PCSearch exited with code {process.ExitCode}.");
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero)
        {
            AutomationElement window = AutomationElement.FromHandle(process.MainWindowHandle);
            AutomationElement? search = FindSearchBox(window, arabic);
            if (search is not null && search.Current.IsEnabled) return window;
        }
        await Task.Delay(100);
    }
    throw new TimeoutException("The main PCSearch window did not appear after setup.");
}

static async Task<bool> SearchAndWaitAsync(AutomationElement window, bool arabic, string query, string expectedName, TimeSpan timeout)
{
    AutomationElement search = FindSearchBox(window, arabic)
        ?? throw new InvalidOperationException("The PCSearch search box was not found.");
    ((ValuePattern)search.GetCurrentPattern(ValuePattern.Pattern)).SetValue(query);
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, expectedName)) is not null) return true;
        await Task.Delay(100);
    }
    return false;
}

static AutomationElement? FindSearchBox(AutomationElement window, bool arabic) => window.FindFirst(
    TreeScope.Descendants,
    new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.NameProperty, arabic
            ? "ابحث في أسماء الملفات والمسارات والنصوص والأفكار المرتبطة ومحتوى الصور وتفريغ الصوت والفيديو"
            : "Search file names, paths, document text, related ideas, what appears in images, or audio and video transcripts")));

static async Task<(bool Shown, bool RootVisible)> VerifyIndexManagementAsync(
    Process process,
    AutomationElement mainWindow,
    bool arabic,
    string expectedRoot,
    TimeSpan timeout)
{
    string manageName = arabic ? "إدارة الفهرسة" : "Manage index";
    AutomationElement manage = mainWindow.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, manageName)))
        ?? throw new InvalidOperationException("The Manage index button was not exposed to UI Automation.");
    ((InvokePattern)manage.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    string title = arabic ? "مواقع الفهرسة · PCSearch" : "Index locations · PCSearch";
    AutomationElement window = await WaitForAutomationWindowAsync(process.Id, title, timeout);
    string listName = arabic ? "المواقع المضمنة في فهرس البحث" : "Locations included in the search index";
    bool listVisible = window.FindFirst(
        TreeScope.Descendants,
        new PropertyCondition(AutomationElement.NameProperty, listName)) is not null;
    bool rootVisible = window.FindFirst(
        TreeScope.Descendants,
        new PropertyCondition(AutomationElement.NameProperty, Path.GetFullPath(expectedRoot))) is not null;

    string closeName = arabic ? "إلغاء" : "Cancel";
    AutomationElement close = window.FindFirst(
        TreeScope.Descendants,
        new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, closeName)))
        ?? throw new InvalidOperationException("The index-management close button was not exposed to UI Automation.");
    ((InvokePattern)close.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    var closing = Stopwatch.StartNew();
    while (closing.Elapsed < TimeSpan.FromSeconds(5) && !mainWindow.Current.IsEnabled)
    {
        await Task.Delay(50);
    }
    return (listVisible, rootVisible);
}

static async Task<AutomationElement> WaitForAutomationWindowAsync(int processId, string title, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    Condition condition = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
        new PropertyCondition(AutomationElement.ProcessIdProperty, processId),
        new PropertyCondition(AutomationElement.NameProperty, title));
    while (stopwatch.Elapsed < timeout)
    {
        AutomationElement? window = AutomationElement.RootElement.FindFirst(TreeScope.Descendants, condition);
        if (window is not null)
        {
            return window;
        }

        await Task.Delay(100);
    }

    AutomationElementCollection processWindows = AutomationElement.RootElement.FindAll(
        TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
    string visibleTitles = string.Join(", ", processWindows.Cast<AutomationElement>()
        .Select(static window => window.Current.Name)
        .Where(static name => !string.IsNullOrWhiteSpace(name)));
    throw new TimeoutException(
        $"The expected automation window '{title}' did not appear. Process windows: {visibleTitles}");
}

static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
{
    try { await process.WaitForExitAsync().WaitAsync(timeout); return true; }
    catch (TimeoutException) { return false; }
}

static bool CloseAutomationWindow(AutomationElement window)
{
    if (!window.TryGetCurrentPattern(WindowPattern.Pattern, out object? pattern))
    {
        return false;
    }

    ((WindowPattern)pattern).Close();
    return true;
}

static Dictionary<string, string?> Parse(string[] values)
{
    var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    for (int index = 0; index < values.Length; index++)
    {
        if (!values[index].StartsWith("--", StringComparison.Ordinal)) continue;
        string key = values[index][2..];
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
