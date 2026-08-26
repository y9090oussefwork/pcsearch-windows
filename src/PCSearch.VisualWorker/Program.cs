using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PCSearch.Visual;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await VisualWorkerProgram.RunAsync(args).ConfigureAwait(false);

internal static class VisualWorkerProgram
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        { await WriteAsync(Failure("system_account_forbidden", "Visual AI never runs as LocalSystem.")).ConfigureAwait(false); return 10; }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        string? textModel = Read(args, "--text-model");
        string? visionModel = Read(args, "--vision-model");
        string? tokenizer = Read(args, "--tokenizer");
        if (string.IsNullOrWhiteSpace(textModel) || string.IsNullOrWhiteSpace(visionModel) || string.IsNullOrWhiteSpace(tokenizer)
            || !File.Exists(textModel) || !File.Exists(visionModel) || !File.Exists(tokenizer))
        { await WriteAsync(Failure("model_missing", "Bundled visual assets are unavailable.")).ConfigureAwait(false); return 3; }
        using var engine = new VisualEmbeddingEngine(textModel!, visionModel!, tokenizer!, ReadInt(args, "--threads", 2, 1, 4));
        if (args.Contains("--serve", StringComparer.OrdinalIgnoreCase))
            return await ServeAsync(engine, TimeSpan.FromSeconds(ReadInt(args, "--idle-seconds", 30, 1, 3600))).ConfigureAwait(false);
        await WriteAsync(Failure("request_missing", "Serve mode is required.")).ConfigureAwait(false); return 2;
    }

    private static async Task<int> ServeAsync(VisualEmbeddingEngine engine, TimeSpan idleTimeout)
    {
        while (true)
        {
            Task<string?> read = Task.Run(Console.In.ReadLine);
            if (await Task.WhenAny(read, Task.Delay(idleTimeout)).ConfigureAwait(false) != read) return 0;
            string? line = await read.ConfigureAwait(false); if (line is null) return 0;
            VisualWorkerResponse response;
            try
            {
                VisualWorkerRequest? request = JsonSerializer.Deserialize<VisualWorkerRequest>(line, JsonOptions);
                response = request is null ? Failure("invalid_request", "The request is empty.") : engine.Embed(request);
            }
            catch (JsonException) { response = Failure("invalid_request", "The request is not valid JSON."); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { response = Failure("inference_failed", Limit(exception.Message)); }
            await WriteAsync(response).ConfigureAwait(false);
        }
    }

    private static Task WriteAsync(VisualWorkerResponse response) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));
    private static VisualWorkerResponse Failure(string code, string? message) => new(false, null, LocalVisualCapabilities.Version, ErrorCode: code, ErrorMessage: message);
    private static string? Read(string[] args, string name) { int i = Array.FindIndex(args, x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    private static int ReadInt(string[] args, string name, int fallback, int min, int max) => int.TryParse(Read(args, name), out int value) ? Math.Clamp(value, min, max) : fallback;
    private static string Limit(string value) { string text = value.Trim(); return text[..Math.Min(512, text.Length)]; }
}

internal sealed class VisualEmbeddingEngine : IDisposable
{
    private readonly string _textModelPath;
    private readonly string _visionModelPath;
    private readonly SentencePieceTokenizer _tokenizer;
    private InferenceSession? _textSession;
    private InferenceSession? _visionSession;

    private readonly int _workerThreads;

    public VisualEmbeddingEngine(string textModelPath, string visionModelPath, string tokenizerPath, int workerThreads)
    {
        _textModelPath = Path.GetFullPath(textModelPath); _visionModelPath = Path.GetFullPath(visionModelPath);
        _workerThreads = Math.Clamp(workerThreads, 1, 4);
        using FileStream stream = new(tokenizerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        _tokenizer = SentencePieceTokenizer.Create(stream, addBeginningOfSentence: false, addEndOfSentence: false);
    }

    public VisualWorkerResponse Embed(VisualWorkerRequest request) => request.Kind switch
    {
        VisualEmbeddingKind.Text => EmbedText(request.Text),
        VisualEmbeddingKind.Image => EmbedImage(request),
        _ => Failure("kind_unsupported", "The visual request kind is unsupported."),
    };

    public void Dispose() { _textSession?.Dispose(); _visionSession?.Dispose(); }

    private VisualWorkerResponse EmbedText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Failure("text_empty", "Text is empty.");
        if (text.Length > LocalVisualCapabilities.MaximumRequestCharacters) return Failure("text_too_large", "Text exceeds the visual-query limit.");
        IReadOnlyList<int> pieces = _tokenizer.EncodeToIds(text.Trim().ToLowerInvariant(), LocalVisualCapabilities.MaximumTokens - 1, out _, out _);
        if (pieces.Count == 0) return Failure("tokenization_empty", "Tokenizer produced no tokens.");
        var ids = new long[LocalVisualCapabilities.MaximumTokens];
        int count = Math.Min(pieces.Count, ids.Length - 1);
        for (int i = 0; i < count; i++) ids[i] = pieces[i];
        ids[count++] = 1; // Gemma <eos>; remaining positions are <pad> = 0.
        _textSession ??= CreateSession(_textModelPath);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _textSession.Run(
            [NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, [1, ids.Length]))]);
        float[] embedding = ReadEmbedding(outputs);
        return new VisualWorkerResponse(true, embedding, LocalVisualCapabilities.Version, count);
    }

    private VisualWorkerResponse EmbedImage(VisualWorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ImagePath)) return Failure("path_empty", "Image path is empty.");
        string path = Path.GetFullPath(request.ImagePath);
        var before = new FileInfo(path);
        if (!before.Exists) return Failure("source_missing", "Image source is missing.");
        if ((before.Attributes & FileAttributes.ReparsePoint) != 0) return Failure("source_reparse", "Linked images are not processed.");
        if (before.Length != request.ExpectedSize || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            return Failure("source_changed", "Image source changed before inference.");
        if (before.Length < 1 || before.Length > LocalVisualCapabilities.MaximumSourceBytes)
            return Failure("source_size_unsupported", "Image source size is unsupported.");
        float[] pixels = DecodePixels(path);
        before.Refresh();
        if (!before.Exists || before.Length != request.ExpectedSize || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            return Failure("source_changed", "Image source changed during inference.");
        _visionSession ??= CreateSession(_visionModelPath);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _visionSession.Run(
            [NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(pixels, [1, 3, LocalVisualCapabilities.ImageSize, LocalVisualCapabilities.ImageSize]))]);
        float[] embedding = ReadEmbedding(outputs);
        return new VisualWorkerResponse(true, embedding, LocalVisualCapabilities.Version, LocalVisualCapabilities.ImageSize * LocalVisualCapabilities.ImageSize);
    }

    private static float[] DecodePixels(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; image.DecodePixelWidth = LocalVisualCapabilities.ImageSize;
        image.DecodePixelHeight = LocalVisualCapabilities.ImageSize; image.StreamSource = stream; image.EndInit(); image.Freeze();
        if (image.PixelWidth < 1 || image.PixelHeight < 1) throw new InvalidDataException("Image has invalid dimensions.");
        BitmapSource resized = image;
        if (image.PixelWidth != LocalVisualCapabilities.ImageSize || image.PixelHeight != LocalVisualCapabilities.ImageSize)
        {
            var transformed = new TransformedBitmap(image, new ScaleTransform(
                (double)LocalVisualCapabilities.ImageSize / image.PixelWidth,
                (double)LocalVisualCapabilities.ImageSize / image.PixelHeight));
            transformed.Freeze(); resized = transformed;
        }
        var rgb = new FormatConvertedBitmap(resized, PixelFormats.Bgr24, null, 0); rgb.Freeze();
        int size = LocalVisualCapabilities.ImageSize; int stride = size * 3;
        var bytes = new byte[stride * size]; rgb.CopyPixels(bytes, stride, 0);
        var values = new float[3 * size * size]; int plane = size * size;
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
        {
            int pixel = y * stride + x * 3; int offset = y * size + x;
            values[offset] = bytes[pixel + 2] / 127.5f - 1f;
            values[plane + offset] = bytes[pixel + 1] / 127.5f - 1f;
            values[2 * plane + offset] = bytes[pixel] / 127.5f - 1f;
        }
        return values;
    }

    private InferenceSession CreateSession(string path)
    {
        var options = new SessionOptions { ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, InterOpNumThreads = 1, IntraOpNumThreads = _workerThreads, EnableCpuMemArena = true };
        return new InferenceSession(path, options);
    }

    private static float[] ReadEmbedding(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs)
    {
        foreach (DisposableNamedOnnxValue output in outputs)
        {
            Tensor<float> tensor;
            try { tensor = output.AsTensor<float>(); } catch (InvalidCastException) { continue; }
            if (tensor.Dimensions.Length != 2 || tensor.Dimensions[^1] != LocalVisualCapabilities.Dimensions) continue;
            var embedding = new float[LocalVisualCapabilities.Dimensions]; double norm = 0;
            for (int i = 0; i < embedding.Length; i++) { embedding[i] = tensor[0, i]; norm += embedding[i] * embedding[i]; }
            float scale = (float)(1d / Math.Sqrt(Math.Max(norm, 1e-12d)));
            for (int i = 0; i < embedding.Length; i++) embedding[i] *= scale;
            return embedding;
        }
        throw new InvalidDataException("Visual model returned no pooled 768-dimensional embedding.");
    }

    private static VisualWorkerResponse Failure(string code, string? message) => new(false, null, LocalVisualCapabilities.Version, ErrorCode: code, ErrorMessage: message);
}
