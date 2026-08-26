using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PCSearch.Visual;

public sealed class VisualWorkerClient : IAsyncDisposable
{
    private readonly VisualIndexingOptions _options;
    private readonly WorkerChannel _text;
    private readonly WorkerChannel _image;
    private readonly SemaphoreSlim _integrityGate = new(1, 1);
    private bool _integrityVerified;

    public VisualWorkerClient(VisualIndexingOptions options)
    {
        _options = options;
        _text = new WorkerChannel(options);
        _image = new WorkerChannel(options);
    }

    public int? ActiveTextWorkerProcessId => _text.ProcessId;
    public int? ActiveImageWorkerProcessId => _image.ProcessId;

    public Task<VisualWorkerResponse> EmbedTextAsync(string text, CancellationToken cancellationToken = default) =>
        EmbedAsync(new VisualWorkerRequest(VisualEmbeddingKind.Text, Text: text), _text, cancellationToken);

    public Task<VisualWorkerResponse> EmbedImageAsync(string path, long size, DateTime modifiedUtc, CancellationToken cancellationToken = default) =>
        EmbedAsync(new VisualWorkerRequest(VisualEmbeddingKind.Image, ImagePath: path, ExpectedSize: size,
            ExpectedModifiedUtcTicks: modifiedUtc.ToUniversalTime().Ticks), _image, cancellationToken);

    public void CancelAllWorkers()
    {
        _text.Stop();
        _image.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        await _text.DisposeAsync().ConfigureAwait(false);
        await _image.DisposeAsync().ConfigureAwait(false);
        _integrityGate.Dispose();
    }

    private async Task<VisualWorkerResponse> EmbedAsync(VisualWorkerRequest request, WorkerChannel channel, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
            return Failure("system_account_forbidden", "Visual AI never runs as LocalSystem.");
        if (!await VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false))
            return Failure("model_integrity_failed", "The bundled visual model failed its integrity check.");
        return await channel.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> VerifyIntegrityAsync(CancellationToken cancellationToken)
    {
        if (_integrityVerified) return true;
        await _integrityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_integrityVerified) return true;
            (string Path, string Hash)[] assets =
            [
                (_options.TextModelPath, LocalVisualCapabilities.TextModelSha256),
                (_options.VisionModelPath, LocalVisualCapabilities.VisionModelSha256),
                (_options.TokenizerPath, LocalVisualCapabilities.TokenizerSha256),
            ];
            foreach ((string path, string expected) in assets)
            {
                if (!File.Exists(path)) return false;
                await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (!string.Equals(actual, expected, StringComparison.Ordinal)) return false;
            }
            _integrityVerified = true;
            return true;
        }
        finally { _integrityGate.Release(); }
    }

    private static VisualWorkerResponse Failure(string code, string? message) =>
        new(false, null, LocalVisualCapabilities.Version, ErrorCode: code, ErrorMessage: message);

    private sealed class WorkerChannel : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly VisualIndexingOptions _options;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _processGate = new();
        private Process? _worker;
        private Task<string>? _standardError;

        public WorkerChannel(VisualIndexingOptions options) => _options = options;

        public int? ProcessId
        {
            get
            {
                lock (_processGate)
                {
                    return _worker is { HasExited: false } ? _worker.Id : null;
                }
            }
        }

        public async Task<VisualWorkerResponse> SendAsync(VisualWorkerRequest request, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureWorker();
                string json = JsonSerializer.Serialize(request, JsonOptions);
                await _worker!.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await _worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                using var timeout = new CancellationTokenSource(_options.EffectiveInferenceTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                string? output;
                try { output = await _worker.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                { Stop(); return Failure("timeout", "Visual inference exceeded its time limit."); }
                catch (OperationCanceledException) { Stop(); throw; }
                if (string.IsNullOrWhiteSpace(output))
                {
                    string? error = _standardError?.IsCompletedSuccessfully == true ? await _standardError.ConfigureAwait(false) : null;
                    Stop(); return Failure("worker_failed", Limit(error));
                }
                try
                {
                    VisualWorkerResponse? response = JsonSerializer.Deserialize<VisualWorkerResponse>(output, JsonOptions);
                    if (response?.Success == true && response.Embedding?.Length != LocalVisualCapabilities.Dimensions)
                    { Stop(); return Failure("dimension_mismatch", "The worker returned an invalid visual vector."); }
                    return response ?? Failure("invalid_worker_response", null);
                }
                catch (JsonException) { Stop(); return Failure("invalid_worker_response", null); }
            }
            catch (Exception exception) when (exception is IOException or Win32Exception or UnauthorizedAccessException
                or FileNotFoundException or InvalidOperationException)
            { Stop(); return Failure("worker_failed", Limit(exception.Message)); }
            finally { _gate.Release(); }
        }

        public void Stop()
        {
            lock (_processGate)
            {
                if (_worker is null) return;
                try { if (!_worker.HasExited) { _worker.Kill(true); _worker.WaitForExit(2_000); } }
                catch (InvalidOperationException) { }
                finally { _worker.Dispose(); _worker = null; _standardError = null; }
            }
        }

        public ValueTask DisposeAsync() { Stop(); _gate.Dispose(); return ValueTask.CompletedTask; }

        private void EnsureWorker()
        {
            lock (_processGate)
            {
                if (_worker is { HasExited: false }) return;
                Stop();
                string executable = Path.GetFullPath(_options.WorkerExecutablePath);
                string? host = string.IsNullOrWhiteSpace(_options.WorkerHostPath) ? null : Path.GetFullPath(_options.WorkerHostPath);
                if (!File.Exists(executable) || (host is not null && !File.Exists(host)))
                    throw new FileNotFoundException("The visual worker is unavailable.", executable);
                var start = new ProcessStartInfo
                {
                    FileName = host ?? executable, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(executable)!,
                };
                string workerThreads = _options.EffectiveWorkerThreads.ToString(CultureInfo.InvariantCulture);
                start.Environment["OMP_NUM_THREADS"] = workerThreads; start.Environment["OMP_THREAD_LIMIT"] = workerThreads;
                if (host is not null) start.ArgumentList.Add(executable);
                start.ArgumentList.Add("--serve");
                Add(start, "--text-model", Path.GetFullPath(_options.TextModelPath));
                Add(start, "--vision-model", Path.GetFullPath(_options.VisionModelPath));
                Add(start, "--tokenizer", Path.GetFullPath(_options.TokenizerPath));
                Add(start, "--threads", workerThreads);
                Add(start, "--idle-seconds", Math.Clamp((int)Math.Ceiling(_options.EffectiveWorkerIdleTimeout.TotalSeconds), 1, 3600).ToString(CultureInfo.InvariantCulture));
                _worker = new Process { StartInfo = start }; _worker.Start();
                _standardError = _worker.StandardError.ReadToEndAsync(CancellationToken.None);
                try { _worker.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
            }
        }

        private static void Add(ProcessStartInfo info, string name, string value) { info.ArgumentList.Add(name); info.ArgumentList.Add(value); }
        private static string? Limit(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(512, value.Trim().Length)];
    }
}
