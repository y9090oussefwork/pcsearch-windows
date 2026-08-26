using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.App;

internal sealed class NonOwningFaceIndexStore(IFaceIndexStore inner) : IFaceIndexStore
{
    public Task<IReadOnlyList<FaceIndexCandidate>> GetPendingFacesAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string modelVersion,
        IReadOnlyCollection<string> includedFolders,
        IReadOnlyCollection<string> excludedFolders,
        int limit = 8,
        CancellationToken cancellationToken = default) =>
        inner.GetPendingFacesAsync(
            supportedExtensions,
            modelVersion,
            includedFolders,
            excludedFolders,
            limit,
            cancellationToken);

    public Task<FaceStoreResult> StoreFaceEmbeddingsAsync(
        FaceEmbeddingDocument document,
        CancellationToken cancellationToken = default) =>
        inner.StoreFaceEmbeddingsAsync(document, cancellationToken);

    public Task<FaceStoreResult> RecordFaceFailureAsync(
        FaceIndexCandidate candidate,
        string modelVersion,
        string errorCode,
        CancellationToken cancellationToken = default) =>
        inner.RecordFaceFailureAsync(candidate, modelVersion, errorCode, cancellationToken);

    public Task<int> CleanupOrphanedFacesAsync(CancellationToken cancellationToken = default) =>
        inner.CleanupOrphanedFacesAsync(cancellationToken);

    public Task<IReadOnlyList<StoredFaceEmbedding>> ReadFaceEmbeddingsAsync(CancellationToken cancellationToken = default) =>
        inner.ReadFaceEmbeddingsAsync(cancellationToken);

    public Task<IReadOnlyList<FaceSearchResult>> GetFaceResultsAsync(
        IReadOnlyList<FaceEmbeddingMatch> matches,
        int limit = 100,
        CancellationToken cancellationToken = default) =>
        inner.GetFaceResultsAsync(matches, limit, cancellationToken);

    public Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForFileAsync(
        long fileId,
        CancellationToken cancellationToken = default) =>
        inner.GetFacesForFileAsync(fileId, cancellationToken);

    public Task DeleteAllFaceDataAsync(CancellationToken cancellationToken = default) =>
        inner.DeleteAllFaceDataAsync(cancellationToken);

    public Task<IReadOnlyList<PeopleCluster>> GetPeopleClustersAsync(CancellationToken cancellationToken = default) =>
        inner.GetPeopleClustersAsync(cancellationToken);

    public Task ReplacePeopleClustersAsync(
        IReadOnlyList<PeopleClusterUpdate> clusters,
        CancellationToken cancellationToken = default) =>
        inner.ReplacePeopleClustersAsync(clusters, cancellationToken);

    public Task SetPeopleClusterLabelAsync(
        long clusterId,
        string? label,
        CancellationToken cancellationToken = default) =>
        inner.SetPeopleClusterLabelAsync(clusterId, label, cancellationToken);

    public Task ClearPeopleClusterLabelsAsync(CancellationToken cancellationToken = default) =>
        inner.ClearPeopleClusterLabelsAsync(cancellationToken);
}
