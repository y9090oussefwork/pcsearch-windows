using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DrawingText = DocumentFormat.OpenXml.Drawing.Text;
using UglyToad.PdfPig;

namespace PCSearch.Content;

public interface IContentExtractor
{
    bool Supports(string extension);
    Task<string> ExtractAsync(string path, int maximumCharacters, CancellationToken cancellationToken = default);
}

public sealed class LocalContentExtractor : IContentExtractor
{
    public const string Version = "fulltext-1";
    private static readonly Regex ScriptAndStyle = new(
        "<(script|style)\\b[^>]*>.*?</\\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly Regex HtmlTags = new(
        "<[^>]+>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".TXT", ".MD", ".MARKDOWN", ".CSV", ".TSV", ".JSON", ".JSONL", ".XML", ".YAML", ".YML",
        ".INI", ".CFG", ".CONF", ".CONFIG", ".LOG", ".SQL", ".CS", ".VB", ".FS", ".CPP", ".C",
        ".H", ".HPP", ".JAVA", ".KT", ".KTS", ".JS", ".JSX", ".TS", ".TSX", ".CSS", ".SCSS",
        ".LESS", ".HTML", ".HTM", ".XHTML", ".PY", ".PS1", ".BAT", ".CMD", ".SH", ".RS", ".GO",
        ".PHP", ".RB", ".SWIFT", ".DART", ".TOML", ".PROPERTIES", ".ENV",
    };
    private static readonly HashSet<string> SupportedExtensions = new(PlainTextExtensions, StringComparer.OrdinalIgnoreCase)
    {
        ".DOCX", ".XLSX", ".PPTX", ".PDF",
    };

    public static IReadOnlyCollection<string> Extensions => SupportedExtensions;

    public bool Supports(string extension) => SupportedExtensions.Contains(NormalizeExtension(extension));

    public async Task<string> ExtractAsync(string path, int maximumCharacters, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCharacters, 1);

        string fullPath = Path.GetFullPath(path);
        string extension = NormalizeExtension(Path.GetExtension(fullPath));
        if (!Supports(extension))
        {
            throw new NotSupportedException($"The file type '{extension}' is not supported for full-text extraction.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (PlainTextExtensions.Contains(extension))
        {
            bool isHtml = extension is ".HTML" or ".HTM" or ".XHTML";
            int readLimit = isHtml ? (int)Math.Min((long)maximumCharacters * 8, int.MaxValue) : maximumCharacters;
            string text = await ReadTextAsync(fullPath, readLimit, cancellationToken).ConfigureAwait(false);
            return isHtml ? ConvertHtmlToText(text, maximumCharacters) : text;
        }

        return extension switch
        {
            ".DOCX" => ExtractWord(fullPath, maximumCharacters, cancellationToken),
            ".XLSX" => ExtractSpreadsheet(fullPath, maximumCharacters, cancellationToken),
            ".PPTX" => ExtractPresentation(fullPath, maximumCharacters, cancellationToken),
            ".PDF" => ExtractPdf(fullPath, maximumCharacters, cancellationToken),
            _ => throw new NotSupportedException($"The file type '{extension}' is not supported for full-text extraction."),
        };
    }

    private static async Task<string> ReadTextAsync(string path, int maximumCharacters, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, false), true, 64 * 1024, false);
        char[] buffer = new char[Math.Min(64 * 1024, maximumCharacters)];
        var result = new StringBuilder(Math.Min(maximumCharacters, 256 * 1024));
        while (result.Length < maximumCharacters)
        {
            int requested = Math.Min(buffer.Length, maximumCharacters - result.Length);
            int read = await reader.ReadAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            result.Append(buffer, 0, read);
        }

        return result.ToString();
    }

    private static string ConvertHtmlToText(string html, int maximumCharacters)
    {
        string withoutExecutableText = ScriptAndStyle.Replace(html, " ");
        string withoutTags = HtmlTags.Replace(withoutExecutableText, " ");
        string decoded = WebUtility.HtmlDecode(withoutTags);
        return CollapseWhitespace(decoded, maximumCharacters);
    }

    private static string ExtractWord(string path, int maximumCharacters, CancellationToken cancellationToken)
    {
        using WordprocessingDocument document = WordprocessingDocument.Open(path, false);
        string text = document.MainDocumentPart?.Document?.Body?.InnerText ?? string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        return Limit(text, maximumCharacters);
    }

    private static string ExtractSpreadsheet(string path, int maximumCharacters, CancellationToken cancellationToken)
    {
        using SpreadsheetDocument document = SpreadsheetDocument.Open(path, false);
        var result = new StringBuilder(Math.Min(maximumCharacters, 256 * 1024));
        SharedStringTable? sharedStrings = document.WorkbookPart?.SharedStringTablePart?.SharedStringTable;
        if (document.WorkbookPart is null)
        {
            return string.Empty;
        }

        foreach (WorksheetPart worksheet in document.WorkbookPart.WorksheetParts)
        {
            foreach (Cell cell in worksheet.Worksheet?.Descendants<Cell>() ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                string value = cell.InnerText;
                if (cell.DataType?.Value == CellValues.SharedString
                    && sharedStrings is not null
                    && int.TryParse(value, out int sharedStringIndex)
                    && sharedStringIndex >= 0
                    && sharedStringIndex < sharedStrings.ChildElements.Count)
                {
                    value = sharedStrings.ChildElements[sharedStringIndex].InnerText;
                }

                AppendBounded(result, value, maximumCharacters);
                if (result.Length >= maximumCharacters)
                {
                    return result.ToString();
                }
            }
        }

        return result.ToString();
    }

    private static string ExtractPresentation(string path, int maximumCharacters, CancellationToken cancellationToken)
    {
        using PresentationDocument document = PresentationDocument.Open(path, false);
        var result = new StringBuilder(Math.Min(maximumCharacters, 256 * 1024));
        if (document.PresentationPart is null)
        {
            return string.Empty;
        }

        foreach (SlidePart slide in document.PresentationPart.SlideParts)
        {
            foreach (DrawingText text in slide.Slide?.Descendants<DrawingText>() ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                AppendBounded(result, text.Text, maximumCharacters);
                if (result.Length >= maximumCharacters)
                {
                    return result.ToString();
                }
            }
        }

        return result.ToString();
    }

    private static string ExtractPdf(string path, int maximumCharacters, CancellationToken cancellationToken)
    {
        using PdfDocument document = PdfDocument.Open(path);
        var result = new StringBuilder(Math.Min(maximumCharacters, 256 * 1024));
        foreach (UglyToad.PdfPig.Content.Page page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendBounded(result, page.Text, maximumCharacters);
            if (result.Length >= maximumCharacters)
            {
                break;
            }
        }

        return result.ToString();
    }

    private static void AppendBounded(StringBuilder target, string? value, int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(value) || target.Length >= maximumCharacters)
        {
            return;
        }

        if (target.Length > 0)
        {
            target.AppendLine();
        }

        int available = maximumCharacters - target.Length;
        target.Append(value.AsSpan(0, Math.Min(value.Length, available)));
    }

    private static string CollapseWhitespace(string value, int maximumCharacters)
    {
        var result = new StringBuilder(Math.Min(value.Length, maximumCharacters));
        bool previousWhitespace = false;
        foreach (char character in value)
        {
            bool whitespace = char.IsWhiteSpace(character);
            if (!whitespace || !previousWhitespace)
            {
                result.Append(whitespace ? ' ' : character);
                if (result.Length >= maximumCharacters)
                {
                    break;
                }
            }

            previousWhitespace = whitespace;
        }

        return result.ToString().Trim();
    }

    private static string Limit(string value, int maximumCharacters) =>
        value.Length <= maximumCharacters ? value : value[..maximumCharacters];

    private static string NormalizeExtension(string extension) =>
        extension.StartsWith('.') ? extension.ToUpperInvariant() : $".{extension.ToUpperInvariant()}";
}

public sealed record ContentWorkerResponse(
    bool Success,
    string? Text,
    string? ErrorCode,
    string? Message,
    string ExtractorVersion);

public sealed record ContentWorkerRequest(string Path);
