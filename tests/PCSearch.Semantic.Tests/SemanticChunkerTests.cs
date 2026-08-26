using PCSearch.Semantic;

namespace PCSearch.Semantic.Tests;

public sealed class SemanticChunkerTests
{
    [Fact]
    public void SplitPreservesArabicAndEnglishWithBoundedOverlap()
    {
        string paragraph = "تقرير الطاقة الشمسية للمنازل. Solar energy planning for local homes. ";
        string text = string.Concat(Enumerable.Repeat(paragraph, 30));

        IReadOnlyList<SemanticTextChunk> chunks = SemanticChunker.Split(text, 320, 80);

        Assert.InRange(chunks.Count, 5, SemanticChunker.MaximumChunksPerDocument);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Text.Length, 1, 320));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(static chunk => chunk.Ordinal));
        Assert.All(chunks, chunk => Assert.Equal(chunk.Text, text.Trim()[chunk.StartCharacter..chunk.EndCharacter]));
        Assert.All(chunks.Zip(chunks.Skip(1)), pair => Assert.True(pair.Second.StartCharacter < pair.First.EndCharacter));
    }

    [Fact]
    public void SplitHandlesEmptyLongUnbrokenAndCrLfText()
    {
        Assert.Empty(SemanticChunker.Split(" \r\n "));

        string text = new string('x', 2_000) + "\r\nنهاية";
        IReadOnlyList<SemanticTextChunk> chunks = SemanticChunker.Split(text, 256, 40);

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Text.Length, 1, 256));
        Assert.Contains("نهاية", chunks[^1].Text, StringComparison.Ordinal);
        Assert.Equal(SemanticChunker.ComputeTextHash(text), SemanticChunker.ComputeTextHash(text));
    }
}
