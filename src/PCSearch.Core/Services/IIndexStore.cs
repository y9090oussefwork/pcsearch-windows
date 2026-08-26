using PCSearch.Core.Models;

namespace PCSearch.Core.Services;

public interface IIndexStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IndexRoot> GetOrCreateRootAsync(string path, CancellationToken cancellationToken = default);
    Task<string?> GetMostRecentEnabledRootPathAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetEnabledRootPathsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IndexRoot>> GetIndexRootsAsync(CancellationToken cancellationToken = default);
    Task EnsureIndexRootsAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);
    Task ReplaceIndexRootsAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);
    Task RemoveRootsAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);
    Task<IndexRoot> GetOrCreateRootForVolumeAsync(string path, long volumeId, string mountPath, CancellationToken cancellationToken = default);
    Task<IndexedVolume> UpsertVolumeAsync(VolumeDescriptor volume, CancellationToken cancellationToken = default);
    Task MarkMissingVolumesOfflineAsync(IReadOnlyCollection<string> onlineStableVolumeIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetVolumeRelativeRootPathsAsync(long volumeId, CancellationToken cancellationToken = default);
    Task AssociateRootWithVolumeAsync(long rootId, long volumeId, CancellationToken cancellationToken = default);
    Task<RootSynchronizationState?> GetSynchronizationStateAsync(long rootId, CancellationToken cancellationToken = default);
    Task MarkSynchronizationStateAsync(long rootId, long volumeId, VolumeIndexState state, bool? lastSessionClean = null, CancellationToken cancellationToken = default);
    Task<IndexScanSession> BeginOrResumeScanAsync(long rootId, string rootPath, JournalSnapshot? baseline = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetPendingScanDirectoriesAsync(long rootId, long scanVersion, int limit = 1, CancellationToken cancellationToken = default);
    Task<IndexScanSession> CheckpointScanDirectoryAsync(
        long rootId,
        long scanVersion,
        string completedDirectory,
        IReadOnlyCollection<string> discoveredDirectories,
        long discovered,
        long indexed,
        long skipped,
        CancellationToken cancellationToken = default);
    Task PauseActiveScanAsync(long rootId, bool userInitiated, CancellationToken cancellationToken = default);
    Task<bool> HasActiveScanAsync(long rootId, CancellationToken cancellationToken = default);
    Task<bool> HasUserPausedScanAsync(CancellationToken cancellationToken = default);
    Task PreserveSubtreeForScanAsync(long rootId, long scanVersion, string directoryPath, CancellationToken cancellationToken = default);
    Task CheckpointAsync(bool truncate = false, CancellationToken cancellationToken = default);
    Task<long> BeginScanAsync(long rootId, CancellationToken cancellationToken = default);
    Task UpsertBatchAsync(long rootId, long scanVersion, IReadOnlyCollection<FileMetadata> entries, CancellationToken cancellationToken = default);
    Task CompleteScanAsync(long rootId, long scanVersion, CancellationToken cancellationToken = default);
    Task CompleteScanWithCheckpointAsync(long rootId, long scanVersion, long volumeId, JournalSnapshot? checkpoint, VolumeIndexState state, CancellationToken cancellationToken = default);
    Task ApplyJournalBatchAsync(long rootId, long volumeId, ulong journalId, long nextUsn, IReadOnlyCollection<IndexMutation> mutations, CancellationToken cancellationToken = default);
    Task<bool> HasMultiplePathsForIdentityAsync(long rootId, long volumeId, string fileReference, CancellationToken cancellationToken = default);
    Task UpsertAsync(long rootId, long scanVersion, FileMetadata entry, CancellationToken cancellationToken = default);
    Task DeletePathAsync(long rootId, string path, bool includeDescendants, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContentIndexCandidate>> GetPendingContentAsync(IReadOnlyCollection<string> supportedExtensions, string extractorVersion, int limit = 32, CancellationToken cancellationToken = default);
    Task<bool> StoreExtractedContentAsync(ExtractedContent content, CancellationToken cancellationToken = default);
    Task<bool> MarkContentCurrentAsync(ContentIndexCandidate candidate, CancellationToken cancellationToken = default);
    Task<bool> RecordContentFailureAsync(ContentIndexCandidate candidate, string extractorVersion, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedContentAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OcrIndexCandidate>> GetPendingOcrAsync(IReadOnlyCollection<string> supportedExtensions, string ocrVersion, int limit = 8, CancellationToken cancellationToken = default);
    Task<bool> StoreExtractedOcrAsync(ExtractedOcrContent content, CancellationToken cancellationToken = default);
    Task<bool> MarkOcrCurrentAsync(OcrIndexCandidate candidate, CancellationToken cancellationToken = default);
    Task<bool> RecordOcrResultAsync(OcrIndexCandidate candidate, string ocrVersion, int status, string? errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedOcrAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SemanticIndexCandidate>> GetPendingSemanticAsync(string modelVersion, int limit = 8, CancellationToken cancellationToken = default);
    Task<SemanticStoreResult> StoreSemanticEmbeddingsAsync(SemanticEmbeddingDocument document, CancellationToken cancellationToken = default);
    Task<SemanticStoreResult> MarkSemanticCurrentAsync(SemanticIndexCandidate candidate, string modelVersion, string sourceTextHash, CancellationToken cancellationToken = default);
    Task<SemanticStoreResult> RecordSemanticFailureAsync(SemanticIndexCandidate candidate, string modelVersion, string sourceTextHash, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedSemanticAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredSemanticChunk>> ReadSemanticChunksAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> GetSemanticResultsAsync(IReadOnlyList<SemanticChunkMatch> matches, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VisualIndexCandidate>> GetPendingVisualAsync(IReadOnlyCollection<string> supportedExtensions, string modelVersion, int limit = 8, CancellationToken cancellationToken = default);
    Task<VisualStoreResult> StoreVisualEmbeddingAsync(VisualEmbeddingDocument document, CancellationToken cancellationToken = default);
    Task<VisualStoreResult> RecordVisualFailureAsync(VisualIndexCandidate candidate, string modelVersion, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedVisualAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredVisualEmbedding>> ReadVisualEmbeddingsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> GetVisualResultsAsync(IReadOnlyList<VisualEmbeddingMatch> matches, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaIndexCandidate>> GetPendingMediaAsync(IReadOnlyCollection<string> supportedExtensions, string modelVersion, int limit = 4, CancellationToken cancellationToken = default);
    Task<bool> StoreMediaTranscriptAsync(MediaTranscriptDocument document, CancellationToken cancellationToken = default);
    Task<bool> RecordMediaFailureAsync(MediaIndexCandidate candidate, string modelVersion, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedMediaAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchMediaAsync(string query, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SmartCollectionSummary>> GetSmartCollectionSummariesAsync(DateTime utcNow, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> GetSmartCollectionResultsAsync(SmartCollectionKind kind, string? query = null, int limit = 500, DateTime? utcNow = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DuplicateHashCandidate>> GetPendingDuplicateHashesAsync(DuplicateHashKind hashKind, int limit = 8, CancellationToken cancellationToken = default);
    Task<bool> StoreDuplicateHashAsync(DuplicateHashResult result, CancellationToken cancellationToken = default);
    Task<bool> RecordDuplicateHashFailureAsync(DuplicateHashCandidate candidate, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedDuplicateHashesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DuplicateGroup>> GetDuplicateGroupsAsync(int limit = 200, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrganizerCandidate>> GetOrganizerCandidatesAsync(string rootPath, int limit = 5_000, CancellationToken cancellationToken = default);
    Task CreateOrganizerOperationAsync(OrganizerOperation operation, CancellationToken cancellationToken = default);
    Task UpdateOrganizerOperationStatusAsync(Guid operationId, OrganizerOperationStatus status, string? errorCode = null, CancellationToken cancellationToken = default);
    Task UpdateOrganizerMoveStatusAsync(Guid operationId, int ordinal, OrganizerMoveStatus status, string? errorCode = null, CancellationToken cancellationToken = default);
    Task<OrganizerOperation?> GetOrganizerOperationAsync(Guid operationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrganizerOperation>> GetOrganizerOperationsAsync(int limit = 20, CancellationToken cancellationToken = default);
    Task<long> CountAsync(long? rootId = null, CancellationToken cancellationToken = default);
    Task<long> GetFullScanCountAsync(long rootId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IndexedEntrySnapshot>> ReadSnapshotAsync(long rootId, CancellationToken cancellationToken = default);
}

public interface IIndexInitializationProgressSource
{
    event EventHandler<IndexInitializationProgress>? InitializationProgressChanged;
}
