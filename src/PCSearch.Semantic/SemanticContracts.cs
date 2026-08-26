namespace PCSearch.Semantic;

public static class LocalSemanticCapabilities
{
    public const string ModelId = "intfloat/multilingual-e5-small";
    public const string ModelRevision = "0e60b8d9d2166d80387f86e3b48ec9ced55f4d15";
    public const string Version = "multilingual-e5-small-qint8-v1";
    public const int Dimensions = 384;
    public const int MaximumTokens = 512;
    public const int MaximumRequestCharacters = 64_000;
    public const string ModelFileName = "model_qint8_avx512_vnni.onnx";
    public const string TokenizerFileName = "sentencepiece.bpe.model";
    public const string ModelSha256 = "DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88";
    public const string TokenizerSha256 = "CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865";
}

public enum SemanticEmbeddingKind
{
    Query,
    Passage,
}

public sealed record SemanticWorkerRequest(
    SemanticEmbeddingKind Kind,
    string Text,
    int MaximumTokens = LocalSemanticCapabilities.MaximumTokens);

public sealed record SemanticWorkerResponse(
    bool Success,
    float[]? Embedding,
    int TokenCount,
    string ModelVersion,
    string? ErrorCode = null,
    string? ErrorMessage = null);
