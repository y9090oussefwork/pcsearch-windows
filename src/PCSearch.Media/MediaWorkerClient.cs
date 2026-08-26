using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PCSearch.Media;

public sealed class MediaWorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly MediaIndexingOptions _options;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly SemaphoreSlim _integrityGate = new(1, 1);
    private readonly object _processGate = new();
    private Process? _worker;
    private Task<string>? _standardError;
    private bool _integrityVerified;

    public MediaWorkerClient(MediaIndexingOptions options) => _options = options;

    public int? ActiveWorkerProcessId
    {
        get { lock (_processGate) return _worker is { HasExited: false } ? _worker.Id : null; }
    }

    public async Task<MediaWorkerResponse> TranscribeAsync(string path, long size, DateTime modifiedUtc,
        CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
            return Failure("system_account_forbidden", "Media transcription never runs as LocalSystem.");
        if (!await VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false))
            return Failure("model_integrity_failed", "The bundled transcription model failed its integrity check.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureWorker();
            string json = JsonSerializer.Serialize(new MediaWorkerRequest(Path.GetFullPath(path), size,
                modifiedUtc.ToUniversalTime().Ticks), JsonOptions);
            await _worker!.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(_options.EffectiveInferenceTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            string? output;
            try { output = await _worker.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { Stop(); return Failure("timeout", "Media transcription exceeded its time limit."); }
            catch (OperationCanceledException) { Stop(); throw; }
            if (string.IsNullOrWhiteSpace(output))
            {
                string? error = _standardError?.IsCompletedSuccessfully == true
                    ? await _standardError.ConfigureAwait(false) : null;
                Stop(); return Failure("worker_failed", Limit(error));
            }
            try
            {
                MediaWorkerResponse? response = JsonSerializer.Deserialize<MediaWorkerResponse>(output, JsonOptions);
                if (response?.Success == true && (response.Segments is null || response.Segments.Count > LocalMediaCapabilities.MaximumSegments))
                { Stop(); return Failure("invalid_worker_response", "The worker returned an invalid segment set."); }
                return response ?? Failure("invalid_worker_response", null);
            }
            catch (JsonException) { Stop(); return Failure("invalid_worker_response", null); }
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or UnauthorizedAccessException
            or FileNotFoundException or InvalidOperationException)
        { Stop(); return Failure("worker_failed", Limit(exception.Message)); }
        finally { _requestGate.Release(); }
    }

    public void CancelWorker() => Stop();

    public ValueTask DisposeAsync()
    {
        Stop(); _requestGate.Dispose(); _integrityGate.Dispose(); return ValueTask.CompletedTask;
    }

    private async Task<bool> VerifyIntegrityAsync(CancellationToken cancellationToken)
    {
        if (_integrityVerified) return true;
        await _integrityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_integrityVerified) return true;
            if (!File.Exists(_options.ModelPath)) return false;
            await using FileStream stream = new(_options.ModelPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            _integrityVerified = string.Equals(actual, LocalMediaCapabilities.ModelSha256, StringComparison.Ordinal);
            return _integrityVerified;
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
            if (!File.Exists(executable) || (host is not null && !File.Exists(host)))
                throw new FileNotFoundException("The media worker is unavailable.", executable);
            var start = new ProcessStartInfo
            {
                FileName = host ?? executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
            };
            string workerThreads = _options.EffectiveWorkerThreads.ToString(CultureInfo.InvariantCulture);
            start.Environment["OMP_NUM_THREADS"] = workerThreads;
            start.Environment["OMP_THREAD_LIMIT"] = workerThreads;
            if (host is not null) start.ArgumentList.Add(executable);
            start.ArgumentList.Add("--serve");
            Add(start, "--model", Path.GetFullPath(_options.ModelPath));
            Add(start, "--threads", workerThreads);
            Add(start, "--idle-seconds", Math.Clamp((int)Math.Ceiling(_options.EffectiveWorkerIdleTimeout.TotalSeconds),
                1, 3600).ToString(CultureInfo.InvariantCulture));
            _worker = new Process { StartInfo = start };
            _worker.Start();
            _standardError = _worker.StandardError.ReadToEndAsync(CancellationToken.None);
            try { _worker.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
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

    private static void Add(ProcessStartInfo info, string name, string value)
    { info.ArgumentList.Add(name); info.ArgumentList.Add(value); }

    private static MediaWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, LocalMediaCapabilities.Version, code, message);

    private static string? Limit(string? value) => string.IsNullOrWhiteSpace(value)
        ? null : value.Trim()[..Math.Min(512, value.Trim().Length)];
}
