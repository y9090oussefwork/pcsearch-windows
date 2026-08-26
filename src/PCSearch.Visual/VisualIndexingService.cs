using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Visual;

public enum VisualQueueState { Disabled, Idle, Processing, Paused, Error }

public sealed record VisualQueueStatus(VisualQueueState State, string? CurrentFileName = null, long CompletedThisSession = 0, string? LastErrorCode = null);

public interface IVisualIndexingService
{
    event EventHandler? VisualChanged;
    event EventHandler<VisualQueueStatus>? StatusChanged;
    VisualQueueStatus Status { get; }
    bool IsEnabled { get; }
    void DeferForInteractiveSearch();
    Task RebuildIndexAsync(CancellationToken cancellationToken = default);
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchByImageAsync(string imagePath, int limit = 100, CancellationToken cancellationToken = default);
}

public sealed class VisualIndexingService : BackgroundService, IVisualIndexingService
{
    private static readonly string[] Extensions = [".JPG", ".JPEG", ".PNG", ".BMP", ".GIF", ".TIF", ".TIFF"];
    private readonly IIndexStore _store;
    private readonly VisualWorkerClient _worker;
    private readonly VisualVectorIndex _vectors;
    private readonly VisualIndexingOptions _options;
    private readonly IVisualSettingsStore _settings;
    private readonly ILogger<VisualIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private VisualQueueStatus _status = new(VisualQueueState.Idle);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private int _processedSinceCleanup;
    private volatile bool _enabled = true;

    public VisualIndexingService(IIndexStore store, VisualWorkerClient worker, VisualVectorIndex vectors,
        VisualIndexingOptions options, IVisualSettingsStore settings, ILogger<VisualIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    { _store = store; _worker = worker; _vectors = vectors; _options = options; _settings = settings; _logger = logger; _workLimiter = workLimiter; }

    public event EventHandler? VisualChanged;
    public event EventHandler<VisualQueueStatus>? StatusChanged;
    public VisualQueueStatus Status => _status;
    public bool IsEnabled => _enabled;

    public void DeferForInteractiveSearch()
    {
        Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);
    }

    public Task RebuildIndexAsync(CancellationToken cancellationToken = default) =>
        _vectors.RebuildAsync(cancellationToken);

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _enabled = enabled;
        await _settings.SaveAsync(new VisualSettings(enabled), cancellationToken).ConfigureAwait(false);
        if (!enabled) _worker.CancelAllWorkers();
        UpdateStatus(enabled ? VisualQueueState.Idle : VisualQueueState.Disabled);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(query) || query.Trim().Length < 3) return [];
        DeferForInteractiveSearch();
        await _vectors.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_vectors.Count == 0) return [];
        VisualWorkerResponse response = await _worker.EmbedTextAsync(query.Trim(), cancellationToken).ConfigureAwait(false);
        if (!response.Success || response.Embedding is null)
        { _logger.LogWarning("Visual text query failed with {ErrorCode}", response.ErrorCode); return []; }
        return await SearchEmbeddingAsync(response.Embedding, limit, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchByImageAsync(
        string imagePath,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(imagePath)) return [];
        string fullPath = Path.GetFullPath(imagePath);
        string extension = Path.GetExtension(fullPath).ToUpperInvariant();
        if (!Extensions.Contains(extension, StringComparer.Ordinal) || !File.Exists(fullPath))
            throw new InvalidDataException("Choose a supported local image file.");

        var source = new FileInfo(fullPath);
        if (source.Length < 1 || source.Length > LocalVisualCapabilities.MaximumSourceBytes)
            throw new InvalidDataException("The image size is outside the safe local processing limit.");

        DeferForInteractiveSearch();
        await _vectors.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_vectors.Count == 0) return [];
        VisualWorkerResponse response = await _worker
            .EmbedImageAsync(fullPath, source.Length, source.LastWriteTimeUtc, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success || response.Embedding is null)
        {
            _logger.LogWarning("Visual image query failed with {ErrorCode}", response.ErrorCode);
            return [];
        }

        return await SearchEmbeddingAsync(response.Embedding, limit, fullPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SearchResult>> SearchEmbeddingAsync(
        float[] embedding,
        int limit,
        string? queryPath,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<VisualEmbeddingMatch> nearest = await _vectors.SearchAsync(embedding, Math.Clamp(limit * 4, 20, 400), cancellationToken).ConfigureAwait(false);
        if (nearest.Count == 0) return [];
        float best = nearest.Max(static item => item.Similarity);
        // SigLIP's pooled cosine scale is model/export dependent. Keep a
        // relative neighborhood around the best indexed image instead of an
        // E5-style absolute floor; the rank remains explicitly Visual.
        float floor = best - 0.12f;
        VisualEmbeddingMatch[] accepted = nearest.Where(item => item.Similarity >= floor).Take(Math.Clamp(limit * 2, 20, 200)).ToArray();
        IReadOnlyList<SearchResult> results = await _store.GetVisualResultsAsync(accepted, Math.Min(limit + 1, 200), cancellationToken).ConfigureAwait(false);
        return results
            .Where(result => queryPath is null || !string.Equals(Path.GetFullPath(result.FullPath), queryPath, StringComparison.OrdinalIgnoreCase))
            .Take(Math.Clamp(limit, 1, 200))
            .ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _enabled = (await _settings.LoadAsync(stoppingToken).ConfigureAwait(false)).Enabled;
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_enabled) { UpdateStatus(VisualQueueState.Disabled); await Task.Delay(1000, stoppingToken).ConfigureAwait(false); continue; }
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAfterUtcTicks))
                { UpdateStatus(VisualQueueState.Paused); await Task.Delay(150, stoppingToken).ConfigureAwait(false); continue; }
                IReadOnlyList<VisualIndexCandidate> candidates = await _store.GetPendingVisualAsync(Extensions, LocalVisualCapabilities.Version, 1, stoppingToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    if (await _store.CleanupOrphanedVisualAsync(stoppingToken).ConfigureAwait(false) > 0)
                        await _vectors.RebuildAsync(stoppingToken).ConfigureAwait(false);
                    UpdateStatus(VisualQueueState.Idle); await Task.Delay(2000, stoppingToken).ConfigureAwait(false); continue;
                }
                VisualIndexCandidate candidate = candidates[0];
                UpdateStatus(VisualQueueState.Processing, Path.GetFileName(candidate.FullPath));
                await ProcessAsync(candidate, stoppingToken).ConfigureAwait(false);
                Interlocked.Increment(ref _completed); _processedSinceCleanup++;
                VisualChanged?.Invoke(this, EventArgs.Empty);
                if (_processedSinceCleanup >= 50)
                {
                    if (await _store.CleanupOrphanedVisualAsync(stoppingToken).ConfigureAwait(false) > 0)
                        await _vectors.RebuildAsync(stoppingToken).ConfigureAwait(false);
                    _processedSinceCleanup = 0;
                }
                await Task.Delay(_options.EffectiveBackgroundRateLimit, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { _logger.LogWarning(exception, "Visual indexing will retry after an isolated failure"); UpdateStatus(VisualQueueState.Error, lastErrorCode: "queue_error"); await Task.Delay(2000, stoppingToken).ConfigureAwait(false); }
        }
    }

    private async Task ProcessAsync(VisualIndexCandidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.Size < 1 || candidate.Size > LocalVisualCapabilities.MaximumSourceBytes)
        {
            await ApplyAsync(await _store.RecordVisualFailureAsync(candidate, LocalVisualCapabilities.Version, "source_size_unsupported", cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            return;
        }
        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        VisualWorkerResponse response = await _worker.EmbedImageAsync(candidate.FullPath, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        if (!_enabled)
        {
            return;
        }

        VisualStoreResult result = response.Success && response.Embedding is not null
            ? await _store.StoreVisualEmbeddingAsync(new VisualEmbeddingDocument(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, LocalVisualCapabilities.Version, response.Embedding), cancellationToken).ConfigureAwait(false)
            : await _store.RecordVisualFailureAsync(candidate, LocalVisualCapabilities.Version, response.ErrorCode ?? "inference_failed", cancellationToken).ConfigureAwait(false);
        await ApplyAsync(result, cancellationToken).ConfigureAwait(false);
    }

    private Task ApplyAsync(VisualStoreResult result, CancellationToken cancellationToken) => _vectors.ApplyAsync(result, cancellationToken);

    private void UpdateStatus(VisualQueueState state, string? fileName = null, string? lastErrorCode = null)
    {
        var next = new VisualQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status) return; _status = next; StatusChanged?.Invoke(this, next);
    }
}
