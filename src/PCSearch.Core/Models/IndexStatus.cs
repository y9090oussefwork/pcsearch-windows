namespace PCSearch.Core.Models;

public sealed record IndexStatus(
    string? ActiveRoot,
    long IndexedFiles,
    bool IsIndexing,
    bool IsWatching,
    string? LastError = null,
    VolumeIndexState SynchronizationState = VolumeIndexState.NotIndexed,
    long PendingChanges = 0,
    DateTime? LastSynchronizedUtc = null,
    bool IsIncrementalRecoveryAvailable = false,
    IReadOnlyList<string>? ActiveRoots = null);
