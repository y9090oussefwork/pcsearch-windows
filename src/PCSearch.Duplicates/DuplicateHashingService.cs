using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Duplicates;

public enum DuplicateHashQueueState
{
    Idle,
    ProcessingQuickFingerprint,
    VerifyingExactMatch,
    Paused,
    Error,
}

public sealed record DuplicateHashQueueStatus(
    DuplicateHashQueueState State,
    string? CurrentFileName = null,
    long CompletedThisSession = 0,
    string? LastErrorCode = null);

public interface IDuplicateHashingService
{
    event EventHandler? DuplicatesChanged;
    event EventHandler<DuplicateHashQueueStatus>? StatusChanged;
    DuplicateHashQueueStatus Status { get; }
    void DeferForInteractiveSearch();
}

public sealed class DuplicateHashingService : BackgroundService, IDuplicateHashingService
{
    private readonly IIndexStore _store;
    private readonly DuplicateHashWorkerClient _worker;
    private readonly DuplicateHashingOptions _options;
    private readonly ILogger<DuplicateHashingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private DuplicateHashQueueStatus _status = new(DuplicateHashQueueState.Idle);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private int _processedSinceCleanup;

    public DuplicateHashingService(
        IIndexStore store,
        DuplicateHashWorkerClient worker,
        DuplicateHashingOptions options,
        ILogger<DuplicateHashingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    {
        _store = store;
        _worker = worker;
        _options = options;
        _logger = logger;
        _workLimiter = workLimiter;
    }

    public event EventHandler? DuplicatesChanged;
    public event EventHandler<DuplicateHashQueueStatus>? StatusChanged;

    public DuplicateHashQueueStatus Status => _status;

    public void DeferForInteractiveSearch() =>
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(2).Ticks);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAfterUtcTicks))
                {
                    UpdateStatus(DuplicateHashQueueState.Paused);
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<DuplicateHashCandidate> candidates = await _store
                    .GetPendingDuplicateHashesAsync(DuplicateHashKind.Quick, 1, stoppingToken)
                    .ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    candidates = await _store
                        .GetPendingDuplicateHashesAsync(DuplicateHashKind.Full, 1, stoppingToken)
                        .ConfigureAwait(false);
                }

                if (candidates.Count == 0)
                {
                    UpdateStatus(DuplicateHashQueueState.Idle);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                DuplicateHashCandidate candidate = candidates[0];
                UpdateStatus(
                    candidate.HashKind == DuplicateHashKind.Quick
                        ? DuplicateHashQueueState.ProcessingQuickFingerprint
                        : DuplicateHashQueueState.VerifyingExactMatch,
                    Path.GetFileName(candidate.FullPath));
                DuplicateHashWorkerResponse response;
                using (IDisposable? lease = _workLimiter is null
                    ? null
                    : await _workLimiter.AcquireAsync(stoppingToken).ConfigureAwait(false))
                {
                    response = await _worker.ComputeAsync(candidate, stoppingToken).ConfigureAwait(false);
                }
                if (response.Success && response.Hash is not null)
                {
                    await _store.StoreDuplicateHashAsync(
                        new DuplicateHashResult(
                            candidate.ContentKey,
                            candidate.Size,
                            candidate.ModifiedUtc,
                            candidate.HashKind,
                            response.Hash,
                            DateTime.UtcNow),
                        stoppingToken).ConfigureAwait(false);
                    DuplicatesChanged?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    await _store.RecordDuplicateHashFailureAsync(
                        candidate,
                        response.ErrorCode ?? "hash_failed",
                        stoppingToken).ConfigureAwait(false);
                    UpdateStatus(DuplicateHashQueueState.Error, Path.GetFileName(candidate.FullPath), response.ErrorCode);
                }

                Interlocked.Increment(ref _completed);
                if (++_processedSinceCleanup >= 100)
                {
                    await _store.CleanupOrphanedDuplicateHashesAsync(stoppingToken).ConfigureAwait(false);
                    _processedSinceCleanup = 0;
                }

                await Task.Delay(_options.EffectiveBackgroundRateLimit, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Duplicate hashing will resume after an isolated failure");
                UpdateStatus(DuplicateHashQueueState.Error, lastErrorCode: "queue_error");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }

        try
        {
            await _store.CleanupOrphanedDuplicateHashesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Duplicate hash cleanup did not complete during shutdown");
        }
    }

    private void UpdateStatus(
        DuplicateHashQueueState state,
        string? fileName = null,
        string? lastErrorCode = null)
    {
        var next = new DuplicateHashQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status)
        {
            return;
        }

        _status = next;
        StatusChanged?.Invoke(this, next);
    }
}
