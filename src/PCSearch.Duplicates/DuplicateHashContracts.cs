using PCSearch.Core.Models;

namespace PCSearch.Duplicates;

public static class DuplicateHashCapabilities
{
    public const string Version = "sha256-tiered-v1";
    public const int SampleBytes = 64 * 1024;
}

public sealed record DuplicateHashWorkerRequest(
    string Path,
    DuplicateHashKind Kind,
    long ExpectedSize,
    long ExpectedModifiedUtcTicks);

public sealed record DuplicateHashWorkerResponse(
    bool Success,
    string? Hash,
    long BytesRead,
    string Version,
    string? ErrorCode = null,
    string? ErrorMessage = null);
