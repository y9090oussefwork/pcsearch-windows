namespace PCSearch.Core.Models;

public sealed record ContentIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    string Extension,
    long Size,
    DateTime ModifiedUtc,
    bool RequiresExtraction);

public sealed record ExtractedContent(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string ExtractorVersion,
    string Text);

public sealed record OcrIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    string Extension,
    long Size,
    DateTime ModifiedUtc,
    bool RequiresExtraction);

public sealed record ExtractedOcrContent(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string OcrVersion,
    string Text,
    int PagesProcessed);
