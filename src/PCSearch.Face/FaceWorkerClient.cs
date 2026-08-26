using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PCSearch.Face;

public sealed class FaceWorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FaceIndexingOptions _options;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly SemaphoreSlim _integrityGate = new(1, 1);
    private readonly object _processGate = new();
    private Process? _worker;
    private Task<string>? _standardError;
    private bool _integrityVerified;

    public FaceWorkerClient(FaceIndexingOptions options) => _options = options;
    public int? ActiveWorkerProcessId { get { lock (_processGate) return _worker is { HasExited: false } ? _worker.Id : null; } }

    public async Task<FaceWorkerResponse> DetectAndEmbedAsync(string path, long size, DateTime modifiedUtc,
        CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
            return Failure("system_account_forbidden", "Face AI never runs as LocalSystem.");
        if (!await VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false))
            return Failure("model_integrity_failed", "Bundled face models failed integrity verification.");
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureWorker();
            var request = new FaceWorkerRequest(Path.GetFullPath(path), size, modifiedUtc.ToUniversalTime().Ticks);
            await _worker!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions).AsMemory(), cancellationToken).ConfigureAwait(false);
            await _worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(_options.EffectiveInferenceTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            string? output;
            try { output = await _worker.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { Stop(); return Failure("timeout", "Face inference exceeded its time limit."); }
            catch (OperationCanceledException) { Stop(); throw; }
            if (string.IsNullOrWhiteSpace(output))
            {
                string? error = _standardError?.IsCompletedSuccessfully == true ? await _standardError.ConfigureAwait(false) : null;
                Stop(); return Failure("worker_failed", Limit(error));
            }
            FaceWorkerResponse? response = JsonSerializer.Deserialize<FaceWorkerResponse>(output, JsonOptions);
            if (response?.Success == true && response.Faces.Any(static face => face.Embedding.Length != LocalFaceCapabilities.Dimensions))
            { Stop(); return Failure("dimension_mismatch", "The face worker returned an invalid vector."); }
            return response ?? Failure("invalid_worker_response", null);
        }
        catch (JsonException) { Stop(); return Failure("invalid_worker_response", null); }
        catch (Exception exception) when (exception is IOException or Win32Exception or UnauthorizedAccessException or FileNotFoundException or InvalidOperationException)
        { Stop(); return Failure("worker_failed", Limit(exception.Message)); }
        finally { _requestGate.Release(); }
    }

    public void CancelWorker() => Stop();
    public ValueTask DisposeAsync() { Stop(); _requestGate.Dispose(); _integrityGate.Dispose(); return ValueTask.CompletedTask; }

    private async Task<bool> VerifyIntegrityAsync(CancellationToken cancellationToken)
    {
        if (_integrityVerified) return true;
        await _integrityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_integrityVerified) return true;
            (string Path, string Hash)[] assets =
            [
                (_options.DetectorModelPath, LocalFaceCapabilities.DetectorSha256),
                (_options.RecognizerModelPath, LocalFaceCapabilities.RecognizerSha256),
            ];
            foreach ((string path, string expected) in assets)
            {
                if (!File.Exists(path)) return false;
                await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)), expected, StringComparison.Ordinal)) return false;
            }
            _integrityVerified = true; return true;
        }
        finally { _integrityGate.Release(); }
    }

    private void EnsureWorker()
    {
        lock (_processGate)
        {
            if (_worker is { HasExited: false }) return;
            Stop();
            string executable = Path.GetFullPath(_options.WorkerExecutablePath);
            string? host = string.IsNullOrWhiteSpace(_options.WorkerHostPath) ? null : Path.GetFullPath(_options.WorkerHostPath);
            if (!File.Exists(executable) || (host is not null && !File.Exists(host))) throw new FileNotFoundException("The face worker is unavailable.", executable);
            var start = new ProcessStartInfo
            {
                FileName = host ?? executable, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(executable)!,
            };
            string threads = _options.EffectiveWorkerThreads.ToString(CultureInfo.InvariantCulture);
            start.Environment["OMP_NUM_THREADS"] = threads; start.Environment["OMP_THREAD_LIMIT"] = threads;
            if (host is not null) start.ArgumentList.Add(executable);
            start.ArgumentList.Add("--serve");
            Add(start, "--detector", _options.DetectorModelPath); Add(start, "--recognizer", _options.RecognizerModelPath);
            Add(start, "--threads", threads);
            Add(start, "--idle-seconds", Math.Clamp((int)Math.Ceiling(_options.EffectiveWorkerIdleTimeout.TotalSeconds), 1, 3600).ToString(CultureInfo.InvariantCulture));
            _worker = Process.Start(start) ?? throw new InvalidOperationException("The face worker could not start.");
            _standardError = _worker.StandardError.ReadToEndAsync();
        }
    }

    private void Stop()
    {
        lock (_processGate)
        {
            if (_worker is null) return;
            try { if (!_worker.HasExited) { _worker.Kill(true); _worker.WaitForExit(2_000); } }
            catch (InvalidOperationException) { }
            finally { _worker.Dispose(); _worker = null; _standardError = null; }
        }
    }

    private static void Add(ProcessStartInfo start, string name, string value) { start.ArgumentList.Add(name); start.ArgumentList.Add(value); }
    private static FaceWorkerResponse Failure(string code, string? message) => new(false, [], LocalFaceCapabilities.Version, code, message);
    private static string? Limit(string? value) { string? text = value?.Trim(); return string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, 512)]; }
}
