namespace PCSearch.Core.Models;

public enum VolumeIndexState
{
    NotIndexed,
    InitialIndexing,
    Ready,
    CatchingUp,
    ReconciliationRequired,
    Reconciling,
    Offline,
    Error,
    Paused,
}

public enum IndexScanSessionState
{
    Running,
    Paused,
}

public sealed record IndexScanSession(
    long RootId,
    long ScanVersion,
    IndexScanSessionState State,
    bool UserPaused,
    bool IsResumed,
    long Discovered,
    long Indexed,
    long Skipped,
    long CompletedDirectories,
    long PendingDirectories,
    long KnownItemCount,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    JournalSnapshot? Baseline);

public sealed record IndexScanResult(
    long ScanVersion,
    JournalSnapshot? Baseline,
    bool Resumed);

public enum JournalAvailability
{
    Available,
    UnsupportedFileSystem,
    JournalUnavailable,
    ServiceUnavailable,
    AccessDenied,
}

public sealed record VolumeDescriptor(
    string StableVolumeId,
    string VolumeGuid,
    string FileSystem,
    string SerialNumber,
    string CurrentMountPath,
    string Label,
    bool IsReady,
    bool IsRemovable,
    bool IsSystem,
    bool SupportsUsn);

public sealed record IndexedVolume(
    long Id,
    VolumeDescriptor Descriptor,
    bool IsOnline,
    VolumeIndexState IndexState,
    ulong? JournalId,
    long? LastObservedUsn,
    DateTime? LastReconciliationUtc);

public sealed record JournalSnapshot(
    JournalAvailability Availability,
    ulong JournalId,
    long FirstUsn,
    long NextUsn,
    long LowestValidUsn,
    string? Diagnostic = null)
{
    public bool IsAvailable => Availability == JournalAvailability.Available;
}

public sealed record JournalChange(
    ulong FileReferenceNumber,
    ulong ParentFileReferenceNumber,
    long Usn,
    uint Reason,
    FileAttributes Attributes,
    string? ResolvedPath);

public sealed record JournalBatch(
    ulong JournalId,
    long StartUsn,
    long NextUsn,
    IReadOnlyList<JournalChange> Changes);

public sealed record FileIdentity(
    string FileReference,
    string? ParentFileReference,
    string VolumeSerialNumber);

public sealed record RootSynchronizationState(
    long RootId,
    long VolumeId,
    ulong? JournalId,
    long? LastProcessedUsn,
    DateTime? LastCheckpointUtc,
    VolumeIndexState State,
    bool LastSessionClean,
    long FullScanCount,
    long JournalBatchCount);

public enum IndexMutationKind
{
    Upsert,
    DeleteIdentity,
}

public sealed record IndexMutation(
    IndexMutationKind Kind,
    string FileReference,
    FileMetadata? Metadata = null);

public sealed record IncrementalSyncResult(
    bool UsedJournal,
    bool RequiresReconciliation,
    long RecordsRead,
    long MutationsApplied,
    long FinalUsn,
    string? Reason = null);

public sealed record JournalServiceRequest(
    string Operation,
    VolumeDescriptor Volume,
    string RootPath,
    ulong JournalId = 0,
    long StartUsn = 0,
    int MaxRecords = 32768,
    int ProtocolVersion = JournalProtocolVersion.Current);

public static class JournalProtocolVersion
{
    public const int Current = 1;
}

public sealed record JournalServiceResponse(
    JournalSnapshot? Snapshot = null,
    JournalBatch? Batch = null,
    string? Error = null);

public sealed record IndexedEntrySnapshot(
    string Name,
    string FullPath,
    string NormalizedPath,
    long Size,
    DateTime ModifiedUtc,
    bool IsDirectory,
    string? FileReference);

public sealed record IndexVerificationReport(
    IReadOnlyList<string> MissingPaths,
    IReadOnlyList<string> ExtraPaths,
    IReadOnlyList<string> WrongMetadataPaths,
    IReadOnlyList<string> DuplicatePaths)
{
    public bool IsConsistent =>
        MissingPaths.Count == 0
        && ExtraPaths.Count == 0
        && WrongMetadataPaths.Count == 0
        && DuplicatePaths.Count == 0;
}
