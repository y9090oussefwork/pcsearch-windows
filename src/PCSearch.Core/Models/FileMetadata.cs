namespace PCSearch.Core.Models;

public sealed record FileMetadata(
    string Name,
    string FullPath,
    string NormalizedName,
    string NormalizedPath,
    string Extension,
    long Size,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    DateTime LastSeenUtc,
    FileAttributes Attributes,
    bool IsDirectory,
    string? FileReference = null,
    string? ParentFileReference = null,
    bool ContentNeedsReindex = false,
    bool OcrNeedsReindex = false,
    bool EmbeddingNeedsReindex = false);
