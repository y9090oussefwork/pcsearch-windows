using DocumentFormat.OpenXml;
using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using PCSearch.Content;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace PCSearch.Content.Tests;

public sealed class ContentExtractionTests
{
    private readonly LocalContentExtractor _extractor = new();

    [Fact]
    public async Task ExtractsUnicodeTextAndSafeHtmlWithCharacterLimit()
    {
        using var folder = new TemporaryFolder();
        string textPath = Path.Combine(folder.Path, "notes.txt");
        await File.WriteAllTextAsync(textPath, "تقرير محلي 😀 café");
        Assert.Equal("تقرير محلي 😀 café", await _extractor.ExtractAsync(textPath, 100));

        string utf16Path = Path.Combine(folder.Path, "utf16.txt");
        await File.WriteAllTextAsync(utf16Path, "mixed مرحبا encoding", Encoding.Unicode);
        Assert.Equal("mixed مرحبا encoding", await _extractor.ExtractAsync(utf16Path, 100));

        string htmlPath = Path.Combine(folder.Path, "page.html");
        await File.WriteAllTextAsync(htmlPath, "<main>Quarterly &amp; local <b>search</b></main><script>secretScriptToken</script>");
        string html = await _extractor.ExtractAsync(htmlPath, 24);
        Assert.Equal("Quarterly & local searc", html);
        Assert.DoesNotContain("secretScriptToken", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractsDocxXlsxPptxAndPdf()
    {
        using var folder = new TemporaryFolder();
        string docx = Path.Combine(folder.Path, "sample.docx");
        CreateWord(docx, "word-phase-three-token");
        string xlsx = Path.Combine(folder.Path, "sample.xlsx");
        CreateSpreadsheet(xlsx, "sheet-phase-three-token");
        string pptx = Path.Combine(folder.Path, "sample.pptx");
        CreatePresentation(pptx, "slide-phase-three-token");
        string pdf = Path.Combine(folder.Path, "sample.pdf");
        CreatePdf(pdf, "pdf-phase-three-token");
        string[] paths = [docx, xlsx, pptx, pdf];
        Dictionary<string, string> hashesBefore = paths.ToDictionary(path => path, ComputeHash, StringComparer.Ordinal);

        Assert.Contains("word-phase-three-token", await _extractor.ExtractAsync(docx, 10_000), StringComparison.Ordinal);
        Assert.Contains("sheet-phase-three-token", await _extractor.ExtractAsync(xlsx, 10_000), StringComparison.Ordinal);
        Assert.Contains("slide-phase-three-token", await _extractor.ExtractAsync(pptx, 10_000), StringComparison.Ordinal);
        Assert.Contains("pdf-phase-three-token", await _extractor.ExtractAsync(pdf, 10_000), StringComparison.Ordinal);
        Assert.All(paths, path => Assert.Equal(hashesBefore[path], ComputeHash(path)));
    }

    [Fact]
    public async Task WorkerIsIsolatedAndReturnsBoundedFailuresWithoutCrashingCaller()
    {
        using var folder = new TemporaryFolder();
        string worker = FindWorker();
        string textPath = Path.Combine(folder.Path, "bounded.txt");
        await File.WriteAllTextAsync(textPath, new string('a', 100));
        await using var boundedClient = new ContentWorkerClient(new ContentIndexingOptions(
            worker,
            MaximumFileBytes: 1024,
            MaximumExtractedCharacters: 32,
            ExtractionTimeout: TimeSpan.FromSeconds(10),
            MaximumConcurrency: 1));

        ContentWorkerResponse bounded = await boundedClient.ExtractAsync(textPath);
        Assert.True(bounded.Success);
        Assert.Equal(32, bounded.Text?.Length);

        string corruptPdf = Path.Combine(folder.Path, "corrupt.pdf");
        await File.WriteAllTextAsync(corruptPdf, "not a pdf");
        ContentWorkerResponse corrupt = await boundedClient.ExtractAsync(corruptPdf);
        Assert.False(corrupt.Success);
        Assert.Equal("corrupt_or_unsupported", corrupt.ErrorCode);

        await using var sizeClient = new ContentWorkerClient(new ContentIndexingOptions(
            worker,
            MaximumFileBytes: 2,
            MaximumExtractedCharacters: 32,
            ExtractionTimeout: TimeSpan.FromSeconds(10),
            MaximumConcurrency: 1));
        ContentWorkerResponse tooLarge = await sizeClient.ExtractAsync(textPath);
        Assert.False(tooLarge.Success);
        Assert.Equal("file_too_large", tooLarge.ErrorCode);
    }

    private static void CreateWord(string path, string value)
    {
        using WordprocessingDocument document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        MainDocumentPart part = document.AddMainDocumentPart();
        part.Document = new Document(new Body(new Paragraph(new DocumentFormat.OpenXml.Wordprocessing.Run(new WText(value)))));
        part.Document.Save();
    }

    private static void CreateSpreadsheet(string path, string value)
    {
        using SpreadsheetDocument document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        WorkbookPart workbookPart = document.AddWorkbookPart();
        workbookPart.Workbook = new Workbook();
        WorksheetPart worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
        worksheetPart.Worksheet = new Worksheet(new SheetData(
            new Row(new Cell { DataType = CellValues.InlineString, InlineString = new InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(value)) })));
        var sheets = workbookPart.Workbook.AppendChild(new Sheets());
        sheets.Append(new Sheet { Id = workbookPart.GetIdOfPart(worksheetPart), SheetId = 1U, Name = "Local" });
        workbookPart.Workbook.Save();
    }

    private static void CreatePresentation(string path, string value)
    {
        using PresentationDocument document = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        PresentationPart presentationPart = document.AddPresentationPart();
        presentationPart.Presentation = new P.Presentation();
        SlidePart slidePart = presentationPart.AddNewPart<SlidePart>();
        var shapeTree = new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(new A.TransformGroup(
                new A.Offset { X = 0, Y = 0 },
                new A.Extents { Cx = 0, Cy = 0 },
                new A.ChildOffset { X = 0, Y = 0 },
                new A.ChildExtents { Cx = 0, Cy = 0 })),
            new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 2U, Name = "Text" },
                    new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                    new P.ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(),
                new P.TextBody(
                    new A.BodyProperties(),
                    new A.ListStyle(),
                    new A.Paragraph(new A.Run(new A.Text(value))))));
        slidePart.Slide = new P.Slide(new P.CommonSlideData(shapeTree));
        string relationshipId = presentationPart.GetIdOfPart(slidePart);
        presentationPart.Presentation.Append(new P.SlideIdList(new P.SlideId { Id = 256U, RelationshipId = relationshipId }));
        presentationPart.Presentation.Save();
    }

    private static void CreatePdf(string path, string value)
    {
        using var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfPageBuilder page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddText(value, 12, new PdfPoint(50, 750), font);
        File.WriteAllBytes(path, builder.Build());
    }

    private static string FindWorker()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        string path = Path.Combine(directory.FullName, "src", "PCSearch.ContentWorker", "bin", "Debug", "net10.0-windows", "PCSearch.ContentWorker.exe");
        Assert.True(File.Exists(path), $"Content worker was not built at {path}.");
        return path;
    }

    private static string ComputeHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.ContentTests", Guid.NewGuid().ToString("N"));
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
