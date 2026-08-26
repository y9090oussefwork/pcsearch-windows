namespace PCSearch.Core.Models;

public enum OrganizerOperationStatus
{
    Prepared,
    Applying,
    Applied,
    PartiallyApplied,
    Undoing,
    Undone,
    PartiallyUndone,
    Failed,
}

public enum OrganizerMoveStatus
{
    Prepared,
    Applied,
    Undone,
    Failed,
    Skipped,
}

public sealed record OrganizerCandidate(
    long FileId,
    string ContentKey,
    string Name,
    string FullPath,
    string Extension,
    long Size,
    DateTime ModifiedUtc,
    FileAttributes Attributes,
    string? VerifiedFullHash = null);

public sealed record OrganizerOperationItem(
    Guid OperationId,
    int Ordinal,
    string OriginalPath,
    string NewPath,
    DateTime TimestampUtc,
    string IdentityHash,
    long SourceSize,
    DateTime SourceModifiedUtc,
    OrganizerMoveStatus Status,
    string? ErrorCode = null);

public sealed record OrganizerOperation(
    Guid OperationId,
    string RootPath,
    DateTime CreatedUtc,
    OrganizerOperationStatus Status,
    IReadOnlyList<OrganizerOperationItem> Items,
    string? ErrorCode = null);
