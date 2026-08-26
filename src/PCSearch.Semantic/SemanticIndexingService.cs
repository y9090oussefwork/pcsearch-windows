using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Semantic;

public enum SemanticQueueState
{
    Idle,
    Processing,
    Paused,
    Error,
}

public sealed record SemanticQueueStatus(
    SemanticQueueState State,
    string? CurrentFileName = null,
    long CompletedThisSession = 0,
    string? LastErrorCode = null);

public interface ISemanticIndexingService
{
    event EventHandler? SemanticChanged;
    event EventHandler<SemanticQueueStatus>? StatusChanged;
    SemanticQueueStatus Status { get; }
    void DeferForInteractiveSearch();
    Task RebuildIndexAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 100, CancellationToken cancellationToken = default);
}

public sealed class SemanticIndexingService : BackgroundService, ISemanticIndexingService
{
    private readonly IIndexStore _store;
    private readonly SemanticWorkerClient _worker;
    private readonly SemanticVectorIndex _vectors;
    private readonly SemanticIndexingOptions _options;
    private readonly ILogger<SemanticIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private SemanticQueueStatus _status = new(SemanticQueueState.Idle);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private int _processedSinceCleanup;

    public SemanticIndexingService(
        IIndexStore store,
        SemanticWorkerClient worker,
        SemanticVectorIndex vectors,
        SemanticIndexingOptions options,
        ILogger<SemanticIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    {
        _store = store;
        _worker = worker;
        _vectors = vectors;
        _options = options;
        _logger = logger;
        _workLimiter = workLimiter;
    }

    public event EventHandler? SemanticChanged;
    public event EventHandler<SemanticQueueStatus>? StatusChanged;

    public SemanticQueueStatus Status => _status;

    public void DeferForInteractiveSearch() =>
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);

    public Task RebuildIndexAsync(CancellationToken cancellationToken = default) =>
        _vectors.RebuildAsync(cancellationToken);

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 3)
        {
            return [];
        }

        DeferForInteractiveSearch();
        await _vectors.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_vectors.Count == 0)
        {
            return [];
        }

        SemanticWorkerResponse response = await _worker
            .EmbedAsync(SemanticEmbeddingKind.Query, query.Trim(), cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success || response.Embedding is null)
        {
            _logger.LogWarning("Semantic query failed with {ErrorCode}", response.ErrorCode);
            return [];
        }

        IReadOnlyList<SemanticChunkMatch> nearest = await _vectors
            .SearchAsync(response.Embedding, Math.Clamp(limit * 4, 20, 400), cancellationToken)
            .ConfigureAwait(false);
        if (nearest.Count == 0)
        {
            return [];
        }

        float best = nearest.Max(static match => match.Similarity);
        // Multilingual E5 similarities have a high common baseline. A fixed
        // floor prevents an unrelated single indexed document from becoming a
        // misleading result merely because it is the nearest available item.
        float floor = Math.Max(0.80f, best - 0.12f);
        SemanticChunkMatch[] accepted = nearest
            .Where(match => match.Similarity >= floor)
            .Take(Math.Clamp(limit * 2, 20, 200))
            .ToArray();
        return await _store.GetSemanticResultsAsync(accepted, limit, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                long resumeAfter = Interlocked.Read(ref _resumeAfterUtcTicks);
                if (DateTime.UtcNow.Ticks < resumeAfter)
                {
                    UpdateStatus(SemanticQueueState.Paused);
                    await Task.Delay(TimeSpan.FromMilliseconds(150), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<SemanticIndexCandidate> candidates = await _store
                    .GetPendingSemanticAsync(LocalSemanticCapabilities.Version, limit: 1, stoppingToken)
                    .ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    UpdateStatus(SemanticQueueState.Idle);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                SemanticIndexCandidate candidate = candidates[0];
                UpdateStatus(SemanticQueueState.Processing, Path.GetFileName(candidate.FullPath));
                await ProcessAsync(candidate, stoppingToken).ConfigureAwait(false);
                Interlocked.Increment(ref _completed);
                _processedSinceCleanup++;
                SemanticChanged?.Invoke(this, EventArgs.Empty);
                if (_processedSinceCleanup >= 100)
                {
                    int removed = await _store.CleanupOrphanedSemanticAsync(stoppingToken).ConfigureAwait(false);
                    if (removed > 0)
                    {
                        await _vectors.RebuildAsync(stoppingToken).ConfigureAwait(false);
                    }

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
                _logger.LogWarning(exception, "Semantic indexing will retry after an isolated failure");
                UpdateStatus(SemanticQueueState.Error, lastErrorCode: "queue_error");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }

        try
        {
            int removed = await _store.CleanupOrphanedSemanticAsync(CancellationToken.None).ConfigureAwait(false);
            if (removed > 0)
            {
                await _vectors.RebuildAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Semantic orphan cleanup did not complete during shutdown");
        }
    }

    private async Task ProcessAsync(SemanticIndexCandidate candidate, CancellationToken cancellationToken)
    {
        string textHash = SemanticChunker.ComputeTextHash(candidate.SourceText);
        if (string.IsNullOrWhiteSpace(candidate.SourceText)
            || (!candidate.RequiresEmbedding
                && string.Equals(candidate.ExistingSourceTextHash, textHash, StringComparison.Ordinal)))
        {
            SemanticStoreResult current = await _store
                .MarkSemanticCurrentAsync(candidate, LocalSemanticCapabilities.Version, textHash, cancellationToken)
                .ConfigureAwait(false);
            await _vectors.ApplyAsync(current, cancellationToken).ConfigureAwait(false);
            return;
        }

        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SemanticTextChunk> chunks = SemanticChunker.Split(candidate.SourceText);
        var embedded = new List<SemanticChunkInput>(chunks.Count);
        foreach (SemanticTextChunk chunk in chunks)
        {
            while (DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAfterUtcTicks))
            {
                UpdateStatus(SemanticQueueState.Paused, Path.GetFileName(candidate.FullPath));
                await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
            }

            UpdateStatus(SemanticQueueState.Processing, Path.GetFileName(candidate.FullPath));
            SemanticWorkerResponse response = await _worker
                .EmbedAsync(SemanticEmbeddingKind.Passage, chunk.Text, cancellationToken)
                .ConfigureAwait(false);
            if (!response.Success || response.Embedding is null)
            {
                SemanticStoreResult failed = await _store.RecordSemanticFailureAsync(
                    candidate,
                    LocalSemanticCapabilities.Version,
                    textHash,
                    response.ErrorCode ?? "embedding_failed",
                    cancellationToken).ConfigureAwait(false);
                await _vectors.ApplyAsync(failed, cancellationToken).ConfigureAwait(false);
                return;
            }

            embedded.Add(new SemanticChunkInput(
                chunk.Ordinal,
                chunk.StartCharacter,
                chunk.EndCharacter,
                chunk.Text,
                response.Embedding));
            await Task.Delay(_options.EffectiveBackgroundRateLimit, cancellationToken).ConfigureAwait(false);
        }

        SemanticStoreResult stored = await _store.StoreSemanticEmbeddingsAsync(
            new SemanticEmbeddingDocument(
                candidate.ContentKey,
                candidate.Size,
                candidate.ModifiedUtc,
                textHash,
                LocalSemanticCapabilities.Version,
                embedded),
            cancellationToken).ConfigureAwait(false);
        await _vectors.ApplyAsync(stored, cancellationToken).ConfigureAwait(false);
    }

    private void UpdateStatus(SemanticQueueState state, string? fileName = null, string? lastErrorCode = null)
    {
        var next = new SemanticQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status)
        {
            return;
        }

        _status = next;
        StatusChanged?.Invoke(this, next);
    }
}
