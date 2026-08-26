namespace PCSearch.Core.Models;

public sealed record SemanticIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    long Size,
    DateTime ModifiedUtc,
    string SourceText,
    string? ExistingSourceTextHash,
    bool RequiresEmbedding);

public sealed record SemanticChunkInput(
    int Ordinal,
    int StartCharacter,
    int EndCharacter,
    string Text,
    float[] Embedding);

public sealed record SemanticEmbeddingDocument(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string SourceTextHash,
    string ModelVersion,
    IReadOnlyList<SemanticChunkInput> Chunks);

public sealed record StoredSemanticChunk(
    long Id,
    string ContentKey,
    int Ordinal,
    string Text,
    float[] Embedding);

public sealed record SemanticStoreResult(
    bool Stored,
    IReadOnlyList<long> RemovedChunkIds,
    IReadOnlyList<StoredSemanticChunk> AddedChunks);

public sealed record SemanticChunkMatch(long ChunkId, float Similarity);
