using System.Security.Cryptography;
using System.Text;

namespace PCSearch.Semantic;

public sealed record SemanticTextChunk(int Ordinal, int StartCharacter, int EndCharacter, string Text);

public static class SemanticChunker
{
    public const int DefaultMaximumCharacters = 1_200;
    public const int DefaultOverlapCharacters = 160;
    public const int MaximumChunksPerDocument = 256;

    public static IReadOnlyList<SemanticTextChunk> Split(
        string text,
        int maximumCharacters = DefaultMaximumCharacters,
        int overlapCharacters = DefaultOverlapCharacters)
    {
        ArgumentNullException.ThrowIfNull(text);
        maximumCharacters = Math.Clamp(maximumCharacters, 256, 4_096);
        overlapCharacters = Math.Clamp(overlapCharacters, 0, maximumCharacters / 3);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        var chunks = new List<SemanticTextChunk>();
        int start = 0;
        while (start < normalized.Length && chunks.Count < MaximumChunksPerDocument)
        {
            int maximumEnd = Math.Min(normalized.Length, start + maximumCharacters);
            int end = maximumEnd;
            if (maximumEnd < normalized.Length)
            {
                int minimumBoundary = start + (maximumCharacters * 3 / 5);
                int boundary = FindPreferredBoundary(normalized, minimumBoundary, maximumEnd);
                if (boundary > start)
                {
                    end = boundary;
                }
            }

            int trimmedStart = start;
            while (trimmedStart < end && char.IsWhiteSpace(normalized[trimmedStart]))
            {
                trimmedStart++;
            }

            int trimmedEnd = end;
            while (trimmedEnd > trimmedStart && char.IsWhiteSpace(normalized[trimmedEnd - 1]))
            {
                trimmedEnd--;
            }

            if (trimmedEnd > trimmedStart)
            {
                chunks.Add(new SemanticTextChunk(
                    chunks.Count,
                    trimmedStart,
                    trimmedEnd,
                    normalized[trimmedStart..trimmedEnd]));
            }

            if (end >= normalized.Length)
            {
                break;
            }

            int next = Math.Max(start + 1, end - overlapCharacters);
            while (next < end && !char.IsWhiteSpace(normalized[next]))
            {
                next++;
            }

            start = next < end ? next : end;
        }

        return chunks;
    }

    public static string ComputeTextHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static int FindPreferredBoundary(string text, int minimum, int maximum)
    {
        for (int index = maximum - 1; index >= minimum; index--)
        {
            char character = text[index];
            if (character == '\n')
            {
                return index + 1;
            }

            if (character is '.' or '!' or '?' or '؟' or '。' or '！' or '？')
            {
                return index + 1;
            }
        }

        for (int index = maximum - 1; index >= minimum; index--)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                return index + 1;
            }
        }

        return maximum;
    }
}
