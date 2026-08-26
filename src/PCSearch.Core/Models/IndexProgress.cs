namespace PCSearch.Core.Models;

public sealed record IndexProgress(
    string RootPath,
    long Discovered,
    long Indexed,
    long Skipped,
    bool IsComplete,
    string? CurrentPath = null,
    long CompletedDirectories = 0,
    long PendingDirectories = 0,
    bool IsResumed = false,
    double ItemsPerSecond = 0,
    long? EstimatedTotal = null,
    TimeSpan? EstimatedRemaining = null);
