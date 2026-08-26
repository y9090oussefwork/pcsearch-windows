namespace PCSearch.Core.Models;

public sealed record FaceIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    long Size,
    DateTime ModifiedUtc);

public sealed record FaceBounds(float X, float Y, float Width, float Height);

public sealed record DetectedFaceEmbedding(
    int Ordinal,
    FaceBounds Bounds,
    float Confidence,
    float[] Embedding);

public sealed record FaceEmbeddingDocument(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string ModelVersion,
    IReadOnlyList<DetectedFaceEmbedding> Faces);

public sealed record StoredFaceEmbedding(
    long Id,
    long DocumentId,
    string ContentKey,
    int Ordinal,
    FaceBounds Bounds,
    float Confidence,
    float[] Embedding);

public sealed record FaceStoreResult(
    bool Stored,
    IReadOnlyList<long> RemovedFaceIds,
    IReadOnlyList<StoredFaceEmbedding> AddedFaces);

public sealed record FaceEmbeddingMatch(long FaceId, float Similarity);

public sealed record FaceSearchResult(
    SearchResult File,
    long FaceId,
    FaceBounds Bounds,
    float Similarity);

public sealed record PeopleCluster(
    long Id,
    string DisplayName,
    string? UserLabel,
    int FaceCount,
    int PhotoCount,
    IReadOnlyList<long> FaceIds);

public sealed record PeopleClusterUpdate(
    long? PreviousClusterId,
    IReadOnlyList<long> FaceIds);
