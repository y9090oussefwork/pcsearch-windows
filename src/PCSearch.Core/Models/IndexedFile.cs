namespace PCSearch.Core.Models;

public sealed record IndexedFile(
    long Id,
    long RootId,
    string Name,
    string FullPath,
    string Extension,
    long Size,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    DateTime LastSeenUtc,
    FileAttributes Attributes,
    bool IsDirectory);
