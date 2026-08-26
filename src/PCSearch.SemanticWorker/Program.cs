using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PCSearch.Semantic;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
return await SemanticWorkerProgram.RunAsync(args).ConfigureAwait(false);

internal static class SemanticWorkerProgram
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            await WriteAsync(Failure("system_account_forbidden", "Semantic AI never runs as LocalSystem.")).ConfigureAwait(false);
            return 10;
        }

        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException)
        {
        }

        string? modelPath = ReadOption(args, "--model");
        string? tokenizerPath = ReadOption(args, "--tokenizer");
        if (string.IsNullOrWhiteSpace(modelPath) || string.IsNullOrWhiteSpace(tokenizerPath))
        {
            await WriteAsync(Failure("configuration_missing", "Model and tokenizer paths are required.")).ConfigureAwait(false);
            return 2;
        }

        modelPath = Path.GetFullPath(modelPath);
        tokenizerPath = Path.GetFullPath(tokenizerPath);
        if (!File.Exists(modelPath) || !File.Exists(tokenizerPath))
        {
            await WriteAsync(Failure("model_missing", "The bundled semantic model is unavailable.")).ConfigureAwait(false);
            return 3;
        }

        int workerThreads = ReadIntOption(args, "--threads", 2, 1, 4);
        using var engine = new SemanticEmbeddingEngine(modelPath, tokenizerPath, workerThreads);
        if (args.Contains("--serve", StringComparer.OrdinalIgnoreCase))
        {
            int idleSeconds = ReadIntOption(args, "--idle-seconds", 120, 1, 3_600);
            return await ServeAsync(engine, TimeSpan.FromSeconds(idleSeconds)).ConfigureAwait(false);
        }

        string? text = ReadOption(args, "--text");
        SemanticEmbeddingKind kind = string.Equals(ReadOption(args, "--kind"), "passage", StringComparison.OrdinalIgnoreCase)
            ? SemanticEmbeddingKind.Passage
            : SemanticEmbeddingKind.Query;
        SemanticWorkerResponse response = text is null
            ? Failure("text_missing", "Text is required.")
            : engine.Embed(new SemanticWorkerRequest(kind, text));
        await WriteAsync(response).ConfigureAwait(false);
        return response.Success ? 0 : 4;
    }

    private static async Task<int> ServeAsync(SemanticEmbeddingEngine engine, TimeSpan idleTimeout)
    {
        while (true)
        {
            // Console's async reader does not reliably honor pipe cancellation on
            // every supported Windows build. Isolate the blocking read on a
            // background thread so the process can still enforce its idle limit.
            Task<string?> readLine = Task.Run(Console.In.ReadLine);
            Task completed = await Task.WhenAny(readLine, Task.Delay(idleTimeout)).ConfigureAwait(false);
            if (completed != readLine)
            {
                return 0;
            }

            string? line = await readLine.ConfigureAwait(false);

            if (line is null)
            {
                return 0;
            }

            SemanticWorkerResponse response;
            try
            {
                SemanticWorkerRequest? request = JsonSerializer.Deserialize<SemanticWorkerRequest>(line, JsonOptions);
                response = request is null
                    ? Failure("invalid_request", "The request is empty.")
                    : engine.Embed(request);
            }
            catch (JsonException)
            {
                response = Failure("invalid_request", "The request is not valid JSON.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                response = Failure("inference_failed", Limit(exception.Message));
            }

            await WriteAsync(response).ConfigureAwait(false);
        }
    }

    private static Task WriteAsync(SemanticWorkerResponse response) =>
        Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));

    private static SemanticWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalSemanticCapabilities.Version, code, message);

    private static string? ReadOption(string[] args, string name)
    {
        int index = Array.FindIndex(args, value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static int ReadIntOption(string[] args, string name, int fallback, int minimum, int maximum)
    {
        string? value = ReadOption(args, name);
        return int.TryParse(value, out int parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;
    }

    private static string Limit(string value) => value.Trim()[..Math.Min(value.Trim().Length, 512)];
}

internal sealed class SemanticEmbeddingEngine : IDisposable
{
    private readonly SentencePieceTokenizer _tokenizer;
    private readonly InferenceSession _session;

    public SemanticEmbeddingEngine(string modelPath, string tokenizerPath, int workerThreads)
    {
        using FileStream tokenizerStream = new(tokenizerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        _tokenizer = SentencePieceTokenizer.Create(
            tokenizerStream,
            addBeginningOfSentence: false,
            addEndOfSentence: false);
        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Clamp(workerThreads, 1, 4),
            EnableCpuMemArena = true,
        };
        _session = new InferenceSession(modelPath, options);
    }

    public SemanticWorkerResponse Embed(SemanticWorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return Failure("text_empty", "Text is empty.");
        }

        if (request.Text.Length > LocalSemanticCapabilities.MaximumRequestCharacters)
        {
            return Failure("text_too_large", "Text exceeds the request limit.");
        }

        int maximumTokens = Math.Clamp(request.MaximumTokens, 8, LocalSemanticCapabilities.MaximumTokens);
        string prefix = request.Kind == SemanticEmbeddingKind.Query ? "query: " : "passage: ";
        IReadOnlyList<int> sentencePieceIds = _tokenizer.EncodeToIds(
            prefix + request.Text,
            maximumTokens - 2,
            out _,
            out _);
        if (sentencePieceIds.Count == 0)
        {
            return Failure("tokenization_empty", "Tokenizer produced no tokens.");
        }

        // multilingual-e5-small uses Hugging Face's XLM-R vocabulary mapping,
        // not the raw SentencePiece ids. XLM-R reserves 0/1/2/3 for
        // <s>, <pad>, </s>, and <unk>, shifts normal pieces by one, and wraps every
        // sequence in <s> ... </s>.
        var mappedIds = new long[sentencePieceIds.Count + 2];
        mappedIds[0] = 0;
        for (int index = 0; index < sentencePieceIds.Count; index++)
        {
            int sentencePieceId = sentencePieceIds[index];
            mappedIds[index + 1] = sentencePieceId == 0 ? 3 : sentencePieceId + 1L;
        }
        mappedIds[^1] = 2;
        long[] ids = mappedIds;
        long[] mask = Enumerable.Repeat(1L, ids.Length).ToArray();
        var dimensions = new[] { 1, ids.Length };
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, dimensions)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, dimensions)),
        };
        if (_session.InputMetadata.ContainsKey("token_type_ids"))
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor(
                "token_type_ids",
                new DenseTensor<long>(new long[ids.Length], dimensions)));
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run(inputs);
        Tensor<float> hidden = outputs[0].AsTensor<float>();
        int hiddenSize = hidden.Dimensions[^1];
        if (hiddenSize != LocalSemanticCapabilities.Dimensions)
        {
            return Failure("dimension_mismatch", $"Model returned {hiddenSize} dimensions.");
        }

        var embedding = new float[hiddenSize];
        for (int token = 0; token < ids.Length; token++)
        {
            for (int dimension = 0; dimension < hiddenSize; dimension++)
            {
                embedding[dimension] += hidden[0, token, dimension];
            }
        }

        float inverseCount = 1f / ids.Length;
        double squaredNorm = 0;
        for (int dimension = 0; dimension < embedding.Length; dimension++)
        {
            embedding[dimension] *= inverseCount;
            squaredNorm += embedding[dimension] * embedding[dimension];
        }

        float inverseNorm = (float)(1d / Math.Sqrt(Math.Max(squaredNorm, 1e-12d)));
        for (int dimension = 0; dimension < embedding.Length; dimension++)
        {
            embedding[dimension] *= inverseNorm;
        }

        return new SemanticWorkerResponse(
            true,
            embedding,
            ids.Length,
            LocalSemanticCapabilities.Version);
    }

    public void Dispose() => _session.Dispose();

    private static SemanticWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalSemanticCapabilities.Version, code, message);
}
