namespace PCSearch.Core.Models;

public sealed record MediaIndexCandidate(
    long FileId,
    string ContentKey,
    string FullPath,
    long Size,
    DateTime ModifiedUtc);

public sealed record MediaTranscriptSegment(
    TimeSpan Start,
    TimeSpan End,
    string Text);

public sealed record MediaTranscriptDocument(
    string ContentKey,
    long SourceSize,
    DateTime SourceModifiedUtc,
    string ModelVersion,
    TimeSpan Duration,
    IReadOnlyList<MediaTranscriptSegment> Segments);
