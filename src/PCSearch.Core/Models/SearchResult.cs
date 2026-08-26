namespace PCSearch.Core.Models;

public sealed record SearchResult(
    long Id,
    string Name,
    string FullPath,
    string Extension,
    long Size,
    DateTime ModifiedUtc,
    bool IsDirectory,
    int Rank,
    bool IsOffline = false,
    string? Snippet = null,
    SearchMatchKind MatchKind = SearchMatchKind.Metadata,
    TimeSpan? MatchTimestamp = null);

public enum SearchMatchKind
{
    Metadata,
    Content,
    Ocr,
    Semantic,
    Visual,
    Media,
}

public static class SearchSnippetMarkers
{
    public const char MatchStart = '\uE000';
    public const char MatchEnd = '\uE001';
}
