using PCSearch.Core.Models;

namespace PCSearch.Core.Services;

public interface IFaceIndexStore
{
    Task<IReadOnlyList<FaceIndexCandidate>> GetPendingFacesAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string modelVersion,
        IReadOnlyCollection<string> includedFolders,
        IReadOnlyCollection<string> excludedFolders,
        int limit = 8,
        CancellationToken cancellationToken = default);

    Task<FaceStoreResult> StoreFaceEmbeddingsAsync(FaceEmbeddingDocument document, CancellationToken cancellationToken = default);
    Task<FaceStoreResult> RecordFaceFailureAsync(FaceIndexCandidate candidate, string modelVersion, string errorCode, CancellationToken cancellationToken = default);
    Task<int> CleanupOrphanedFacesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredFaceEmbedding>> ReadFaceEmbeddingsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FaceSearchResult>> GetFaceResultsAsync(IReadOnlyList<FaceEmbeddingMatch> matches, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForFileAsync(long fileId, CancellationToken cancellationToken = default);
    Task DeleteAllFaceDataAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PeopleCluster>> GetPeopleClustersAsync(CancellationToken cancellationToken = default);
    Task ReplacePeopleClustersAsync(IReadOnlyList<PeopleClusterUpdate> clusters, CancellationToken cancellationToken = default);
    Task SetPeopleClusterLabelAsync(long clusterId, string? label, CancellationToken cancellationToken = default);
    Task ClearPeopleClusterLabelsAsync(CancellationToken cancellationToken = default);
}
