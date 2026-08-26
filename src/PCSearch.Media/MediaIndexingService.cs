using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Media;

public enum MediaQueueState { Disabled, Idle, Processing, Paused, Error }

public sealed record MediaQueueStatus(MediaQueueState State, string? CurrentFileName = null,
    long CompletedThisSession = 0, string? LastErrorCode = null);

public interface IMediaIndexingService
{
    event EventHandler? MediaChanged;
    event EventHandler<MediaQueueStatus>? StatusChanged;
    MediaQueueStatus Status { get; }
    bool IsEnabled { get; }
    void DeferForInteractiveSearch();
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 100, CancellationToken cancellationToken = default);
}

public sealed class MediaIndexingService : BackgroundService, IMediaIndexingService
{
    private static readonly string[] Extensions =
    [
        ".WAV", ".MP3", ".M4A", ".AAC", ".WMA", ".FLAC", ".OGG", ".OPUS",
        ".MP4", ".M4V", ".MOV", ".WMV", ".AVI", ".MKV", ".WEBM",
    ];
    private readonly IIndexStore _store;
    private readonly MediaWorkerClient _worker;
    private readonly MediaIndexingOptions _options;
    private readonly IMediaSettingsStore _settings;
    private readonly ILogger<MediaIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private MediaQueueStatus _status = new(MediaQueueState.Disabled);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private int _processedSinceCleanup;
    private volatile bool _enabled;

    public MediaIndexingService(IIndexStore store, MediaWorkerClient worker, MediaIndexingOptions options,
        IMediaSettingsStore settings, ILogger<MediaIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    { _store = store; _worker = worker; _options = options; _settings = settings; _logger = logger; _workLimiter = workLimiter; }

    public event EventHandler? MediaChanged;
    public event EventHandler<MediaQueueStatus>? StatusChanged;
    public MediaQueueStatus Status => _status;
    public bool IsEnabled => _enabled;

    public void DeferForInteractiveSearch() =>
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _enabled = enabled;
        await _settings.SaveAsync(new MediaSettings(enabled), cancellationToken).ConfigureAwait(false);
        if (!enabled) _worker.CancelWorker();
        UpdateStatus(enabled ? MediaQueueState.Idle : MediaQueueState.Disabled);
        MediaChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(query)) return Task.FromResult<IReadOnlyList<SearchResult>>([]);
        DeferForInteractiveSearch();
        return _store.SearchMediaAsync(query, limit, cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _enabled = (await _settings.LoadAsync(stoppingToken).ConfigureAwait(false)).Enabled;
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_enabled)
                { UpdateStatus(MediaQueueState.Disabled); await Task.Delay(1000, stoppingToken).ConfigureAwait(false); continue; }
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAfterUtcTicks))
                { UpdateStatus(MediaQueueState.Paused); await Task.Delay(150, stoppingToken).ConfigureAwait(false); continue; }
                IReadOnlyList<MediaIndexCandidate> candidates = await _store.GetPendingMediaAsync(
                    Extensions, LocalMediaCapabilities.Version, 1, stoppingToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    if (++_processedSinceCleanup >= 10)
                    { await _store.CleanupOrphanedMediaAsync(stoppingToken).ConfigureAwait(false); _processedSinceCleanup = 0; }
                    UpdateStatus(MediaQueueState.Idle);
                    await Task.Delay(2000, stoppingToken).ConfigureAwait(false);
                    continue;
                }
                MediaIndexCandidate candidate = candidates[0];
                UpdateStatus(MediaQueueState.Processing, Path.GetFileName(candidate.FullPath));
                await ProcessAsync(candidate, stoppingToken).ConfigureAwait(false);
                Interlocked.Increment(ref _completed);
                MediaChanged?.Invoke(this, EventArgs.Empty);
                await Task.Delay(_options.EffectiveBackgroundRateLimit, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Media indexing will retry after an isolated failure");
                UpdateStatus(MediaQueueState.Error, lastErrorCode: "queue_error");
                await Task.Delay(2000, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessAsync(MediaIndexCandidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.Size < 44 || candidate.Size > LocalMediaCapabilities.MaximumSourceBytes)
        {
            await _store.RecordMediaFailureAsync(candidate, LocalMediaCapabilities.Version,
                "source_size_unsupported", cancellationToken).ConfigureAwait(false);
            return;
        }
        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        MediaWorkerResponse response = await _worker.TranscribeAsync(candidate.FullPath, candidate.Size,
            candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        if (!_enabled) return;
        if (!response.Success || response.Segments is null)
        {
            await _store.RecordMediaFailureAsync(candidate, LocalMediaCapabilities.Version,
                response.ErrorCode ?? "transcription_failed", cancellationToken).ConfigureAwait(false);
            return;
        }
        var segments = response.Segments
            .Where(static segment => !string.IsNullOrWhiteSpace(segment.Text))
            .Select(static segment => new MediaTranscriptSegment(
                TimeSpan.FromMilliseconds(Math.Max(0, segment.StartMilliseconds)),
                TimeSpan.FromMilliseconds(Math.Max(segment.StartMilliseconds, segment.EndMilliseconds)),
                segment.Text.Trim()))
            .ToArray();
        await _store.StoreMediaTranscriptAsync(new MediaTranscriptDocument(candidate.ContentKey, candidate.Size,
            candidate.ModifiedUtc, LocalMediaCapabilities.Version, TimeSpan.FromMilliseconds(response.DurationMilliseconds),
            segments), cancellationToken).ConfigureAwait(false);
    }

    private void UpdateStatus(MediaQueueState state, string? fileName = null, string? lastErrorCode = null)
    {
        var next = new MediaQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status) return;
        _status = next;
        StatusChanged?.Invoke(this, next);
    }
}
