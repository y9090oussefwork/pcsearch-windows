using PCSearch.VectorSearch;

namespace PCSearch.Visual;

public static class LocalVisualCapabilities
{
    public const string ModelId = "google/siglip2-base-patch32-256";
    public const string ExportId = "onnx-community/siglip2-base-patch32-256-ONNX";
    public const string ModelRevision = "7efccb86b5b6601bfe9e14326e1c11b40b68d44c";
    public const string Version = "siglip2-base-patch32-256-int8-v1";
    public const int Dimensions = 768;
    public const int ImageSize = 256;
    public const int MaximumTokens = 64;
    public const int MaximumRequestCharacters = 2_048;
    public const long MaximumSourceBytes = 100L * 1024 * 1024;
    public const string TextModelFileName = "text_model_int8.onnx";
    public const string VisionModelFileName = "vision_model_int8.onnx";
    public const string TokenizerFileName = "tokenizer.model";
    public const string TextModelSha256 = "A65F51BA64196B88B58566DE1AC8DCC09437701C02094606DA70FAD27723FBB7";
    public const string VisionModelSha256 = "2E0AA5748E1A018696F6E088753DBDA1C5E596687D9B4193D18E32CB9E08B518";
    public const string TokenizerSha256 = "61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2";
}

public enum VisualEmbeddingKind
{
    Text,
    Image,
}

public sealed record VisualWorkerRequest(
    VisualEmbeddingKind Kind,
    string? Text = null,
    string? ImagePath = null,
    long ExpectedSize = 0,
    long ExpectedModifiedUtcTicks = 0);

public sealed record VisualWorkerResponse(
    bool Success,
    float[]? Embedding,
    string ModelVersion,
    int InputUnits = 0,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record VisualIndexingOptions(
    string WorkerExecutablePath,
    string TextModelPath,
    string VisionModelPath,
    string TokenizerPath,
    string VectorIndexPath,
    TimeSpan? InferenceTimeout = null,
    TimeSpan? BackgroundRateLimit = null,
    TimeSpan? WorkerIdleTimeout = null,
    string? WorkerHostPath = null,
    int WorkerThreads = 2,
    VectorSearchBackend VectorBackend = VectorSearchBackend.ExistingHnsw,
    VectorIndexAlgorithm VectorAlgorithm = VectorIndexAlgorithm.Hnsw)
{
    public TimeSpan EffectiveInferenceTimeout => InferenceTimeout ?? TimeSpan.FromMinutes(2);
    public TimeSpan EffectiveBackgroundRateLimit => BackgroundRateLimit ?? TimeSpan.FromMilliseconds(250);
    public TimeSpan EffectiveWorkerIdleTimeout => WorkerIdleTimeout ?? TimeSpan.FromSeconds(30);
    public int EffectiveWorkerThreads => Math.Clamp(WorkerThreads, 1, 4);
}
