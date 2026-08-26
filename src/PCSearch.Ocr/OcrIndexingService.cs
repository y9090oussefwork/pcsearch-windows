using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Ocr;

public sealed record OcrIndexingOptions(
    string WorkerExecutablePath,
    string TessdataPath,
    long MaximumFileBytes = 64L * 1024 * 1024,
    int MaximumExtractedCharacters = 2_000_000,
    int MaximumPdfPages = 20,
    int PdfDpi = 220,
    TimeSpan? ExtractionTimeout = null,
    TimeSpan? RateLimitDelay = null,
    string? WorkerHostPath = null)
{
    public TimeSpan EffectiveTimeout => ExtractionTimeout ?? TimeSpan.FromSeconds(60);
    public TimeSpan EffectiveRateLimitDelay => RateLimitDelay ?? TimeSpan.FromMilliseconds(250);
}

public interface IOcrIndexingService
{
    event EventHandler? OcrChanged;
    event EventHandler<OcrQueueStatus>? StatusChanged;
    bool IsEnabled { get; }
    OcrQueueStatus Status { get; }
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    void DeferForInteractiveSearch();
}

public sealed class OcrIndexingService : BackgroundService, IOcrIndexingService
{
    private readonly IIndexStore _store;
    private readonly OcrWorkerClient _client;
    private readonly IOcrSettingsStore _settingsStore;
    private readonly OcrIndexingOptions _options;
    private readonly ILogger<OcrIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private volatile bool _enabled = true;
    private OcrQueueStatus _status = new(OcrQueueState.Idle);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private CancellationTokenSource? _activeRequestCancellation;

    public OcrIndexingService(
        IIndexStore store,
        OcrWorkerClient client,
        IOcrSettingsStore settingsStore,
        OcrIndexingOptions options,
        ILogger<OcrIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    {
        _store = store;
        _client = client;
        _settingsStore = settingsStore;
        _options = options;
        _logger = logger;
        _workLimiter = workLimiter;
    }

    public event EventHandler? OcrChanged;
    public event EventHandler<OcrQueueStatus>? StatusChanged;

    public bool IsEnabled => _enabled;
    public OcrQueueStatus Status => _status;

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _enabled = enabled;
        await _settingsStore.SaveAsync(new OcrSettings(enabled), cancellationToken).ConfigureAwait(false);
        UpdateStatus(enabled ? OcrQueueState.Idle : OcrQueueState.Disabled);
        if (!enabled)
        {
            Volatile.Read(ref _activeRequestCancellation)?.Cancel();
            _client.CancelActiveRequest();
        }
    }

    public void DeferForInteractiveSearch() =>
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OcrSettings settings = await _settingsStore.LoadAsync(stoppingToken).ConfigureAwait(false);
        _enabled = settings.Enabled;
        UpdateStatus(_enabled ? OcrQueueState.Idle : OcrQueueState.Disabled);
        await Task.Delay(TimeSpan.FromMilliseconds(750), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_enabled)
                {
                    UpdateStatus(OcrQueueState.Disabled);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                long remainingTicks = Interlocked.Read(ref _resumeAfterUtcTicks) - DateTime.UtcNow.Ticks;
                if (remainingTicks > 0)
                {
                    UpdateStatus(OcrQueueState.Paused);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(new TimeSpan(remainingTicks).TotalMilliseconds, 250)), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<OcrIndexCandidate> candidates = await _store.GetPendingOcrAsync(
                    LocalOcrCapabilities.Extensions,
                    LocalOcrCapabilities.Version,
                    limit: 1,
                    stoppingToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    UpdateStatus(OcrQueueState.Idle);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                OcrIndexCandidate candidate = candidates[0];
                if (!candidate.RequiresExtraction)
                {
                    await _store.MarkOcrCurrentAsync(candidate, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                UpdateStatus(OcrQueueState.Processing, Path.GetFileName(candidate.FullPath));
                using var activeRequest = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                Interlocked.Exchange(ref _activeRequestCancellation, activeRequest);
                try
                {
                    await ProcessAsync(candidate, activeRequest.Token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.CompareExchange(ref _activeRequestCancellation, null, activeRequest);
                }

                Interlocked.Increment(ref _completed);
                OcrChanged?.Invoke(this, EventArgs.Empty);
                await Task.Delay(_options.EffectiveRateLimitDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (!_enabled)
            {
                UpdateStatus(OcrQueueState.Disabled);
            }
            catch (Exception exception)
            {
                if (exception.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug(exception, "The OCR queue is waiting for database initialization.");
                }
                else
                {
                    _logger.LogWarning(exception, "The OCR queue pass failed and will be retried.");
                }

                UpdateStatus(OcrQueueState.Idle, lastErrorCode: "queue_error");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }

        try
        {
            await _store.CleanupOrphanedOcrAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "OCR orphan cleanup was deferred.");
        }
    }

    private async Task ProcessAsync(OcrIndexCandidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.Size < 0 || candidate.Size > _options.MaximumFileBytes)
        {
            await _store.RecordOcrResultAsync(candidate, LocalOcrCapabilities.Version, 3, "file_too_large", cancellationToken).ConfigureAwait(false);
            return;
        }

        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        OcrWorkerResponse response = await _client.ExtractAsync(candidate.FullPath, cancellationToken).ConfigureAwait(false);
        if (response.Success)
        {
            await _store.StoreExtractedOcrAsync(
                new ExtractedOcrContent(
                    candidate.ContentKey,
                    candidate.Size,
                    candidate.ModifiedUtc,
                    response.OcrVersion,
                    response.Text ?? string.Empty,
                    response.PagesProcessed),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await _store.RecordOcrResultAsync(
            candidate,
            response.OcrVersion,
            response.Skipped ? 3 : 2,
            response.ErrorCode ?? "ocr_failed",
            cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("OCR skipped {Path} with {ErrorCode}", candidate.FullPath, response.ErrorCode);
    }

    private void UpdateStatus(OcrQueueState state, string? fileName = null, string? lastErrorCode = null)
    {
        var next = new OcrQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status)
        {
            return;
        }

        _status = next;
        StatusChanged?.Invoke(this, next);
    }
}

public sealed class OcrWorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly OcrIndexingOptions _options;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _processGate = new();
    private Process? _worker;
    private Task<string>? _standardError;

    public OcrWorkerClient(OcrIndexingOptions options)
    {
        _options = options;
    }

    public async Task<OcrWorkerResponse> ExtractAsync(string path, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            return Failure("system_account_forbidden", "OCR workers never run as LocalSystem.");
        }

        string executablePath = Path.GetFullPath(_options.WorkerExecutablePath);
        string tessdataPath = Path.GetFullPath(_options.TessdataPath);
        if (!File.Exists(executablePath))
        {
            return Failure("worker_missing", "The local OCR worker is unavailable.");
        }

        if (!File.Exists(Path.Combine(tessdataPath, "ara.traineddata"))
            || !File.Exists(Path.Combine(tessdataPath, "eng.traineddata")))
        {
            return Failure("models_missing", "The bundled Arabic and English OCR models are unavailable.");
        }

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureWorker(executablePath, tessdataPath);
            string request = JsonSerializer.Serialize(new OcrWorkerRequest(Path.GetFullPath(path)), JsonOptions);
            await _worker!.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(_options.EffectiveTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            string? output;
            try
            {
                output = await _worker.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                StopWorker();
                return Failure("timeout", "OCR exceeded its time limit.");
            }
            catch (OperationCanceledException)
            {
                StopWorker();
                throw;
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                string? error = _standardError?.IsCompletedSuccessfully == true ? await _standardError.ConfigureAwait(false) : null;
                StopWorker();
                return Failure("worker_failed", LimitMessage(error ?? string.Empty));
            }

            try
            {
                return JsonSerializer.Deserialize<OcrWorkerResponse>(output, JsonOptions)
                    ?? Failure("invalid_worker_response", null);
            }
            catch (JsonException)
            {
                StopWorker();
                return Failure("invalid_worker_response", null);
            }
        }
        catch (IOException)
        {
            StopWorker();
            return Failure("worker_failed", "The local OCR worker disconnected.");
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public void CancelActiveRequest() => StopWorker();

    public ValueTask DisposeAsync()
    {
        StopWorker();
        _requestGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private void EnsureWorker(string executablePath, string tessdataPath)
    {
        lock (_processGate)
        {
            if (_worker is { HasExited: false })
            {
                return;
            }

            StopWorkerCore();
            string? hostPath = string.IsNullOrWhiteSpace(_options.WorkerHostPath)
                ? null
                : Path.GetFullPath(_options.WorkerHostPath);
            if (hostPath is not null && !File.Exists(hostPath))
            {
                throw new FileNotFoundException("The configured OCR worker host is unavailable.", hostPath);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = hostPath ?? executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            };
            startInfo.Environment["OMP_THREAD_LIMIT"] = "1";
            startInfo.Environment["OMP_NUM_THREADS"] = "1";
            if (hostPath is not null)
            {
                startInfo.ArgumentList.Add(executablePath);
            }

            startInfo.ArgumentList.Add("--serve");
            AddArgument(startInfo, "--tessdata", tessdataPath);
            AddArgument(startInfo, "--max-file-bytes", _options.MaximumFileBytes.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--max-characters", _options.MaximumExtractedCharacters.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--max-pdf-pages", _options.MaximumPdfPages.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--pdf-dpi", _options.PdfDpi.ToString(CultureInfo.InvariantCulture));
            _worker = new Process { StartInfo = startInfo };
            _worker.Start();
            _standardError = _worker.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                _worker.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void StopWorker()
    {
        lock (_processGate)
        {
            StopWorkerCore();
        }
    }

    private void StopWorkerCore()
    {
        if (_worker is null)
        {
            return;
        }

        try
        {
            if (!_worker.HasExited)
            {
                _worker.Kill(true);
                _worker.WaitForExit(2_000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            _worker.Dispose();
            _worker = null;
            _standardError = null;
        }
    }

    private static void AddArgument(ProcessStartInfo info, string name, string value)
    {
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(value);
    }

    private static OcrWorkerResponse Failure(string code, string? message) =>
        new(false, false, null, code, message, LocalOcrCapabilities.Version, 0);

    private static string? LimitMessage(string value) => string.IsNullOrWhiteSpace(value)
        ? null
        : value.Trim()[..Math.Min(value.Trim().Length, 512)];
}
