using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Security.Cryptography;
using System.Text.Json;
using PCSearch.Ocr;

string root = FindRepositoryRoot();
string configuration = args.Contains("--debug", StringComparer.OrdinalIgnoreCase) ? "Debug" : "Release";
string worker = Path.Combine(root, "src", "PCSearch.OcrWorker", "bin", configuration, "net10.0-windows", "win-x64", "PCSearch.OcrWorker.dll");
string dotnet = Path.Combine(root, ".tools", "dotnet", "dotnet.exe");
string tessdata = Path.Combine(root, "models", "ocr", "tessdata");
string work = Path.Combine(Path.GetTempPath(), "PCSearch.OcrBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
try
{
    var inputs = new List<(string Path, string Hash)>();
    for (int index = 0; index < 16; index++)
    {
        string path = Path.Combine(work, $"benchmark-screenshot-{index:D2}.png");
        CreateScreenshot(path, index);
        inputs.Add((path, Sha256(path)));
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = dotnet,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(worker)!,
    };
    startInfo.ArgumentList.Add(worker);
    startInfo.ArgumentList.Add("--serve");
    startInfo.ArgumentList.Add("--tessdata");
    startInfo.ArgumentList.Add(tessdata);
    startInfo.ArgumentList.Add("--max-file-bytes");
    startInfo.ArgumentList.Add((64L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
    startInfo.ArgumentList.Add("--max-characters");
    startInfo.ArgumentList.Add("2000000");
    startInfo.ArgumentList.Add("--max-pdf-pages");
    startInfo.ArgumentList.Add("20");
    startInfo.ArgumentList.Add("--pdf-dpi");
    startInfo.ArgumentList.Add("220");
    startInfo.Environment["OMP_THREAD_LIMIT"] = "1";
    startInfo.Environment["OMP_NUM_THREADS"] = "1";

    using var process = new Process { StartInfo = startInfo };
    process.Start();
    Task<string> standardError = process.StandardError.ReadToEndAsync();
    try
    {
        process.PriorityClass = ProcessPriorityClass.BelowNormal;
    }
    catch (InvalidOperationException)
    {
    }

    TimeSpan initialCpu = process.TotalProcessorTime;
    var stopwatch = Stopwatch.StartNew();
    long peakWorkingSet = 0;
    int peakThreads = 0;
    int successful = 0;
    foreach ((string path, _) in inputs)
    {
        string request = JsonSerializer.Serialize(new OcrWorkerRequest(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await process.StandardInput.WriteLineAsync(request);
        await process.StandardInput.FlushAsync();
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        OcrWorkerResponse response = JsonSerializer.Deserialize<OcrWorkerResponse>(line ?? string.Empty, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("OCR worker returned an empty response.");
        if (!response.Success || !response.Text!.Contains((860000 + successful).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"OCR benchmark request failed: {response.ErrorCode} {response.Message} Text={response.Text}");
        }

        successful++;
        process.Refresh();
        peakWorkingSet = Math.Max(peakWorkingSet, process.PeakWorkingSet64);
        peakThreads = Math.Max(peakThreads, process.Threads.Count);
    }

    stopwatch.Stop();
    process.Refresh();
    TimeSpan cpu = process.TotalProcessorTime - initialCpu;
    bool sourcesUnchanged = inputs.All(input => string.Equals(input.Hash, Sha256(input.Path), StringComparison.Ordinal));
    await process.StandardInput.DisposeAsync();
    if (!process.WaitForExit(10_000))
    {
        process.Kill(true);
        process.WaitForExit();
    }

    string error = await standardError;
    double cpuCorePercent = stopwatch.Elapsed.TotalMilliseconds <= 0
        ? 0
        : cpu.TotalMilliseconds / stopwatch.Elapsed.TotalMilliseconds * 100;
    var result = new
    {
        phase = 4,
        version = LocalOcrCapabilities.Version,
        completedUtc = DateTime.UtcNow,
        inputs = inputs.Count,
        successful,
        elapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        pagesPerSecond = successful / stopwatch.Elapsed.TotalSeconds,
        processorMilliseconds = cpu.TotalMilliseconds,
        cpuCorePercent,
        peakWorkingSetBytes = peakWorkingSet,
        peakThreadCount = peakThreads,
        priority = "BelowNormal",
        openMpThreadLimit = 1,
        sourcesUnchanged,
        workerStandardError = string.IsNullOrWhiteSpace(error) ? null : error.Trim(),
        limits = new
        {
            maximumWorkingSetBytes = 512L * 1024 * 1024,
            maximumCpuCorePercent = 115.0,
        },
    };
    string outputDirectory = Path.Combine(root, "artifacts", "benchmarks");
    Directory.CreateDirectory(outputDirectory);
    string outputPath = Path.Combine(outputDirectory, "phase4-ocr.json");
    await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    if (!sourcesUnchanged || peakWorkingSet > 512L * 1024 * 1024 || cpuCorePercent > 115 || successful != inputs.Count)
    {
        return 2;
    }

    return 0;
}
finally
{
    if (Directory.Exists(work))
    {
        Directory.Delete(work, true);
    }
}

static void CreateScreenshot(string path, int index)
{
    using var bitmap = new Bitmap(1800, 650, PixelFormat.Format24bppRgb);
    using Graphics graphics = Graphics.FromImage(bitmap);
    graphics.Clear(Color.White);
    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    using var headline = new Font("Arial", 86, FontStyle.Bold, GraphicsUnit.Pixel);
    using var serial = new Font("Arial", 92, FontStyle.Bold, GraphicsUnit.Pixel);
    using var detail = new Font("Tahoma", 58, FontStyle.Regular, GraphicsUnit.Pixel);
    using var brush = new SolidBrush(Color.Black);
    graphics.DrawString("OFFLINE OCR BENCHMARK", headline, brush, new RectangleF(70, 70, 1660, 140));
    graphics.DrawString($"SERIAL {860000 + index}", serial, brush, new RectangleF(70, 240, 1660, 140));
    graphics.DrawString("Arabic + English  فاتورة محلية", detail, brush, new RectangleF(70, 440, 1660, 110));
    bitmap.Save(path, ImageFormat.Png);
}

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
}

static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
