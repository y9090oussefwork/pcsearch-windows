namespace PCSearch.Core.Models;

public sealed record VisualIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    long Size,
    DateTime ModifiedUtc);

public sealed record VisualEmbeddingDocument(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string ModelVersion,
    float[] Embedding);

public sealed record StoredVisualEmbedding(
    long Id,
    string ContentKey,
    float[] Embedding);

public sealed record VisualStoreResult(
    bool Stored,
    long? RemovedEmbeddingId,
    StoredVisualEmbedding? AddedEmbedding);

public sealed record VisualEmbeddingMatch(long EmbeddingId, float Similarity);
