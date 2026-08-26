using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.App.ViewModels;
using PCSearch.App.Localization;
using PCSearch.Content;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Duplicates;
using PCSearch.Face;
using PCSearch.Indexer;
using PCSearch.Infrastructure.Logging;
using PCSearch.Ocr;
using PCSearch.Organizer;
using PCSearch.Media;
using PCSearch.Semantic;
using PCSearch.Windows;
using PCSearch.Windows.Ntfs;
using PCSearch.Visual;
using PCSearch.VectorSearch;

namespace PCSearch.App;

public partial class App : Application, IDisposable
{
    private static readonly JsonSerializerOptions MetricsJsonOptions = new() { WriteIndented = true };
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private IHost? _host;
    private Task? _hostStartupTask;
    private bool _disposed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (AppOptions.TryPurgeUserData(e.Args, out int purgeExitCode))
        {
            Shutdown(purgeExitCode);
            return;
        }

        AppOptions options = AppOptions.Parse(e.Args);
        LocalizationManager.ApplyLanguage(options.UiLanguage);
        ApplyHighContrastResources();
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        if (options.NeedsFirstRun)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var firstRun = new FirstRunWindow(
                options.DefaultBaseDirectory,
                PerformancePolicy.Detect(),
                options.FirstRunSuggestedIndexRoot);
            if (firstRun.ShowDialog() != true || firstRun.Selection is null)
            {
                Shutdown();
                return;
            }

            options = options.CompleteFirstRun(firstRun.Selection);
        }
        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.LogDirectory);
        PerformancePolicy performance = options.RequestedPerformanceProfile is PerformanceProfile requestedProfile
            ? PerformancePolicy.Create(requestedProfile)
            : PerformancePolicy.Detect();
        VectorSearchBackend vectorBackend = AppOptions.ReadVectorBackend(e.Args);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new JsonFileLoggerProvider(Path.Combine(options.LogDirectory, "pcsearch.jsonl")));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(performance);
        builder.Services.AddSingleton<IBackgroundWorkLimiter>(
            new BackgroundWorkLimiter(Math.Clamp(performance.WorkerThreads, 1, 2)));
        builder.Services.AddSingleton<IIndexStore>(services => new SqliteIndexStore(
            Path.Combine(options.DataDirectory, "pcsearch.db"),
            services.GetRequiredService<ILogger<SqliteIndexStore>>()));
        builder.Services.AddSingleton<IFaceIndexStore>(services =>
            new NonOwningFaceIndexStore((IFaceIndexStore)services.GetRequiredService<IIndexStore>()));
        builder.Services.AddSingleton(new ContentIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "ContentWorker", "PCSearch.ContentWorker.exe")));
        builder.Services.AddSingleton<ContentWorkerClient>();
        builder.Services.AddSingleton<ContentIndexingService>();
        builder.Services.AddSingleton<IContentIndexingService>(services => services.GetRequiredService<ContentIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<ContentIndexingService>());
        builder.Services.AddSingleton(new OcrIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "OcrWorker", "PCSearch.OcrWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "OcrWorker", "tessdata")));
        builder.Services.AddSingleton<IOcrSettingsStore>(_ => new JsonOcrSettingsStore(
            Path.Combine(options.DataDirectory, "ocr-settings.json")));
        builder.Services.AddSingleton<OcrWorkerClient>();
        builder.Services.AddSingleton<OcrIndexingService>();
        builder.Services.AddSingleton<IOcrIndexingService>(services => services.GetRequiredService<OcrIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<OcrIndexingService>());
        builder.Services.AddSingleton(new SemanticIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "SemanticWorker", "PCSearch.SemanticWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "SemanticWorker", LocalSemanticCapabilities.ModelFileName),
            Path.Combine(AppContext.BaseDirectory, "SemanticWorker", LocalSemanticCapabilities.TokenizerFileName),
            Path.Combine(options.DataDirectory, "semantic-v1.hnsw"),
            BackgroundRateLimit: performance.SemanticRateLimit,
            WorkerIdleTimeout: performance.ModelIdleTimeout,
            WorkerThreads: performance.WorkerThreads,
            VectorBackend: vectorBackend));
        builder.Services.AddSingleton<SemanticWorkerClient>();
        builder.Services.AddSingleton<SemanticVectorIndex>();
        builder.Services.AddSingleton<SemanticIndexingService>();
        builder.Services.AddSingleton<ISemanticIndexingService>(services => services.GetRequiredService<SemanticIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<SemanticIndexingService>());
        builder.Services.AddSingleton(new VisualIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "VisualWorker", "PCSearch.VisualWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "VisualWorker", LocalVisualCapabilities.TextModelFileName),
            Path.Combine(AppContext.BaseDirectory, "VisualWorker", LocalVisualCapabilities.VisionModelFileName),
            Path.Combine(AppContext.BaseDirectory, "VisualWorker", LocalVisualCapabilities.TokenizerFileName),
            Path.Combine(options.DataDirectory, "visual-v1.hnsw"),
            BackgroundRateLimit: performance.VisualRateLimit,
            WorkerIdleTimeout: performance.ModelIdleTimeout,
            WorkerThreads: performance.WorkerThreads,
            VectorBackend: vectorBackend));
        builder.Services.AddSingleton<IVisualSettingsStore>(_ => new JsonVisualSettingsStore(
            Path.Combine(options.DataDirectory, "visual-settings.json")));
        builder.Services.AddSingleton<VisualWorkerClient>();
        builder.Services.AddSingleton<VisualVectorIndex>();
        builder.Services.AddSingleton<VisualIndexingService>();
        builder.Services.AddSingleton<IVisualIndexingService>(services => services.GetRequiredService<VisualIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<VisualIndexingService>());
        builder.Services.AddSingleton(new FaceIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "FaceWorker", "PCSearch.FaceWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "FaceWorker", LocalFaceCapabilities.DetectorFileName),
            Path.Combine(AppContext.BaseDirectory, "FaceWorker", LocalFaceCapabilities.RecognizerFileName),
            Path.Combine(options.DataDirectory, "face-v1.hnsw"),
            BackgroundRateLimit: performance.VisualRateLimit,
            WorkerIdleTimeout: performance.ModelIdleTimeout,
            WorkerThreads: performance.WorkerThreads,
            VectorBackend: vectorBackend));
        builder.Services.AddSingleton<IFaceSettingsStore>(_ => new JsonFaceSettingsStore(
            Path.Combine(options.DataDirectory, "face-settings.json")));
        builder.Services.AddSingleton<FaceWorkerClient>();
        builder.Services.AddSingleton<FaceVectorIndex>();
        builder.Services.AddSingleton<FaceIndexingService>();
        builder.Services.AddSingleton<IFaceIndexingService>(services => services.GetRequiredService<FaceIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<FaceIndexingService>());
        builder.Services.AddSingleton(new MediaIndexingOptions(
            Path.Combine(AppContext.BaseDirectory, "MediaWorker", "PCSearch.MediaWorker.exe"),
            Path.Combine(AppContext.BaseDirectory, "MediaWorker", LocalMediaCapabilities.ModelFileName),
            BackgroundRateLimit: performance.MediaRateLimit,
            WorkerIdleTimeout: performance.ModelIdleTimeout,
            WorkerThreads: performance.WorkerThreads));
        builder.Services.AddSingleton<IMediaSettingsStore>(_ => new JsonMediaSettingsStore(
            Path.Combine(options.DataDirectory, "media-settings.json")));
        builder.Services.AddSingleton<MediaWorkerClient>();
        builder.Services.AddSingleton<MediaIndexingService>();
        builder.Services.AddSingleton<IMediaIndexingService>(services => services.GetRequiredService<MediaIndexingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<MediaIndexingService>());
        builder.Services.AddSingleton(new DuplicateHashingOptions(
            Path.Combine(AppContext.BaseDirectory, "DuplicateWorker", "PCSearch.DuplicateWorker.exe")));
        builder.Services.AddSingleton<DuplicateHashWorkerClient>();
        builder.Services.AddSingleton<DuplicateHashingService>();
        builder.Services.AddSingleton<IDuplicateHashingService>(services => services.GetRequiredService<DuplicateHashingService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<DuplicateHashingService>());
        builder.Services.AddSingleton<OrganizerSafetyPolicy>();
        builder.Services.AddSingleton<OrganizerAnalyzer>();
        builder.Services.AddSingleton<IOrganizerIdentityService, DuplicateWorkerOrganizerIdentityService>();
        builder.Services.AddSingleton<OrganizerService>();
        builder.Services.AddSingleton<IOrganizerService>(services => services.GetRequiredService<OrganizerService>());
        builder.Services.AddSingleton<OrganizerWindowFactory>();
        builder.Services.AddSingleton<IIndexExclusionPolicy>(new IndexExclusionPolicy(
        [
            options.DataDirectory,
            options.LogDirectory,
            AppContext.BaseDirectory,
        ]));
        builder.Services.AddSingleton<IFileIdentityProvider, WindowsFileIdentityProvider>();
        builder.Services.AddSingleton<IVolumeDiscoveryService, WindowsVolumeDiscoveryService>();
        builder.Services.AddSingleton<IChangeJournalReader, JournalPipeClient>();
        builder.Services.AddSingleton<IFileScanner, FileSystemScanner>();
        builder.Services.AddSingleton<IncrementalSynchronizationEngine>();
        builder.Services.AddSingleton<FileChangeMonitor>(services => new FileChangeMonitor(
            services.GetRequiredService<IIndexStore>(),
            services.GetRequiredService<IFileScanner>(),
            services.GetRequiredService<ILogger<FileChangeMonitor>>(),
            enablePerformanceMetrics: !string.IsNullOrWhiteSpace(options.MetricsPath)));
        builder.Services.AddSingleton<IFileChangeMonitor>(services => services.GetRequiredService<FileChangeMonitor>());
        builder.Services.AddSingleton<IFileChangeMonitorFactory, FileChangeMonitorFactory>();
        builder.Services.AddSingleton<IIndexCoordinator, IndexCoordinator>();
        builder.Services.AddSingleton<IFolderPicker, WindowsFolderPicker>();
        builder.Services.AddSingleton<IFileLauncher, WindowsFileLauncher>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<MainWindow>();

        _host = builder.Build();
        MainViewModel viewModel = _host.Services.GetRequiredService<MainViewModel>();
        MainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow.Show();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _hostStartupTask = StartHostWhenStorageIsReadyAsync(viewModel, _host, _lifetimeCancellation.Token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _lifetimeCancellation.Cancel();
        if (_host is not null)
        {
            _hostStartupTask?.GetAwaiter().GetResult();
            AppOptions options = _host.Services.GetRequiredService<AppOptions>();
            FileChangeMonitor monitor = _host.Services.GetRequiredService<FileChangeMonitor>();
            _host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(options.MetricsPath))
            {
                string metricsPath = Path.GetFullPath(options.MetricsPath);
                Directory.CreateDirectory(Path.GetDirectoryName(metricsPath)!);
                using Process process = Process.GetCurrentProcess();
                var metrics = new
                {
                    processId = process.Id,
                    totalProcessorMilliseconds = process.TotalProcessorTime.TotalMilliseconds,
                    peakWorkingSetBytes = process.PeakWorkingSet64,
                    handleCount = process.HandleCount,
                    threadCount = process.Threads.Count,
                    performanceProfile = _host.Services.GetRequiredService<PerformancePolicy>(),
                    fileChanges = monitor.GetMetrics(),
                };
                File.WriteAllText(metricsPath, JsonSerializer.Serialize(metrics, MetricsJsonOptions));
            }

            if (_host is IAsyncDisposable asyncDisposable)
            {
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            else
            {
                _host.Dispose();
            }
        }

        Dispose();

        base.OnExit(e);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Dispose();
        GC.SuppressFinalize(this);
    }

    private static async Task StartHostWhenStorageIsReadyAsync(
        MainViewModel viewModel,
        IHost host,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await viewModel.StorageReady.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            host.Services.GetRequiredService<ILogger<App>>()
                .LogError(exception, "PCSearch background services could not start after storage initialization");
        }
    }

    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            ApplyHighContrastResources();
        }
    }

    private void ApplyHighContrastResources()
    {
        if (!SystemParameters.HighContrast)
        {
            Resources["CanvasBrush"] = new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xF7));
            Resources["SurfaceBrush"] = Brushes.White;
            Resources["InkBrush"] = new SolidColorBrush(Color.FromRgb(0x17, 0x21, 0x2B));
            Resources["MutedBrush"] = new SolidColorBrush(Color.FromRgb(0x5E, 0x6B, 0x78));
            Resources["PlaceholderBrush"] = new SolidColorBrush(Color.FromRgb(0x66, 0x74, 0x83));
            Resources["LineBrush"] = new SolidColorBrush(Color.FromRgb(0xD9, 0xE0, 0xE7));
            Resources["AccentBrush"] = new SolidColorBrush(Color.FromRgb(0x2F, 0x6F, 0xED));
            Resources["AccentHoverBrush"] = new SolidColorBrush(Color.FromRgb(0x24, 0x5C, 0xC6));
            Resources["PrimaryTextBrush"] = Brushes.White;
            Resources["AccentSoftBrush"] = new SolidColorBrush(Color.FromRgb(0xEA, 0xF0, 0xFF));
            Resources["AccentMutedBrush"] = new SolidColorBrush(Color.FromRgb(0x40, 0x5A, 0x7A));
            Resources["SelectionTextBrush"] = new SolidColorBrush(Color.FromRgb(0x17, 0x21, 0x2B));
            Resources["HoverBrush"] = new SolidColorBrush(Color.FromRgb(0xF2, 0xF5, 0xF9));
            Resources["HoverBorderBrush"] = new SolidColorBrush(Color.FromRgb(0xB9, 0xC4, 0xCF));
            Resources["FileBadgeBrush"] = new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xF6));
            Resources["StatusReadyBrush"] = new SolidColorBrush(Color.FromRgb(0x2B, 0x8A, 0x5A));
            Resources["StatusBusyBrush"] = new SolidColorBrush(Color.FromRgb(0x2F, 0x6F, 0xED));
            Resources["StatusErrorBrush"] = new SolidColorBrush(Color.FromRgb(0xC2, 0x3B, 0x3B));
            Resources["StatusIdleBrush"] = new SolidColorBrush(Color.FromRgb(0x7A, 0x87, 0x94));
            return;
        }

        Resources["CanvasBrush"] = SystemColors.WindowBrush;
        Resources["SurfaceBrush"] = SystemColors.WindowBrush;
        Resources["InkBrush"] = SystemColors.WindowTextBrush;
        Resources["MutedBrush"] = SystemColors.WindowTextBrush;
        Resources["PlaceholderBrush"] = SystemColors.GrayTextBrush;
        Resources["LineBrush"] = SystemColors.WindowTextBrush;
        Resources["AccentBrush"] = SystemColors.HighlightBrush;
        Resources["AccentHoverBrush"] = SystemColors.HotTrackBrush;
        Resources["PrimaryTextBrush"] = SystemColors.HighlightTextBrush;
        Resources["AccentSoftBrush"] = SystemColors.ControlBrush;
        Resources["AccentMutedBrush"] = SystemColors.ControlTextBrush;
        Resources["SelectionTextBrush"] = SystemColors.ControlTextBrush;
        Resources["HoverBrush"] = SystemColors.ControlBrush;
        Resources["HoverBorderBrush"] = SystemColors.HighlightBrush;
        Resources["FileBadgeBrush"] = SystemColors.ControlBrush;
        Resources["StatusReadyBrush"] = SystemColors.HighlightBrush;
        Resources["StatusBusyBrush"] = SystemColors.HighlightBrush;
        Resources["StatusErrorBrush"] = SystemColors.HotTrackBrush;
        Resources["StatusIdleBrush"] = SystemColors.GrayTextBrush;
    }
}

public sealed record AppOptions(
    string DataDirectory,
    string LogDirectory,
    string? InitialIndexRoot,
    string? MetricsPath,
    PerformanceProfile? RequestedPerformanceProfile,
    bool NeedsFirstRun,
    string DefaultBaseDirectory,
    string BootstrapPath,
    string? FirstRunSuggestedIndexRoot,
    IReadOnlyList<string>? InitialIndexRoots = null,
    string UiLanguage = "en")
{
    private static readonly JsonSerializerOptions BootstrapJsonOptions = new() { WriteIndented = true };

    public static bool TryPurgeUserData(IReadOnlyList<string> arguments, out int exitCode)
    {
        exitCode = 0;
        if (!arguments.Any(argument => string.Equals(argument, "--purge-user-data", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string defaultBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCSearch");
        string bootstrapPath = ReadArgument(arguments, "--bootstrap-path") is string requestedBootstrap
            ? Path.GetFullPath(requestedBootstrap)
            : Path.Combine(defaultBase, "bootstrap-settings.json");
        string dataBase = defaultBase;
        try
        {
            if (File.Exists(bootstrapPath))
            {
                FirstRunBootstrap? bootstrap = JsonSerializer.Deserialize<FirstRunBootstrap>(File.ReadAllText(bootstrapPath));
                if (bootstrap is not null)
                {
                    dataBase = Path.GetFullPath(bootstrap.BaseDirectory);
                }
            }

            if (!IsSafePurgeDirectory(dataBase))
            {
                exitCode = 2;
                return true;
            }

            if (Directory.Exists(dataBase))
            {
                var directory = new DirectoryInfo(dataBase);
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    exitCode = 3;
                    return true;
                }
                Directory.Delete(dataBase, true);
            }

            if (File.Exists(bootstrapPath))
            {
                File.Delete(bootstrapPath);
            }
            string? bootstrapDirectory = Path.GetDirectoryName(bootstrapPath);
            if (!string.IsNullOrWhiteSpace(bootstrapDirectory)
                && Directory.Exists(bootstrapDirectory)
                && !Directory.EnumerateFileSystemEntries(bootstrapDirectory).Any()
                && IsSafePurgeDirectory(bootstrapDirectory))
            {
                Directory.Delete(bootstrapDirectory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            exitCode = 4;
        }
        return true;
    }

    public static AppOptions Parse(IReadOnlyList<string> arguments)
    {
        string defaultBaseDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCSearch");
        string bootstrapPath = Path.Combine(defaultBaseDirectory, "bootstrap-settings.json");
        bool forceFirstRun = false;
        string? suggestedIndexRoot = null;
        string? requestedLanguage = null;
        for (int index = 0; index < arguments.Count; index++)
        {
            if (string.Equals(arguments[index], "--first-run-base", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                defaultBaseDirectory = Path.GetFullPath(arguments[++index]);
                bootstrapPath = Path.Combine(defaultBaseDirectory, "bootstrap-settings.json");
            }
            else if (string.Equals(arguments[index], "--bootstrap-path", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                bootstrapPath = Path.GetFullPath(arguments[++index]);
            }
            else if (string.Equals(arguments[index], "--first-run-root", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                suggestedIndexRoot = Path.GetFullPath(arguments[++index]);
            }
            else if (string.Equals(arguments[index], "--force-first-run", StringComparison.OrdinalIgnoreCase))
            {
                forceFirstRun = true;
            }
            else if (string.Equals(arguments[index], "--ui-language", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                requestedLanguage = LocalizationManager.NormalizeLanguage(arguments[++index]);
            }
        }

        string baseDirectory = defaultBaseDirectory;
        string? indexRoot = null;
        IReadOnlyList<string>? indexRoots = null;
        string? metricsPath = null;
        PerformanceProfile? profile = null;
        string language = requestedLanguage ?? LocalizationManager.NormalizeLanguage(CultureInfo.CurrentUICulture.Name);
        bool explicitDataDirectory = false;
        bool explicitIndexRoot = false;
        for (int index = 0; index < arguments.Count; index++)
        {
            if (string.Equals(arguments[index], "--data-dir", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                baseDirectory = Path.GetFullPath(arguments[++index]);
                explicitDataDirectory = true;
            }
            else if (string.Equals(arguments[index], "--index-root", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                indexRoot = Path.GetFullPath(arguments[++index]);
                explicitIndexRoot = true;
            }
            else if (string.Equals(arguments[index], "--metrics-path", StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                metricsPath = Path.GetFullPath(arguments[++index]);
            }
        }

        FirstRunBootstrap? bootstrap = null;
        if (!forceFirstRun && !explicitDataDirectory && File.Exists(bootstrapPath))
        {
            try
            {
                bootstrap = JsonSerializer.Deserialize<FirstRunBootstrap>(File.ReadAllText(bootstrapPath));
                if (bootstrap is not null && Path.IsPathFullyQualified(bootstrap.BaseDirectory))
                {
                    baseDirectory = Path.GetFullPath(bootstrap.BaseDirectory);
                    profile = bootstrap.Profile;
                    if (requestedLanguage is null)
                    {
                        language = LocalizationManager.NormalizeLanguage(bootstrap.Language);
                    }
                    if (!explicitIndexRoot && !File.Exists(Path.Combine(baseDirectory, "Data", "pcsearch.db"))
                        && Directory.Exists(bootstrap.InitialIndexRoot))
                    {
                        indexRoot = Path.GetFullPath(bootstrap.InitialIndexRoot);
                        indexRoots = (bootstrap.InitialIndexRoots ?? [bootstrap.InitialIndexRoot])
                            .Where(Directory.Exists)
                            .Select(Path.GetFullPath)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                bootstrap = null;
                baseDirectory = defaultBaseDirectory;
                profile = null;
                language = LocalizationManager.NormalizeLanguage(CultureInfo.CurrentUICulture.Name);
            }
        }

        bool hasExistingDefaultIndex = File.Exists(Path.Combine(defaultBaseDirectory, "Data", "pcsearch.db"));
        bool needsFirstRun = forceFirstRun
            || (!explicitDataDirectory && !explicitIndexRoot && bootstrap is null && !hasExistingDefaultIndex);
        return new AppOptions(Path.Combine(baseDirectory, "Data"), Path.Combine(baseDirectory, "Logs"), indexRoot,
            metricsPath, profile, needsFirstRun, defaultBaseDirectory, bootstrapPath, suggestedIndexRoot, indexRoots, language);
    }

    public static VectorSearchBackend ReadVectorBackend(IReadOnlyList<string> arguments)
    {
        string? requested = ReadArgument(arguments, "--vector-backend");
        return string.Equals(requested, "zvec", StringComparison.OrdinalIgnoreCase)
            ? VectorSearchBackend.Zvec
            : VectorSearchBackend.ExistingHnsw;
    }

    public AppOptions CompleteFirstRun(FirstRunSelection selection)
    {
        string baseDirectory = Path.GetFullPath(selection.BaseDirectory);
        string indexRoot = Path.GetFullPath(selection.IndexRoot);
        string[] indexRoots = selection.IndexRoots.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(BootstrapPath)!);
        var bootstrap = new FirstRunBootstrap(baseDirectory, indexRoot, selection.Profile, indexRoots, selection.Language);
        string temporaryPath = BootstrapPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(bootstrap, BootstrapJsonOptions));
        File.Move(temporaryPath, BootstrapPath, true);
        return this with
        {
            DataDirectory = Path.Combine(baseDirectory, "Data"),
            LogDirectory = Path.Combine(baseDirectory, "Logs"),
            InitialIndexRoot = indexRoot,
            InitialIndexRoots = indexRoots,
            RequestedPerformanceProfile = selection.Profile,
            NeedsFirstRun = false,
            UiLanguage = selection.Language,
        };
    }

    public void SaveLanguage(string language)
    {
        string normalized = LocalizationManager.NormalizeLanguage(language);
        string baseDirectory = Path.GetDirectoryName(DataDirectory) ?? DefaultBaseDirectory;
        FirstRunBootstrap bootstrap = new(
            baseDirectory,
            InitialIndexRoot ?? string.Empty,
            RequestedPerformanceProfile ?? PerformanceProfile.Balanced,
            InitialIndexRoots,
            normalized);
        if (File.Exists(BootstrapPath))
        {
            try
            {
                bootstrap = JsonSerializer.Deserialize<FirstRunBootstrap>(File.ReadAllText(BootstrapPath)) is FirstRunBootstrap existing
                    ? existing with { Language = normalized }
                    : bootstrap;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(BootstrapPath)!);
        string temporaryPath = BootstrapPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(bootstrap, BootstrapJsonOptions));
        File.Move(temporaryPath, BootstrapPath, true);
    }

    private static string? ReadArgument(IReadOnlyList<string> arguments, string name)
    {
        for (int index = 0; index + 1 < arguments.Count; index++)
        {
            if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return arguments[index + 1];
            }
        }
        return null;
    }

    private static bool IsSafePurgeDirectory(string path)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string? root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrWhiteSpace(root)
            && !string.Equals(fullPath, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(fullPath), "PCSearch", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record FirstRunBootstrap(
        string BaseDirectory,
        string InitialIndexRoot,
        PerformanceProfile Profile,
        IReadOnlyList<string>? InitialIndexRoots = null,
        string? Language = null);
}
