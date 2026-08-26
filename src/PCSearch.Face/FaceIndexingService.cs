using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Face;

public interface IFaceIndexingService
{
    event EventHandler? FacesChanged;
    event EventHandler<FaceQueueStatus>? StatusChanged;
    FaceQueueStatus Status { get; }
    FaceSettings Settings { get; }
    void DeferForInteractiveSearch();
    Task SetSettingsAsync(FaceSettings settings, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DetectedFaceEmbedding>> DetectReferenceFacesAsync(string imagePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FaceSearchResult>> SearchByPhotoAsync(string imagePath, int faceOrdinal = 0, float? threshold = null,
        int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FaceSearchResult>> SearchByFaceIdAsync(long faceId, float? threshold = null,
        int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForFileAsync(long fileId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PeopleCluster>> GetPeopleAsync(CancellationToken cancellationToken = default);
    Task ReclusterPeopleAsync(float threshold = LocalFaceCapabilities.DefaultClusteringThreshold, CancellationToken cancellationToken = default);
    Task SetPersonLabelAsync(long clusterId, string? label, CancellationToken cancellationToken = default);
    Task ClearPersonLabelsAsync(CancellationToken cancellationToken = default);
    Task DeleteAllFaceDataAsync(CancellationToken cancellationToken = default);
    Task RebuildFaceIndexAsync(CancellationToken cancellationToken = default);
}

public sealed class FaceIndexingService : BackgroundService, IFaceIndexingService
{
    private static readonly string[] Extensions = [".JPG", ".JPEG", ".PNG", ".BMP", ".GIF", ".TIF", ".TIFF"];
    private readonly IFaceIndexStore _store;
    private readonly FaceWorkerClient _worker;
    private readonly FaceVectorIndex _vectors;
    private readonly FaceIndexingOptions _options;
    private readonly IFaceSettingsStore _settingsStore;
    private readonly ILogger<FaceIndexingService> _logger;
    private readonly IBackgroundWorkLimiter? _workLimiter;
    private FaceSettings _settings = new();
    private FaceQueueStatus _status = new(FaceQueueState.Disabled);
    private long _resumeAfterUtcTicks;
    private long _completed;
    private int _processedSinceMaintenance;

    public FaceIndexingService(IFaceIndexStore store, FaceWorkerClient worker, FaceVectorIndex vectors,
        FaceIndexingOptions options, IFaceSettingsStore settingsStore, ILogger<FaceIndexingService> logger,
        IBackgroundWorkLimiter? workLimiter = null)
    { _store = store; _worker = worker; _vectors = vectors; _options = options; _settingsStore = settingsStore; _logger = logger; _workLimiter = workLimiter; }

    public event EventHandler? FacesChanged;
    public event EventHandler<FaceQueueStatus>? StatusChanged;
    public FaceQueueStatus Status => _status;
    public FaceSettings Settings => _settings;

    public void DeferForInteractiveSearch() => Interlocked.Exchange(ref _resumeAfterUtcTicks, DateTime.UtcNow.AddSeconds(1).Ticks);

    public async Task SetSettingsAsync(FaceSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings with
        {
            IncludedFolders = NormalizeFolders(settings.EffectiveIncludedFolders),
            ExcludedFolders = NormalizeFolders(settings.EffectiveExcludedFolders),
            SearchThreshold = settings.EffectiveSearchThreshold,
        };
        await _settingsStore.SaveAsync(_settings, cancellationToken).ConfigureAwait(false);
        if (_settings.Scope == FaceIndexScope.Off) _worker.CancelWorker();
        UpdateStatus(IsOperational ? FaceQueueState.Idle : FaceQueueState.Disabled);
        FacesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<DetectedFaceEmbedding>> DetectReferenceFacesAsync(string imagePath,
        CancellationToken cancellationToken = default)
    {
        string path = ValidateImage(imagePath, out FileInfo source);
        DeferForInteractiveSearch();
        FaceWorkerResponse response = await _worker.DetectAndEmbedAsync(path, source.Length, source.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false);
        if (!response.Success) throw new InvalidDataException(response.ErrorCode ?? "face_inference_failed");
        return response.Faces;
    }

    public async Task<IReadOnlyList<FaceSearchResult>> SearchByPhotoAsync(string imagePath, int faceOrdinal = 0,
        float? threshold = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DetectedFaceEmbedding> faces = await DetectReferenceFacesAsync(imagePath, cancellationToken).ConfigureAwait(false);
        DetectedFaceEmbedding selected = faces.FirstOrDefault(face => face.Ordinal == faceOrdinal)
            ?? throw new InvalidDataException("No selectable face was detected in the reference image.");
        return await SearchEmbeddingAsync(selected.Embedding, threshold, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FaceSearchResult>> SearchByFaceIdAsync(long faceId, float? threshold = null,
        int limit = 100, CancellationToken cancellationToken = default)
    {
        StoredFaceEmbedding selected = (await _store.ReadFaceEmbeddingsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(face => face.Id == faceId)
            ?? throw new KeyNotFoundException("The selected face is no longer indexed.");
        IReadOnlyList<FaceSearchResult> results = await SearchEmbeddingAsync(selected.Embedding, threshold, limit + 1, cancellationToken).ConfigureAwait(false);
        return results.Where(result => result.FaceId != faceId).Take(Math.Clamp(limit, 1, 200)).ToArray();
    }

    public Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForFileAsync(long fileId, CancellationToken cancellationToken = default) =>
        _store.GetFacesForFileAsync(fileId, cancellationToken);

    public Task<IReadOnlyList<PeopleCluster>> GetPeopleAsync(CancellationToken cancellationToken = default) =>
        _store.GetPeopleClustersAsync(cancellationToken);

    public async Task ReclusterPeopleAsync(float threshold = LocalFaceCapabilities.DefaultClusteringThreshold,
        CancellationToken cancellationToken = default)
    {
        threshold = Math.Clamp(threshold, 0.45f, 0.90f);
        IReadOnlyList<StoredFaceEmbedding> faces = await _store.ReadFaceEmbeddingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PeopleCluster> previous = await _store.GetPeopleClustersAsync(cancellationToken).ConfigureAwait(false);
        var parent = faces.ToDictionary(static face => face.Id, static face => face.Id);
        long Find(long id) { while (parent[id] != id) { parent[id] = parent[parent[id]]; id = parent[id]; } return id; }
        void Union(long left, long right) { long a = Find(left), b = Find(right); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }

        await _vectors.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        foreach (StoredFaceEmbedding face in faces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FaceEmbeddingMatch> neighbors = await _vectors.SearchAsync(face.Embedding,
                Math.Min(64, Math.Max(1, faces.Count)), groupBySource: false, cancellationToken).ConfigureAwait(false);
            foreach (FaceEmbeddingMatch neighbor in neighbors.Where(item => item.FaceId != face.Id && item.Similarity >= threshold))
                Union(face.Id, neighbor.FaceId);
        }

        List<long[]> groups = faces.GroupBy(face => Find(face.Id)).Select(group => group.Select(static face => face.Id).Order().ToArray())
            .Where(static group => group.Length >= 2).OrderByDescending(static group => group.Length).ToList();
        var updates = new List<PeopleClusterUpdate>(groups.Count);
        foreach (long[] group in groups)
        {
            PeopleCluster? overlap = previous.OrderByDescending(old => old.FaceIds.Intersect(group).Count())
                .FirstOrDefault(old => old.FaceIds.Intersect(group).Any());
            updates.Add(new PeopleClusterUpdate(overlap?.Id, group));
        }
        await _store.ReplacePeopleClustersAsync(updates, cancellationToken).ConfigureAwait(false);
        FacesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetPersonLabelAsync(long clusterId, string? label, CancellationToken cancellationToken = default)
    { await _store.SetPeopleClusterLabelAsync(clusterId, label, cancellationToken).ConfigureAwait(false); FacesChanged?.Invoke(this, EventArgs.Empty); }

    public async Task ClearPersonLabelsAsync(CancellationToken cancellationToken = default)
    { await _store.ClearPeopleClusterLabelsAsync(cancellationToken).ConfigureAwait(false); FacesChanged?.Invoke(this, EventArgs.Empty); }

    public async Task DeleteAllFaceDataAsync(CancellationToken cancellationToken = default)
    {
        _settings = _settings with { Scope = FaceIndexScope.Off };
        await _settingsStore.SaveAsync(_settings, cancellationToken).ConfigureAwait(false);
        _worker.CancelWorker();
        UpdateStatus(FaceQueueState.Disabled);
        await _store.DeleteAllFaceDataAsync(cancellationToken).ConfigureAwait(false);
        await _vectors.RebuildAsync(cancellationToken).ConfigureAwait(false);
        FacesChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task RebuildFaceIndexAsync(CancellationToken cancellationToken = default) => _vectors.RebuildAsync(cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _settings = await _settingsStore.LoadAsync(stoppingToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!IsOperational) { UpdateStatus(FaceQueueState.Disabled); await Task.Delay(1000, stoppingToken).ConfigureAwait(false); continue; }
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAfterUtcTicks))
                { UpdateStatus(FaceQueueState.Paused); await Task.Delay(150, stoppingToken).ConfigureAwait(false); continue; }
                IReadOnlyCollection<string> includes = _settings.Scope == FaceIndexScope.AllIndexedImages ? [] : _settings.EffectiveIncludedFolders;
                IReadOnlyList<FaceIndexCandidate> candidates = await _store.GetPendingFacesAsync(Extensions, LocalFaceCapabilities.Version,
                    includes, _settings.EffectiveExcludedFolders, 1, stoppingToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    if (await _store.CleanupOrphanedFacesAsync(stoppingToken).ConfigureAwait(false) > 0)
                        await _vectors.RebuildAsync(stoppingToken).ConfigureAwait(false);
                    UpdateStatus(FaceQueueState.Idle); await Task.Delay(2000, stoppingToken).ConfigureAwait(false); continue;
                }
                FaceIndexCandidate candidate = candidates[0]; UpdateStatus(FaceQueueState.Processing, Path.GetFileName(candidate.FullPath));
                await ProcessAsync(candidate, stoppingToken).ConfigureAwait(false);
                Interlocked.Increment(ref _completed); _processedSinceMaintenance++; FacesChanged?.Invoke(this, EventArgs.Empty);
                if (_processedSinceMaintenance >= 100) { await ReclusterPeopleAsync(cancellationToken: stoppingToken).ConfigureAwait(false); _processedSinceMaintenance = 0; }
                await Task.Delay(_options.EffectiveBackgroundRateLimit, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { _logger.LogWarning(exception, "Face indexing will retry after an isolated failure"); UpdateStatus(FaceQueueState.Error, lastErrorCode: "queue_error"); await Task.Delay(2000, stoppingToken).ConfigureAwait(false); }
        }
    }

    private bool IsOperational => _settings.Scope == FaceIndexScope.AllIndexedImages
        || (_settings.Scope == FaceIndexScope.SelectedFolders && _settings.EffectiveIncludedFolders.Count > 0);

    private async Task ProcessAsync(FaceIndexCandidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.Size < 1 || candidate.Size > LocalFaceCapabilities.MaximumSourceBytes)
        { await _vectors.ApplyAsync(await _store.RecordFaceFailureAsync(candidate, LocalFaceCapabilities.Version, "source_size_unsupported", cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false); return; }
        using IDisposable? lease = _workLimiter is null
            ? null
            : await _workLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        FaceWorkerResponse response = await _worker.DetectAndEmbedAsync(candidate.FullPath, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        if (!IsOperational) return;
        FaceStoreResult result = response.Success
            ? await _store.StoreFaceEmbeddingsAsync(new FaceEmbeddingDocument(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc,
                LocalFaceCapabilities.Version, response.Faces), cancellationToken).ConfigureAwait(false)
            : await _store.RecordFaceFailureAsync(candidate, LocalFaceCapabilities.Version, response.ErrorCode ?? "inference_failed", cancellationToken).ConfigureAwait(false);
        await _vectors.ApplyAsync(result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FaceSearchResult>> SearchEmbeddingAsync(float[] embedding, float? threshold, int limit,
        CancellationToken cancellationToken)
    {
        float floor = Math.Clamp(threshold ?? _settings.EffectiveSearchThreshold, 0.35f, 0.95f);
        IReadOnlyList<FaceEmbeddingMatch> nearest = await _vectors.SearchAsync(embedding, Math.Clamp(limit * 4, 20, 800), true, cancellationToken).ConfigureAwait(false);
        FaceEmbeddingMatch[] accepted = nearest.Where(item => item.Similarity >= floor).Take(Math.Clamp(limit * 2, 20, 400)).ToArray();
        return await _store.GetFaceResultsAsync(accepted, limit, cancellationToken).ConfigureAwait(false);
    }

    private static string ValidateImage(string imagePath, out FileInfo source)
    {
        string path = Path.GetFullPath(imagePath);
        if (!Extensions.Contains(Path.GetExtension(path).ToUpperInvariant(), StringComparer.Ordinal) || !File.Exists(path))
            throw new InvalidDataException("Choose a supported local image.");
        source = new FileInfo(path);
        if ((source.Attributes & FileAttributes.ReparsePoint) != 0 || source.Length < 1 || source.Length > LocalFaceCapabilities.MaximumSourceBytes)
            throw new InvalidDataException("The reference image is outside safe local processing limits.");
        return path;
    }

    private static string[] NormalizeFolders(IEnumerable<string> folders) => folders.Where(static item => !string.IsNullOrWhiteSpace(item))
        .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private void UpdateStatus(FaceQueueState state, string? fileName = null, string? lastErrorCode = null)
    {
        var next = new FaceQueueStatus(state, fileName, Interlocked.Read(ref _completed), lastErrorCode);
        if (next == _status) return; _status = next; StatusChanged?.Invoke(this, next);
    }
}
