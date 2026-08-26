namespace PCSearch.Core.Models;

public enum SmartCollectionKind
{
    AllFiles,
    Documents,
    Images,
    Screenshots,
    Videos,
    Audio,
    Code,
    Archives,
    Installers,
    Recent,
    LargeFiles,
    OldLargeFiles,
    Duplicates,
    OfflineDrives,
    Unsorted,
}

public sealed record SmartCollectionSummary(
    SmartCollectionKind Kind,
    long ItemCount,
    long TotalBytes,
    long ReclaimableBytes = 0);

public enum DuplicateHashKind
{
    Quick,
    Full,
}

public sealed record DuplicateHashCandidate(
    string ContentKey,
    string FullPath,
    long Size,
    DateTime ModifiedUtc,
    DuplicateHashKind HashKind);

public sealed record DuplicateHashResult(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    DuplicateHashKind HashKind,
    string Hash,
    DateTime ProcessedUtc);

public sealed record DuplicateGroup(
    string FullHash,
    long FileSize,
    int PhysicalCopyCount,
    long ReclaimableBytes,
    IReadOnlyList<SearchResult> Locations);
