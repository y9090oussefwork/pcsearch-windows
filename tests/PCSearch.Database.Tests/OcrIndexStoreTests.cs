using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class OcrIndexStoreTests
{
    private static readonly string[] SupportedExtensions = [".PNG", ".JPG", ".PDF"];

    [Fact]
    public async Task OcrTextIsSearchableWithOcrMatchKindAndContentIsPreserved()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow;
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "scan.png", 3200, modified, ocrDirty: true));
        await store.CompleteScanAsync(root.Id, scan);

        OcrIndexCandidate candidate = Assert.Single(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
        Assert.True(await store.StoreExtractedOcrAsync(new ExtractedOcrContent(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            "ocr-v1",
            "فاتورة الكهرباء account 482761 mixed-language-token",
            1)));

        SearchResult arabic = Assert.Single(await store.SearchAsync("الكهرباء"));
        Assert.Equal(SearchMatchKind.Ocr, arabic.MatchKind);
        Assert.NotNull(arabic.Snippet);
        Assert.Contains(SearchSnippetMarkers.MatchStart, arabic.Snippet);
        Assert.Equal(SearchMatchKind.Ocr, Assert.Single(await store.SearchAsync("mixed-language-token")).MatchKind);

        Assert.True(await store.StoreExtractedContentAsync(new ExtractedContent(
            candidate.ContentKey,
            candidate.Size,
            candidate.ModifiedUtc,
            "content-v1",
            "ordinary-content-token")));
        Assert.Equal(SearchMatchKind.Content, Assert.Single(await store.SearchAsync("ordinary-content-token")).MatchKind);
        Assert.Equal(SearchMatchKind.Ocr, Assert.Single(await store.SearchAsync("482761")).MatchKind);
    }

    [Fact]
    public async Task OcrFingerprintRejectsStaleResultsAndStableRenameReusesCurrentText()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        var descriptor = new VolumeDescriptor("ocr-volume", "ocr-guid", "NTFS", "9876", folder.Path, "OCR", true, false, false, true);
        IndexedVolume volume = await store.UpsertVolumeAsync(descriptor);
        IndexRoot root = await store.GetOrCreateRootForVolumeAsync(Path.Combine(folder.Path, "files"), volume.Id, folder.Path);
        DateTime modified = DateTime.UtcNow.AddMinutes(-2);
        long scan = await store.BeginScanAsync(root.Id);
        FileMetadata original = Metadata(root.Path, "before.png", 100, modified, ocrDirty: true) with { FileReference = "0000000000000C4A" };
        await store.UpsertAsync(root.Id, scan, original);
        await store.CompleteScanAsync(root.Id, scan);
        OcrIndexCandidate stale = Assert.Single(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));

        DateTime changed = modified.AddMinutes(1);
        await store.UpsertAsync(root.Id, scan, original with
        {
            Size = 200,
            ModifiedUtc = changed,
            OcrNeedsReindex = true,
        });
        Assert.False(await store.StoreExtractedOcrAsync(new ExtractedOcrContent(
            stale.ContentKey, stale.Size, stale.ModifiedUtc, "ocr-v1", "stale-ocr-token", 1)));
        Assert.Empty(await store.SearchAsync("stale-ocr-token"));

        OcrIndexCandidate current = Assert.Single(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
        Assert.True(await store.StoreExtractedOcrAsync(new ExtractedOcrContent(
            current.ContentKey, current.Size, current.ModifiedUtc, "ocr-v1", "identity-ocr-token", 1)));
        FileMetadata renamed = Metadata(root.Path, "after.png", 200, changed, ocrDirty: false) with { FileReference = original.FileReference };
        await store.ApplyJournalBatchAsync(
            root.Id,
            volume.Id,
            1,
            100,
            [new IndexMutation(IndexMutationKind.Upsert, original.FileReference!, renamed)]);

        SearchResult result = Assert.Single(await store.SearchAsync("identity-ocr-token"));
        Assert.Equal("after.png", result.Name);
        Assert.Empty(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
    }

    [Fact]
    public async Task OcrFailureClearsOnlyOcrBodyAndDoesNotRetryUnchangedSource()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(Path.Combine(folder.Path, "files"));
        DateTime modified = DateTime.UtcNow;
        long scan = await store.BeginScanAsync(root.Id);
        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "failure.png", 500, modified, ocrDirty: true));
        await store.CompleteScanAsync(root.Id, scan);
        OcrIndexCandidate candidate = Assert.Single(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
        await store.StoreExtractedContentAsync(new ExtractedContent(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "content-v1", "preserved-content-token"));
        await store.StoreExtractedOcrAsync(new ExtractedOcrContent(
            candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, "ocr-v1", "removed-ocr-token", 1));

        await store.UpsertAsync(root.Id, scan, Metadata(root.Path, "failure.png", 501, modified.AddSeconds(1), ocrDirty: true));
        OcrIndexCandidate changed = Assert.Single(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
        Assert.True(await store.RecordOcrResultAsync(changed, "ocr-v1", 2, "corrupt_or_unsupported"));

        Assert.Empty(await store.SearchAsync("removed-ocr-token"));
        Assert.Single(await store.SearchAsync("preserved-content-token"));
        Assert.Empty(await store.GetPendingOcrAsync(SupportedExtensions, "ocr-v1"));
    }

    private static FileMetadata Metadata(string directory, string name, long size, DateTime modified, bool ocrDirty)
    {
        string path = Path.Combine(directory, name);
        return new FileMetadata(
            name,
            path,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(path),
            Path.GetExtension(name).ToUpperInvariant(),
            size,
            modified,
            modified,
            DateTime.UtcNow,
            FileAttributes.Normal,
            false,
            OcrNeedsReindex: ocrDirty);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.OcrDatabaseTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
