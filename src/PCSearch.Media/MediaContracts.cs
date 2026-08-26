namespace PCSearch.Media;

public static class LocalMediaCapabilities
{
    public const string ModelId = "ggerganov/whisper.cpp/ggml-tiny-q5_1.bin";
    public const string ModelRevision = "5359861c739e955e79d9a303bcbc70fb988958b1";
    public const string Version = "whisper-tiny-q5_1-v1";
    public const string ModelFileName = "ggml-tiny-q5_1.bin";
    public const string ModelSha256 = "818710568DA3CA15689E31A743197B520007872FF9576237BDA97BD1B469C3D7";
    public const long MaximumSourceBytes = 4L * 1024 * 1024 * 1024;
    public const int MaximumDurationSeconds = 4 * 60 * 60;
    public const int MaximumSegments = 20_000;
    public const int MaximumTranscriptCharacters = 2_000_000;
}

public sealed record MediaWorkerRequest(
    string SourcePath,
    long ExpectedSize,
    long ExpectedModifiedUtcTicks);

public sealed record MediaWorkerSegment(int StartMilliseconds, int EndMilliseconds, string Text);

public sealed record MediaWorkerResponse(
    bool Success,
    IReadOnlyList<MediaWorkerSegment>? Segments,
    int DurationMilliseconds,
    string ModelVersion,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record MediaIndexingOptions(
    string WorkerExecutablePath,
    string ModelPath,
    TimeSpan? InferenceTimeout = null,
    TimeSpan? BackgroundRateLimit = null,
    TimeSpan? WorkerIdleTimeout = null,
    string? WorkerHostPath = null,
    int WorkerThreads = 2)
{
    public TimeSpan EffectiveInferenceTimeout => InferenceTimeout ?? TimeSpan.FromMinutes(30);
    public TimeSpan EffectiveBackgroundRateLimit => BackgroundRateLimit ?? TimeSpan.FromMilliseconds(500);
    public TimeSpan EffectiveWorkerIdleTimeout => WorkerIdleTimeout ?? TimeSpan.FromMinutes(2);
    public int EffectiveWorkerThreads => Math.Clamp(WorkerThreads, 1, 4);
}
