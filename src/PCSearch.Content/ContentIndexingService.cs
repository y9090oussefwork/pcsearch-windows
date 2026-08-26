using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Content;

public sealed record ContentIndexingOptions(
    string WorkerExecutablePath,
    long MaximumFileBytes = 32L * 1024 * 1024,
    int MaximumExtractedCharacters = 2_000_000,
    TimeSpan? ExtractionTimeout = null,
    int MaximumConcurrency = 0)
{
    public TimeSpan EffectiveTimeout => ExtractionTimeout ?? TimeSpan.FromSeconds(30);
    public int EffectiveConcurrency => MaximumConcurrency > 0
        ? Math.Clamp(MaximumConcurrency, 1, 4)
        : 1;
}

public interface IContentIndexingService
{
    event EventHandler? ContentChanged;
    void DeferForInteractiveSearch();
}

public sealed class ContentIndexingService : BackgroundService, IContentIndexingService
{
    private readonly IIndexStore _store;
    private readonly ContentWorkerClient _client;
    private readonly ContentIndexingOptions _options;
    private readonly ILogger<ContentIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private DateTime _lastNotificationUtc = DateTime.MinValue;
    private bool _contentChangedSinceNotification;
    private long _resumeAfterUtcTicks;

    public ContentIndexingService(
        IIndexStore store,
        ContentWorkerClient client,
        ContentIndexingOptions options,
        ILogger<ContentIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    {
        _store = store;
        _client = client;
        _options = options;
        _logger = logger;
        _workLimiter = workLimiter;
    }

    public event EventHandler? ContentChanged;

    public void DeferForInteractiveSearch() =>
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                long resumeAfterTicks = Interlocked.Read(ref _resumeAfterUtcTicks);
                long remainingTicks = resumeAfterTicks - DateTime.UtcNow.Ticks;
                if (remainingTicks > 0)
                {
                    TimeSpan remaining = new(remainingTicks);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, 250)), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<ContentIndexCandidate> candidates = await _store.GetPendingContentAsync(
                    LocalContentExtractor.Extensions,
                    LocalContentExtractor.Version,
                    _options.EffectiveConcurrency,
                    stoppingToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    NotifyContentChanged(force: true);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                await Task.WhenAll(candidates.Select(candidate => ProcessAsync(candidate, stoppingToken))).ConfigureAwait(false);
                _contentChangedSinceNotification = true;
                NotifyContentChanged(force: false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                if (exception.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug(exception, "The full-text queue is waiting for database initialization.");
                }
                else
                {
                    _logger.LogWarning(exception, "The full-text queue pass failed and will be retried.");
                }

                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }

        try
        {
            await _store.CleanupOrphanedContentAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Full-text orphan cleanup was deferred.");
        }
    }

    private void NotifyContentChanged(bool force)
    {
        if (!_contentChangedSinceNotification)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (!force && now - _lastNotificationUtc < TimeSpan.FromMilliseconds(500))
        {
            return;
        }

        _contentChangedSinceNotification = false;
        _lastNotificationUtc = now;
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ProcessAsync(ContentIndexCandidate candidate, CancellationToken cancellationToken)
    {
        if (!candidate.RequiresExtraction)
        {
            await _store.MarkContentCurrentAsync(candidate, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (candidate.Size < 0 || candidate.Size > _options.MaximumFileBytes)
        {
            await _store.RecordContentFailureAsync(
                candidate,
                LocalContentExtractor.Version,
                "file_too_large",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        ContentWorkerResponse response = await _client.ExtractAsync(candidate.FullPath, cancellationToken).ConfigureAwait(false);
        if (response.Success)
        {
            await _store.StoreExtractedContentAsync(
                new ExtractedContent(
                    candidate.ContentKey,
                    candidate.Size,
                    candidate.ModifiedUtc,
                    response.ExtractorVersion,
                    response.Text ?? string.Empty),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await _store.RecordContentFailureAsync(
            candidate,
            response.ExtractorVersion,
            response.ErrorCode ?? "extraction_failed",
            cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Full-text extraction skipped {Path} with {ErrorCode}",
            candidate.FullPath,
            response.ErrorCode);
    }
}

public sealed class ContentWorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ContentIndexingOptions _options;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private Process? _worker;
    private Task<string>? _standardError;

    public ContentWorkerClient(ContentIndexingOptions options)
    {
        _options = options;
    }

    public async Task<ContentWorkerResponse> ExtractAsync(string path, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            return new ContentWorkerResponse(false, null, "system_account_forbidden", "Content workers never run as LocalSystem.", LocalContentExtractor.Version);
        }

        string executablePath = Path.GetFullPath(_options.WorkerExecutablePath);
        if (!File.Exists(executablePath))
        {
            return new ContentWorkerResponse(false, null, "worker_missing", "The local content worker is unavailable.", LocalContentExtractor.Version);
        }

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureWorker(executablePath);
            string request = JsonSerializer.Serialize(new ContentWorkerRequest(Path.GetFullPath(path)), JsonOptions);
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
                return new ContentWorkerResponse(false, null, "timeout", "Extraction exceeded its time limit.", LocalContentExtractor.Version);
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
                return new ContentWorkerResponse(false, null, "worker_failed", LimitMessage(error ?? string.Empty), LocalContentExtractor.Version);
            }

            try
            {
                return JsonSerializer.Deserialize<ContentWorkerResponse>(output, JsonOptions)
                    ?? new ContentWorkerResponse(false, null, "invalid_worker_response", null, LocalContentExtractor.Version);
            }
            catch (JsonException)
            {
                StopWorker();
                return new ContentWorkerResponse(false, null, "invalid_worker_response", null, LocalContentExtractor.Version);
            }
        }
        catch (IOException)
        {
            StopWorker();
            return new ContentWorkerResponse(false, null, "worker_failed", "The local content worker disconnected.", LocalContentExtractor.Version);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        StopWorker();
        _requestGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private void EnsureWorker(string executablePath)
    {
        if (_worker is { HasExited: false })
        {
            return;
        }

        StopWorker();
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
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
        startInfo.ArgumentList.Add("--serve");
        startInfo.ArgumentList.Add("--max-file-bytes");
        startInfo.ArgumentList.Add(_options.MaximumFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-characters");
        startInfo.ArgumentList.Add(_options.MaximumExtractedCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture));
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

    private void StopWorker()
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

    private static string? LimitMessage(string value) => string.IsNullOrWhiteSpace(value)
        ? null
        : value.Trim()[..Math.Min(value.Trim().Length, 512)];
}
