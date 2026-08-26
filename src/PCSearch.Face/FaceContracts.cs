using PCSearch.Core.Models;
using PCSearch.VectorSearch;

namespace PCSearch.Face;

public static class LocalFaceCapabilities
{
    public const string Version = "yunet-2023mar+intel-face-reid-0095-fp16-v1";
    public const int Dimensions = 256;
    public const int MaximumFacesPerImage = 256;
    public const int MaximumDecodeDimension = 1600;
    public const long MaximumSourceBytes = 100L * 1024 * 1024;
    public const string DetectorFileName = "face_detection_yunet_2023mar.onnx";
    public const string DetectorSha256 = "8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4";
    public const string RecognizerFileName = "face-reidentification-retail-0095.onnx";
    public const string RecognizerSha256 = "FD81418F780D45D7AF042C9DE400CC49EE0225D277CD4604AC5593C2FEFEA5BE";
    public const float DefaultSearchThreshold = 0.60f;
    public const float DefaultClusteringThreshold = 0.63f;
}

public enum FaceIndexScope { Off, SelectedFolders, AllIndexedImages }
public enum FaceQueueState { Disabled, Idle, Processing, Paused, Error }

public sealed record FaceQueueStatus(FaceQueueState State, string? CurrentFileName = null,
    long CompletedThisSession = 0, string? LastErrorCode = null);

public sealed record FaceWorkerRequest(string ImagePath, long ExpectedSize, long ExpectedModifiedUtcTicks);
public sealed record FaceWorkerResponse(bool Success, IReadOnlyList<DetectedFaceEmbedding> Faces,
    string ModelVersion, string? ErrorCode = null, string? ErrorMessage = null);

public sealed record FaceIndexingOptions(
    string WorkerExecutablePath,
    string DetectorModelPath,
    string RecognizerModelPath,
    string VectorIndexPath,
    TimeSpan? InferenceTimeout = null,
    TimeSpan? BackgroundRateLimit = null,
    TimeSpan? WorkerIdleTimeout = null,
    string? WorkerHostPath = null,
    int WorkerThreads = 1,
    VectorSearchBackend VectorBackend = VectorSearchBackend.ExistingHnsw,
    VectorIndexAlgorithm VectorAlgorithm = VectorIndexAlgorithm.Hnsw)
{
    public TimeSpan EffectiveInferenceTimeout => InferenceTimeout ?? TimeSpan.FromMinutes(2);
    public TimeSpan EffectiveBackgroundRateLimit => BackgroundRateLimit ?? TimeSpan.FromMilliseconds(500);
    public TimeSpan EffectiveWorkerIdleTimeout => WorkerIdleTimeout ?? TimeSpan.FromSeconds(45);
    public int EffectiveWorkerThreads => Math.Clamp(WorkerThreads, 1, 2);
}
