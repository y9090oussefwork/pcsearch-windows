using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PCSearch.VectorSearch;

namespace PCSearch.Semantic;

public sealed record SemanticIndexingOptions(
    string WorkerExecutablePath,
    string ModelPath,
    string TokenizerPath,
    string VectorIndexPath,
    TimeSpan? InferenceTimeout = null,
    TimeSpan? BackgroundRateLimit = null,
    TimeSpan? WorkerIdleTimeout = null,
    string? WorkerHostPath = null,
    int WorkerThreads = 2,
    VectorSearchBackend VectorBackend = VectorSearchBackend.ExistingHnsw,
    VectorIndexAlgorithm VectorAlgorithm = VectorIndexAlgorithm.Hnsw)
{
    public TimeSpan EffectiveInferenceTimeout => InferenceTimeout ?? TimeSpan.FromSeconds(45);
    public TimeSpan EffectiveBackgroundRateLimit => BackgroundRateLimit ?? TimeSpan.FromMilliseconds(75);
    public TimeSpan EffectiveWorkerIdleTimeout => WorkerIdleTimeout ?? TimeSpan.FromMinutes(2);
    public int EffectiveWorkerThreads => Math.Clamp(WorkerThreads, 1, 4);
}

public sealed class SemanticWorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemanticIndexingOptions _options;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly SemaphoreSlim _integrityGate = new(1, 1);
    private readonly object _processGate = new();
    private Process? _worker;
    private Task<string>? _standardError;
    private bool _integrityVerified;

    public SemanticWorkerClient(SemanticIndexingOptions options)
    {
        _options = options;
    }

    public int? ActiveWorkerProcessId
    {
        get
        {
            lock (_processGate)
            {
                return _worker is { HasExited: false } ? _worker.Id : null;
            }
        }
    }

    public async Task<SemanticWorkerResponse> EmbedAsync(
        SemanticEmbeddingKind kind,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            return Failure("system_account_forbidden", "Semantic AI never runs as LocalSystem.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return Failure("text_empty", "Text is empty.");
        }

        if (!await VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false))
        {
            return Failure("model_integrity_failed", "The bundled semantic model failed its integrity check.");
        }

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureWorker();
            string request = JsonSerializer.Serialize(new SemanticWorkerRequest(kind, text), JsonOptions);
            await _worker!.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(_options.EffectiveInferenceTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            string? output;
            try
            {
                output = await _worker.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                StopWorker();
                return Failure("timeout", "Semantic inference exceeded its time limit.");
            }
            catch (OperationCanceledException)
            {
                StopWorker();
                throw;
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                string? error = _standardError?.IsCompletedSuccessfully == true ? await _standardError.ConfigureAwait(false) : null;
                StopWorker();
                return Failure("worker_failed", LimitMessage(error));
            }

            try
            {
                SemanticWorkerResponse? response = JsonSerializer.Deserialize<SemanticWorkerResponse>(output, JsonOptions);
                if (response?.Success == true
                    && response.Embedding?.Length != LocalSemanticCapabilities.Dimensions)
                {
                    StopWorker();
                    return Failure("dimension_mismatch", "The semantic worker returned an invalid vector.");
                }

                return response ?? Failure("invalid_worker_response", null);
            }
            catch (JsonException)
            {
                StopWorker();
                return Failure("invalid_worker_response", null);
            }
        }
        catch (Exception exception) when (exception is IOException
            or Win32Exception
            or UnauthorizedAccessException
            or FileNotFoundException
            or InvalidOperationException)
        {
            StopWorker();
            return Failure("worker_failed", LimitMessage(exception.Message));
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public void CancelActiveRequest() => StopWorker();

    public async ValueTask DisposeAsync()
    {
        StopWorker();
        _requestGate.Dispose();
        _integrityGate.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task<bool> VerifyIntegrityAsync(CancellationToken cancellationToken)
    {
        if (_integrityVerified)
        {
            return true;
        }

        await _integrityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_integrityVerified)
            {
                return true;
            }

            string modelPath = Path.GetFullPath(_options.ModelPath);
            string tokenizerPath = Path.GetFullPath(_options.TokenizerPath);
            if (!File.Exists(modelPath) || !File.Exists(tokenizerPath))
            {
                return false;
            }

            string modelHash = await ComputeHashAsync(modelPath, cancellationToken).ConfigureAwait(false);
            string tokenizerHash = await ComputeHashAsync(tokenizerPath, cancellationToken).ConfigureAwait(false);
            _integrityVerified = string.Equals(modelHash, LocalSemanticCapabilities.ModelSha256, StringComparison.Ordinal)
                && string.Equals(tokenizerHash, LocalSemanticCapabilities.TokenizerSha256, StringComparison.Ordinal);
            return _integrityVerified;
        }
        finally
        {
            _integrityGate.Release();
        }
    }

    private void EnsureWorker()
    {
        lock (_processGate)
        {
            if (_worker is { HasExited: false })
            {
                return;
            }

            StopWorkerCore();
            string executablePath = Path.GetFullPath(_options.WorkerExecutablePath);
            string? hostPath = string.IsNullOrWhiteSpace(_options.WorkerHostPath)
                ? null
                : Path.GetFullPath(_options.WorkerHostPath);
            if (!File.Exists(executablePath) || (hostPath is not null && !File.Exists(hostPath)))
            {
                throw new FileNotFoundException("The semantic worker is unavailable.", executablePath);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = hostPath ?? executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            };
            string workerThreads = _options.EffectiveWorkerThreads.ToString(CultureInfo.InvariantCulture);
            startInfo.Environment["OMP_NUM_THREADS"] = workerThreads;
            startInfo.Environment["OMP_THREAD_LIMIT"] = workerThreads;
            if (hostPath is not null)
            {
                startInfo.ArgumentList.Add(executablePath);
            }

            startInfo.ArgumentList.Add("--serve");
            AddArgument(startInfo, "--model", Path.GetFullPath(_options.ModelPath));
            AddArgument(startInfo, "--tokenizer", Path.GetFullPath(_options.TokenizerPath));
            AddArgument(startInfo, "--threads", workerThreads);
            AddArgument(
                startInfo,
                "--idle-seconds",
                Math.Clamp((int)Math.Ceiling(_options.EffectiveWorkerIdleTimeout.TotalSeconds), 1, 3_600)
                    .ToString(CultureInfo.InvariantCulture));
            _worker = new Process { StartInfo = startInfo };
            _worker.Start();
            _standardError = _worker.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                _worker.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void StopWorker()
    {
        lock (_processGate)
        {
            StopWorkerCore();
        }
    }

    private void StopWorkerCore()
    {
        if (_worker is null)
        {
            return;
        }

        try
        {
            if (!_worker.HasExited)
            {
                _worker.Kill(true);
                _worker.WaitForExit(2_000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            _worker.Dispose();
            _worker = null;
            _standardError = null;
        }
    }

    private static async Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static void AddArgument(ProcessStartInfo info, string name, string value)
    {
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(value);
    }

    private static SemanticWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalSemanticCapabilities.Version, code, message);

    private static string? LimitMessage(string? value) => string.IsNullOrWhiteSpace(value)
        ? null
        : value.Trim()[..Math.Min(value.Trim().Length, 512)];
}
