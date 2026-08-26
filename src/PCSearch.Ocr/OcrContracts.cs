namespace PCSearch.Ocr;

public static class LocalOcrCapabilities
{
    public const string Version = "tesseract-fast-ara-eng-87416418-1";

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".PNG", ".JPG", ".JPEG", ".BMP", ".TIF", ".TIFF", ".PDF",
    };

    public static IReadOnlyCollection<string> Extensions => SupportedExtensions;

    public static bool Supports(string extension) =>
        SupportedExtensions.Contains(extension.StartsWith('.') ? extension : $".{extension}");
}

public sealed record OcrWorkerRequest(string Path);

public sealed record OcrWorkerResponse(
    bool Success,
    bool Skipped,
    string? Text,
    string? ErrorCode,
    string? Message,
    string OcrVersion,
    int PagesProcessed);

public enum OcrQueueState
{
    Disabled,
    Idle,
    Processing,
    Paused,
}

public sealed record OcrQueueStatus(
    OcrQueueState State,
    string? CurrentFileName = null,
    long CompletedThisSession = 0,
    string? LastErrorCode = null);

