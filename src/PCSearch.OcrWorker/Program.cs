using System.Globalization;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PDFtoImage;
using PCSearch.Ocr;
using SkiaSharp;
using Tesseract;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] arguments)
{
    Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT", "1");
    Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "1");
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
    {
        return 3;
    }

    string tessdataPath = Path.GetFullPath(ReadValue(arguments, "--tessdata") ?? "tessdata");
    long maximumFileBytes = ParseLong(ReadValue(arguments, "--max-file-bytes"), 64L * 1024 * 1024);
    int maximumCharacters = checked((int)ParseLong(ReadValue(arguments, "--max-characters"), 2_000_000));
    int maximumPdfPages = checked((int)ParseLong(ReadValue(arguments, "--max-pdf-pages"), 20));
    int pdfDpi = checked((int)ParseLong(ReadValue(arguments, "--pdf-dpi"), 220));

    if (!HasModels(tessdataPath))
    {
        Console.Error.WriteLine("The bundled ara and eng OCR models are missing.");
        return 4;
    }

    try
    {
        using var engine = new TesseractEngine(tessdataPath, "ara+eng", EngineMode.LstmOnly);
        engine.DefaultPageSegMode = PageSegMode.Auto;
        engine.SetVariable("user_defined_dpi", pdfDpi.ToString(CultureInfo.InvariantCulture));

        if (arguments.Contains("--serve", StringComparer.OrdinalIgnoreCase))
        {
            return await RunServerAsync(
                engine,
                maximumFileBytes,
                maximumCharacters,
                maximumPdfPages,
                pdfDpi,
                jsonOptions).ConfigureAwait(false);
        }

        string path = ReadValue(arguments, "--path") ?? throw new ArgumentException("A source path is required.");
        OcrWorkerResponse response = Extract(engine, path, maximumFileBytes, maximumCharacters, maximumPdfPages, pdfDpi);
        await Console.Out.WriteAsync(JsonSerializer.Serialize(response, jsonOptions)).ConfigureAwait(false);
        return response.Success ? 0 : 2;
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        Console.Error.WriteLine(Limit(exception.Message));
        return 5;
    }
}

static async Task<int> RunServerAsync(
    TesseractEngine engine,
    long maximumFileBytes,
    int maximumCharacters,
    int maximumPdfPages,
    int pdfDpi,
    JsonSerializerOptions jsonOptions)
{
    while (true)
    {
        string? line;
        try
        {
            line = await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return 0;
        }

        if (line is null)
        {
            return 0;
        }

        OcrWorkerResponse response;
        try
        {
            OcrWorkerRequest request = JsonSerializer.Deserialize<OcrWorkerRequest>(line, jsonOptions)
                ?? throw new JsonException("The request was empty.");
            response = Extract(engine, request.Path, maximumFileBytes, maximumCharacters, maximumPdfPages, pdfDpi);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            response = Failure("invalid_request", Limit(exception.Message));
        }

        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, jsonOptions)).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }
}

static OcrWorkerResponse Extract(
    TesseractEngine engine,
    string path,
    long maximumFileBytes,
    int maximumCharacters,
    int maximumPdfPages,
    int pdfDpi)
{
    try
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists)
        {
            return Failure("file_missing", "The source file no longer exists.");
        }

        if (file.Length < 0 || file.Length > maximumFileBytes)
        {
            return Skipped("file_too_large", "The source exceeds the configured OCR limit.");
        }

        string extension = file.Extension.ToUpperInvariant();
        if (!LocalOcrCapabilities.Supports(extension))
        {
            return Skipped("unsupported_type", "This source type is not enabled for OCR.");
        }

        if (extension is ".JPG" or ".JPEG")
        {
            ImagePreflight preflight = InspectImage(file.FullName);
            if (!preflight.Valid)
            {
                return Failure(preflight.ErrorCode ?? "invalid_image", "The image could not be decoded safely.");
            }

            if (!preflight.LikelyContainsText && !HasDocumentNameHint(file.Name))
            {
                return Skipped("likely_photo", "The JPEG appears photographic rather than text-oriented.");
            }
        }

        return extension == ".PDF"
            ? ExtractPdf(engine, file.FullName, maximumCharacters, maximumPdfPages, pdfDpi)
            : ExtractImage(engine, file.FullName, maximumCharacters);
    }
    catch (UnauthorizedAccessException exception)
    {
        return Failure("access_denied", Limit(exception.Message));
    }
    catch (IOException exception)
    {
        return Failure("io_error", Limit(exception.Message));
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        return Failure("corrupt_or_unsupported", Limit(exception.Message));
    }
}

static OcrWorkerResponse ExtractImage(TesseractEngine engine, string path, int maximumCharacters)
{
    ImagePreflight preflight = InspectImage(path);
    if (!preflight.Valid)
    {
        return Failure(preflight.ErrorCode ?? "invalid_image", "The image could not be decoded safely.");
    }

    using Pix image = Pix.LoadFromFile(path);
    string text = Recognize(engine, image, maximumCharacters);
    return Success(text, 1);
}

static OcrWorkerResponse ExtractPdf(
    TesseractEngine engine,
    string path,
    int maximumCharacters,
    int maximumPdfPages,
    int pdfDpi)
{
    int totalPages;
    using (FileStream countStream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        totalPages = Conversion.GetPageCount(countStream, leaveOpen: false);
    }
    int pageLimit = Math.Min(Math.Max(totalPages, 0), Math.Clamp(maximumPdfPages, 1, 100));
    if (pageLimit == 0)
    {
        return Skipped("empty_pdf", "The PDF does not contain any pages.");
    }

    var text = new StringBuilder(Math.Min(maximumCharacters, 256 * 1024));
    var options = new RenderOptions(Dpi: Math.Clamp(pdfDpi, 120, 300), Grayscale: true);
    int processed = 0;
    for (int pageIndex = 0; pageIndex < pageLimit && text.Length < maximumCharacters; pageIndex++)
    {
        using FileStream pageStream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using SKBitmap bitmap = Conversion.ToImage(pageStream, new Index(pageIndex), leaveOpen: false, options: options);
        if ((long)bitmap.Width * bitmap.Height > 20_000_000)
        {
            return Failure("render_too_large", "A rendered PDF page exceeds the OCR pixel limit.");
        }

        using SKImage encodedImage = SKImage.FromBitmap(bitmap);
        using SKData encoded = encodedImage.Encode(SKEncodedImageFormat.Png, 100);
        using Pix pix = Pix.LoadFromMemory(encoded.ToArray());
        string pageText = Recognize(engine, pix, maximumCharacters - text.Length);
        if (!string.IsNullOrWhiteSpace(pageText))
        {
            if (text.Length > 0)
            {
                text.AppendLine();
            }

            AppendBounded(text, pageText, maximumCharacters);
        }

        processed++;
    }

    return Success(text.ToString(), processed);
}

static string Recognize(TesseractEngine engine, Pix image, int maximumCharacters)
{
    using Page page = engine.Process(image, PageSegMode.Auto);
    return NormalizeText(page.GetText(), maximumCharacters);
}

static ImagePreflight InspectImage(string path)
{
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using SKCodec? codec = SKCodec.Create(stream);
    if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
    {
        return new ImagePreflight(false, false, "invalid_image");
    }

    long pixels = (long)codec.Info.Width * codec.Info.Height;
    if (pixels > 20_000_000)
    {
        return new ImagePreflight(false, false, "image_pixel_limit");
    }

    stream.Position = 0;
    using SKBitmap? bitmap = SKBitmap.Decode(stream);
    if (bitmap is null)
    {
        return new ImagePreflight(false, false, "invalid_image");
    }

    int stride = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height) / 160);
    long samples = 0;
    long paleOrDark = 0;
    long lowSaturation = 0;
    long edges = 0;
    for (int y = 0; y < bitmap.Height; y += stride)
    {
        int previousLuma = -1;
        for (int x = 0; x < bitmap.Width; x += stride)
        {
            SKColor color = bitmap.GetPixel(x, y);
            int max = Math.Max(color.Red, Math.Max(color.Green, color.Blue));
            int min = Math.Min(color.Red, Math.Min(color.Green, color.Blue));
            int luma = (color.Red * 299 + color.Green * 587 + color.Blue * 114) / 1000;
            if (luma >= 205 || luma <= 55)
            {
                paleOrDark++;
            }

            if (max - min <= 34)
            {
                lowSaturation++;
            }

            if (previousLuma >= 0 && Math.Abs(luma - previousLuma) >= 38)
            {
                edges++;
            }

            previousLuma = luma;
            samples++;
        }
    }

    double neutralRatio = samples == 0 ? 0 : (double)lowSaturation / samples;
    double contrastRatio = samples == 0 ? 0 : (double)paleOrDark / samples;
    double edgeRatio = samples == 0 ? 0 : (double)edges / samples;
    bool likelyContainsText = neutralRatio >= 0.50
        && contrastRatio >= 0.42
        && edgeRatio is >= 0.008 and <= 0.45;
    return new ImagePreflight(true, likelyContainsText, null);
}

static bool HasDocumentNameHint(string fileName)
{
    string normalized = fileName.ToLowerInvariant();
    return normalized.Contains("screenshot", StringComparison.Ordinal)
        || normalized.Contains("screen shot", StringComparison.Ordinal)
        || normalized.Contains("scan", StringComparison.Ordinal)
        || normalized.Contains("document", StringComparison.Ordinal)
        || normalized.Contains("invoice", StringComparison.Ordinal)
        || normalized.Contains("receipt", StringComparison.Ordinal)
        || normalized.Contains("bill", StringComparison.Ordinal)
        || normalized.Contains("paper", StringComparison.Ordinal)
        || normalized.Contains("لقطة", StringComparison.Ordinal)
        || normalized.Contains("شاشة", StringComparison.Ordinal)
        || normalized.Contains("مسح", StringComparison.Ordinal)
        || normalized.Contains("مستند", StringComparison.Ordinal)
        || normalized.Contains("فاتور", StringComparison.Ordinal)
        || normalized.Contains("إيصال", StringComparison.Ordinal)
        || normalized.Contains("ايصال", StringComparison.Ordinal);
}

static string NormalizeText(string value, int maximumCharacters)
{
    if (maximumCharacters <= 0 || string.IsNullOrWhiteSpace(value))
    {
        return string.Empty;
    }

    var result = new StringBuilder(Math.Min(value.Length, maximumCharacters));
    bool previousSpace = false;
    int consecutiveNewlines = 0;
    foreach (char character in value)
    {
        char current = character switch
        {
            '\r' => '\n',
            '\t' => ' ',
            '\uE000' or '\uE001' => ' ',
            _ => character,
        };
        if (char.IsControl(current) && current != '\n')
        {
            continue;
        }

        if (current == '\n')
        {
            if (consecutiveNewlines >= 1 || result.Length == 0)
            {
                continue;
            }

            result.AppendLine();
            previousSpace = false;
            consecutiveNewlines++;
        }
        else if (char.IsWhiteSpace(current))
        {
            if (!previousSpace && result.Length > 0)
            {
                result.Append(' ');
            }

            previousSpace = true;
        }
        else
        {
            result.Append(current);
            previousSpace = false;
            consecutiveNewlines = 0;
        }

        if (result.Length >= maximumCharacters)
        {
            break;
        }
    }

    return result.ToString().Trim();
}

static void AppendBounded(StringBuilder target, string value, int maximumCharacters)
{
    int available = maximumCharacters - target.Length;
    if (available > 0)
    {
        target.Append(value.AsSpan(0, Math.Min(value.Length, available)));
    }
}

static bool HasModels(string path) =>
    File.Exists(Path.Combine(path, "ara.traineddata"))
    && File.Exists(Path.Combine(path, "eng.traineddata"));

static string? ReadValue(IReadOnlyList<string> arguments, string name)
{
    for (int index = 0; index + 1 < arguments.Count; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}

static long ParseLong(string? value, long fallback) =>
    long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) && parsed > 0 ? parsed : fallback;

static OcrWorkerResponse Success(string text, int pagesProcessed) =>
    new(true, false, text, null, null, LocalOcrCapabilities.Version, pagesProcessed);

static OcrWorkerResponse Failure(string code, string? message) =>
    new(false, false, null, code, message, LocalOcrCapabilities.Version, 0);

static OcrWorkerResponse Skipped(string code, string? message) =>
    new(false, true, null, code, message, LocalOcrCapabilities.Version, 0);

static string Limit(string value) => value[..Math.Min(value.Length, 512)];

internal sealed record ImagePreflight(bool Valid, bool LikelyContainsText, string? ErrorCode);
