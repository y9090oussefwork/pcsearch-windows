using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using PCSearch.Core.Models;
using PCSearch.Face;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await FaceWorkerProgram.RunAsync(args).ConfigureAwait(false);

internal static class FaceWorkerProgram
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        { await WriteAsync(Failure("system_account_forbidden", "Face AI never runs as LocalSystem.")).ConfigureAwait(false); return 10; }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        string? detector = Read(args, "--detector"), recognizer = Read(args, "--recognizer");
        if (string.IsNullOrWhiteSpace(detector) || string.IsNullOrWhiteSpace(recognizer)
            || !File.Exists(detector) || !File.Exists(recognizer))
        { await WriteAsync(Failure("model_missing", "Bundled face assets are unavailable.")).ConfigureAwait(false); return 3; }
        using var engine = new FaceEmbeddingEngine(detector, recognizer, ReadInt(args, "--threads", 1, 1, 2));
        if (!args.Contains("--serve", StringComparer.OrdinalIgnoreCase))
        { await WriteAsync(Failure("request_missing", "Serve mode is required.")).ConfigureAwait(false); return 2; }
        return await ServeAsync(engine, TimeSpan.FromSeconds(ReadInt(args, "--idle-seconds", 45, 1, 3600))).ConfigureAwait(false);
    }

    private static async Task<int> ServeAsync(FaceEmbeddingEngine engine, TimeSpan idleTimeout)
    {
        while (true)
        {
            Task<string?> read = Task.Run(Console.In.ReadLine);
            if (await Task.WhenAny(read, Task.Delay(idleTimeout)).ConfigureAwait(false) != read) return 0;
            string? line = await read.ConfigureAwait(false); if (line is null) return 0;
            FaceWorkerResponse response;
            try
            {
                FaceWorkerRequest? request = JsonSerializer.Deserialize<FaceWorkerRequest>(line, JsonOptions);
                response = request is null ? Failure("invalid_request", "The request is empty.") : engine.Process(request);
            }
            catch (JsonException) { response = Failure("invalid_request", "The request is not valid JSON."); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { response = Failure("inference_failed", Limit(exception.Message)); }
            await WriteAsync(response).ConfigureAwait(false);
        }
    }

    private static Task WriteAsync(FaceWorkerResponse response) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));
    private static FaceWorkerResponse Failure(string code, string? message) => new(false, [], LocalFaceCapabilities.Version, code, message);
    private static string? Read(string[] args, string name) { int i = Array.FindIndex(args, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    private static int ReadInt(string[] args, string name, int fallback, int min, int max) => int.TryParse(Read(args, name), out int value) ? Math.Clamp(value, min, max) : fallback;
    private static string Limit(string value) { string text = value.Trim(); return text[..Math.Min(text.Length, 512)]; }
}

internal sealed class FaceEmbeddingEngine : IDisposable
{
    private readonly string _detectorPath;
    private readonly Net _recognizer;

    public FaceEmbeddingEngine(string detectorPath, string recognizerPath, int threads)
    {
        Cv2.SetNumThreads(Math.Clamp(threads, 1, 2));
        _detectorPath = Path.GetFullPath(detectorPath);
        _recognizer = CvDnn.ReadNetFromOnnx(recognizerPath)
            ?? throw new InvalidDataException("The face recognition ONNX model could not be loaded.");
        _recognizer.SetPreferableBackend(Backend.OPENCV);
        _recognizer.SetPreferableTarget(Target.CPU);
    }

    public FaceWorkerResponse Process(FaceWorkerRequest request)
    {
        string path = Path.GetFullPath(request.ImagePath);
        var before = new FileInfo(path);
        if (!before.Exists) return Failure("source_missing", "Image source is missing.");
        if ((before.Attributes & FileAttributes.ReparsePoint) != 0) return Failure("source_reparse", "Linked images are not processed.");
        if (before.Length != request.ExpectedSize || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            return Failure("source_changed", "Image source changed before inference.");
        if (before.Length < 1 || before.Length > LocalFaceCapabilities.MaximumSourceBytes)
            return Failure("source_size_unsupported", "Image source size is unsupported.");

        using Mat image = Decode(path);
        before.Refresh();
        if (!before.Exists || before.Length != request.ExpectedSize || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            return Failure("source_changed", "Image source changed during inference.");
        const int detectorMaximumDimension = 512;
        double detectionScale = Math.Min(1d, (double)detectorMaximumDimension / Math.Max(image.Width, image.Height));
        using var detectionImage = new Mat();
        if (detectionScale < 1d)
            Cv2.Resize(image, detectionImage, new Size(), detectionScale, detectionScale, InterpolationFlags.Area);
        else
            image.CopyTo(detectionImage);
        using FaceDetectorYN detector = FaceDetectorYN.Create(_detectorPath, string.Empty, detectionImage.Size(), 0.85f, 0.30f, 5000);
        using var detected = new Mat();
        detector.Detect(detectionImage, detected);
        int count = Math.Min(detected.Rows, LocalFaceCapabilities.MaximumFacesPerImage);
        var results = new List<DetectedFaceEmbedding>(count);
        for (int row = 0; row < count; row++)
        {
            float x = detected.At<float>(row, 0), y = detected.At<float>(row, 1);
            float width = detected.At<float>(row, 2), height = detected.At<float>(row, 3);
            float confidence = detected.At<float>(row, 14);
            if (width < 12 || height < 12) continue;
            using Mat aligned = Align(image, detected, row, detectionScale);
            float[] embedding = Embed(aligned);
            var bounds = new FaceBounds(
                Math.Clamp(x / detectionImage.Width, 0f, 1f), Math.Clamp(y / detectionImage.Height, 0f, 1f),
                Math.Clamp(width / detectionImage.Width, 0f, 1f), Math.Clamp(height / detectionImage.Height, 0f, 1f));
            results.Add(new DetectedFaceEmbedding(results.Count, bounds, confidence, embedding));
        }
        return new FaceWorkerResponse(true, results, LocalFaceCapabilities.Version);
    }

    public void Dispose() => _recognizer.Dispose();

    private static Mat Decode(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.DecodePixelWidth = LocalFaceCapabilities.MaximumDecodeDimension;
        bitmap.DecodePixelHeight = LocalFaceCapabilities.MaximumDecodeDimension;
        bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
        if (bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1) throw new InvalidDataException("Image dimensions are invalid.");
        var bgr = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0); bgr.Freeze();
        int stride = bgr.PixelWidth * 3; var pixels = new byte[stride * bgr.PixelHeight]; bgr.CopyPixels(pixels, stride, 0);
        using Mat view = Mat.FromPixelData(bgr.PixelHeight, bgr.PixelWidth, MatType.CV_8UC3, pixels);
        return view.Clone();
    }

    private static Mat Align(Mat image, Mat faces, int row, double detectionScale)
    {
        float inverseScale = (float)(1d / detectionScale);
        Point2f[] source =
        [
            new(faces.At<float>(row, 4) * inverseScale, faces.At<float>(row, 5) * inverseScale),
            new(faces.At<float>(row, 6) * inverseScale, faces.At<float>(row, 7) * inverseScale),
            new(faces.At<float>(row, 8) * inverseScale, faces.At<float>(row, 9) * inverseScale),
            new(faces.At<float>(row, 10) * inverseScale, faces.At<float>(row, 11) * inverseScale),
            new(faces.At<float>(row, 12) * inverseScale, faces.At<float>(row, 13) * inverseScale),
        ];
        Point2f[] target =
        [
            new(40.3928f, 59.0815f),
            new(87.3757f, 59.0815f),
            new(64.0336f, 81.9847f),
            new(44.7324f, 105.5606f),
            new(83.6399f, 105.5606f),
        ];
        using Mat design = Mat.Zeros(10, 6, MatType.CV_64FC1).ToMat();
        using Mat expected = Mat.Zeros(10, 1, MatType.CV_64FC1).ToMat();
        for (int index = 0; index < source.Length; index++)
        {
            int xRow = index * 2;
            int yRow = xRow + 1;
            design.Set(xRow, 0, (double)source[index].X);
            design.Set(xRow, 1, (double)source[index].Y);
            design.Set(xRow, 2, 1d);
            expected.Set(xRow, 0, (double)target[index].X);
            design.Set(yRow, 3, (double)source[index].X);
            design.Set(yRow, 4, (double)source[index].Y);
            design.Set(yRow, 5, 1d);
            expected.Set(yRow, 0, (double)target[index].Y);
        }
        using var coefficients = new Mat();
        if (!Cv2.Solve(design, expected, coefficients, DecompTypes.SVD))
            throw new InvalidDataException("Face landmarks could not be aligned.");
        using Mat transform = Mat.Zeros(2, 3, MatType.CV_64FC1).ToMat();
        for (int coefficient = 0; coefficient < 6; coefficient++)
            transform.Set(coefficient / 3, coefficient % 3, coefficients.At<double>(coefficient));
        var aligned = new Mat();
        Cv2.WarpAffine(image, aligned, transform, new Size(128, 128), InterpolationFlags.Linear, BorderTypes.Reflect101);
        return aligned;
    }

    private float[] Embed(Mat face)
    {
        using Mat blob = CvDnn.BlobFromImage(face, 1.0, new Size(128, 128), new Scalar(), false, false);
        _recognizer.SetInput(blob);
        using Mat output = _recognizer.Forward();
        if (output.Total() != LocalFaceCapabilities.Dimensions || output.Type() != MatType.CV_32FC1)
            throw new InvalidDataException("Face recognizer returned an invalid embedding.");
        var values = new float[LocalFaceCapabilities.Dimensions]; Marshal.Copy(output.Data, values, 0, values.Length);
        double norm = Math.Sqrt(values.Sum(static value => value * value));
        if (norm < 1e-12) throw new InvalidDataException("Face recognizer returned a zero embedding.");
        float scale = (float)(1d / norm); for (int i = 0; i < values.Length; i++) values[i] *= scale;
        return values;
    }

    private static FaceWorkerResponse Failure(string code, string? message) => new(false, [], LocalFaceCapabilities.Version, code, message);
}
