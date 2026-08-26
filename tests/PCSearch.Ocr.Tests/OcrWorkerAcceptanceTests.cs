using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PCSearch.Ocr;

namespace PCSearch.Ocr.Tests;

public sealed class OcrWorkerAcceptanceTests
{
    [Fact(Timeout = 90_000)]
    public async Task RecognizesArabicEnglishAndMixedScreenshotsWithoutChangingSources()
    {
        using var folder = new TemporaryFolder();
        string english = Path.Combine(folder.Path, "english-screenshot.png");
        string arabic = Path.Combine(folder.Path, "arabic-screenshot.png");
        string mixed = Path.Combine(folder.Path, "mixed-screenshot.png");
        CreateScreenshot(english, ["ELECTRICITY INVOICE 2026", "Account Number 482761", "Total Amount 735 EGP"]);
        CreateScreenshot(arabic, ["فاتورة الكهرباء ٢٠٢٦", "رقم الحساب ٤٨٢٧٦١", "الإجمالي ٧٣٥ جنيه"], rightToLeft: true);
        CreateMixedScreenshot(mixed);
        Dictionary<string, string> originalHashes = new[] { english, arabic, mixed }
            .ToDictionary(path => path, Sha256, StringComparer.OrdinalIgnoreCase);

        await using var client = CreateClient();
        OcrWorkerResponse englishResult = await client.ExtractAsync(english);
        OcrWorkerResponse arabicResult = await client.ExtractAsync(arabic);
        OcrWorkerResponse mixedResult = await client.ExtractAsync(mixed);

        Assert.True(englishResult.Success, englishResult.Message ?? englishResult.ErrorCode);
        Assert.Contains("ELECTRICITY", englishResult.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("482761", englishResult.Text, StringComparison.Ordinal);
        Assert.True(arabicResult.Success, arabicResult.Message ?? arabicResult.ErrorCode);
        Assert.Contains("فاتورة", arabicResult.Text, StringComparison.Ordinal);
        Assert.Contains("الكهرباء", arabicResult.Text, StringComparison.Ordinal);
        Assert.True(mixedResult.Success, mixedResult.Message ?? mixedResult.ErrorCode);
        Assert.Contains("PCSearch", mixedResult.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("فاتورة", mixedResult.Text, StringComparison.Ordinal);
        Assert.All(originalHashes, pair => Assert.Equal(pair.Value, Sha256(pair.Key)));
    }

    [Fact(Timeout = 90_000)]
    public async Task RecognizesImageOnlyScannedPdfWithoutChangingIt()
    {
        using var folder = new TemporaryFolder();
        string image = Path.Combine(folder.Path, "scanned-page.png");
        string pdf = Path.Combine(folder.Path, "scanned-document.pdf");
        CreateScreenshot(image, ["SCANNED DOCUMENT 927451", "Archive Reference OMEGA", "Offline OCR Acceptance"]);
        CreateImageOnlyPdf(image, pdf);
        string originalHash = Sha256(pdf);

        await using var client = CreateClient();
        OcrWorkerResponse result = await client.ExtractAsync(pdf);

        Assert.True(result.Success, result.Message ?? result.ErrorCode);
        Assert.Equal(1, result.PagesProcessed);
        Assert.Contains("SCANNED", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("927451", result.Text, StringComparison.Ordinal);
        Assert.Equal(originalHash, Sha256(pdf));
    }

    [Fact(Timeout = 90_000)]
    public async Task SkipsLikelyPhotoAndRecoversAfterCorruptInput()
    {
        using var folder = new TemporaryFolder();
        string photo = Path.Combine(folder.Path, "holiday.jpg");
        string corrupt = Path.Combine(folder.Path, "corrupt.png");
        string valid = Path.Combine(folder.Path, "recovery-screenshot.png");
        CreatePhotographicJpeg(photo);
        await File.WriteAllBytesAsync(corrupt, [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03]);
        CreateScreenshot(valid, ["WORKER RECOVERY TOKEN 864209"]);

        await using var client = CreateClient();
        OcrWorkerResponse skipped = await client.ExtractAsync(photo);
        OcrWorkerResponse failed = await client.ExtractAsync(corrupt);
        OcrWorkerResponse recovered = await client.ExtractAsync(valid);

        Assert.True(skipped.Skipped);
        Assert.Equal("likely_photo", skipped.ErrorCode);
        Assert.False(failed.Success);
        Assert.Equal("invalid_image", failed.ErrorCode);
        Assert.True(recovered.Success, recovered.Message ?? recovered.ErrorCode);
        Assert.Contains("864209", recovered.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OcrSettingPersistsOfflineAndRecoversFromInvalidJson()
    {
        using var folder = new TemporaryFolder();
        string path = Path.Combine(folder.Path, "ocr-settings.json");
        using var store = new JsonOcrSettingsStore(path);
        Assert.True((await store.LoadAsync()).Enabled);
        await store.SaveAsync(new OcrSettings(false));
        Assert.False((await store.LoadAsync()).Enabled);

        await File.WriteAllTextAsync(path, "{not-json", Encoding.UTF8);
        Assert.True((await store.LoadAsync()).Enabled);
    }

    private static OcrWorkerClient CreateClient()
    {
        string root = FindRepositoryRoot();
        string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string worker = Path.Combine(root, "src", "PCSearch.OcrWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.OcrWorker.dll");
        string dotnet = Path.Combine(root, ".tools", "dotnet", "dotnet.exe");
        string tessdata = Path.Combine(root, "models", "ocr", "tessdata");
        Assert.True(File.Exists(worker), $"Missing test OCR worker: {worker}");
        Assert.True(File.Exists(dotnet), $"Missing repository .NET host: {dotnet}");
        return new OcrWorkerClient(new OcrIndexingOptions(
            worker,
            tessdata,
            ExtractionTimeout: TimeSpan.FromSeconds(30),
            WorkerHostPath: dotnet));
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private static void CreateScreenshot(string path, IReadOnlyList<string> lines, bool rightToLeft = false)
    {
        using var bitmap = new Bitmap(2000, 900, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font(rightToLeft ? "Tahoma" : "Arial", 92, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.Black);
        using var format = new StringFormat
        {
            Alignment = rightToLeft ? StringAlignment.Far : StringAlignment.Near,
            FormatFlags = rightToLeft ? StringFormatFlags.DirectionRightToLeft : 0,
        };
        for (int index = 0; index < lines.Count; index++)
        {
            var rectangle = new RectangleF(100, 90 + index * 240, 1800, 190);
            graphics.DrawString(lines[index], font, brush, rectangle, format);
        }

        bitmap.Save(path, ImageFormat.Png);
    }

    private static void CreateMixedScreenshot(string path)
    {
        using var bitmap = new Bitmap(2000, 900, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var arabicFont = new Font("Tahoma", 92, FontStyle.Bold, GraphicsUnit.Pixel);
        using var englishFont = new Font("Arial", 82, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.Black);
        using var rtl = new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.DirectionRightToLeft };
        graphics.DrawString("فاتورة الكهرباء", arabicFont, brush, new RectangleF(100, 80, 1800, 190), rtl);
        graphics.DrawString("PCSearch Invoice 2026", englishFont, brush, new RectangleF(100, 340, 1800, 170));
        graphics.DrawString("Account 482761", englishFont, brush, new RectangleF(100, 570, 1800, 170));
        bitmap.Save(path, ImageFormat.Png);
    }

    private static void CreatePhotographicJpeg(string path)
    {
        using var bitmap = new Bitmap(1200, 800, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        using var brush = new LinearGradientBrush(
            new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            Color.FromArgb(22, 94, 210),
            Color.FromArgb(235, 92, 35),
            35f);
        graphics.FillRectangle(brush, 0, 0, bitmap.Width, bitmap.Height);
        using var sun = new SolidBrush(Color.FromArgb(245, 205, 25));
        graphics.FillEllipse(sun, 830, 90, 210, 210);
        bitmap.Save(path, ImageFormat.Jpeg);
    }

    private static void CreateImageOnlyPdf(string imagePath, string pdfPath)
    {
        byte[] jpeg;
        int width;
        int height;
        using (Image image = Image.FromFile(imagePath))
        {
            width = image.Width;
            height = image.Height;
            using var memory = new MemoryStream();
            image.Save(memory, ImageFormat.Jpeg);
            jpeg = memory.ToArray();
        }

        const int pageWidth = 900;
        const int pageHeight = 405;
        byte[] content = Encoding.ASCII.GetBytes($"q\n{pageWidth} 0 0 {pageHeight} 0 0 cm\n/Im0 Do\nQ\n");
        var objects = new byte[5][];
        objects[0] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>");
        objects[1] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        objects[2] = Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWidth} {pageHeight}] /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>");
        objects[3] = Combine(
            Encoding.ASCII.GetBytes($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n"),
            jpeg,
            Encoding.ASCII.GetBytes("\nendstream"));
        objects[4] = Combine(
            Encoding.ASCII.GetBytes($"<< /Length {content.Length} >>\nstream\n"),
            content,
            Encoding.ASCII.GetBytes("endstream"));

        using var output = new MemoryStream();
        WriteAscii(output, "%PDF-1.4\n%PCSearch\n");
        var offsets = new List<long> { 0 };
        for (int index = 0; index < objects.Length; index++)
        {
            offsets.Add(output.Position);
            WriteAscii(output, $"{index + 1} 0 obj\n");
            output.Write(objects[index]);
            WriteAscii(output, "\nendobj\n");
        }

        long xref = output.Position;
        WriteAscii(output, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets.Skip(1))
        {
            WriteAscii(output, $"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        }

        WriteAscii(output, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(pdfPath, output.ToArray());
    }

    private static byte[] Combine(params byte[][] parts)
    {
        byte[] result = new byte[parts.Sum(part => part.Length)];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }

    private static void WriteAscii(Stream stream, string value) => stream.Write(Encoding.ASCII.GetBytes(value));

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.OcrTests", Guid.NewGuid().ToString("N"));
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
