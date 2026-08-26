using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using PCSearch.Core.Models;

namespace PCSearch.Duplicates;

public sealed record DuplicateHashingOptions(
    string WorkerExecutablePath,
    TimeSpan? HashTimeout = null,
    TimeSpan? BackgroundRateLimit = null,
    string? WorkerHostPath = null)
{
    public TimeSpan EffectiveHashTimeout => HashTimeout ?? TimeSpan.FromMinutes(10);
    public TimeSpan EffectiveBackgroundRateLimit => BackgroundRateLimit ?? TimeSpan.FromMilliseconds(100);
}

public sealed class DuplicateHashWorkerClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly DuplicateHashingOptions _options;

    public DuplicateHashWorkerClient(DuplicateHashingOptions options)
    {
        _options = options;
    }

    public async Task<DuplicateHashWorkerResponse> ComputeAsync(
        DuplicateHashCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem)
        {
            return Failure("system_account_forbidden", "Duplicate hashing never runs as LocalSystem.");
        }

        string workerPath = Path.GetFullPath(_options.WorkerExecutablePath);
        string? hostPath = string.IsNullOrWhiteSpace(_options.WorkerHostPath) ? null : Path.GetFullPath(_options.WorkerHostPath);
        if (!File.Exists(workerPath) || (hostPath is not null && !File.Exists(hostPath)))
        {
            return Failure("worker_missing", "The local duplicate hashing worker is unavailable.");
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = hostPath ?? workerPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!,
            };
            if (hostPath is not null)
            {
                startInfo.ArgumentList.Add(workerPath);
            }

            AddArgument(startInfo, "--path", Path.GetFullPath(candidate.FullPath));
            AddArgument(startInfo, "--kind", candidate.HashKind == DuplicateHashKind.Quick ? "quick" : "full");
            AddArgument(startInfo, "--expected-size", candidate.Size.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--expected-modified-ticks", candidate.ModifiedUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return Failure("worker_failed", "The hashing worker could not start.");
            }

            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                // Best effort: the worker also lowers its own priority.
            }

            Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = new CancellationTokenSource(_options.EffectiveHashTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                return Failure("timeout", "Hashing exceeded its time limit.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            string output = await outputTask.ConfigureAwait(false);
            string error = await errorTask.ConfigureAwait(false);
            try
            {
                return JsonSerializer.Deserialize<DuplicateHashWorkerResponse>(output, JsonOptions)
                    ?? Failure("invalid_worker_response", Limit(error));
            }
            catch (JsonException)
            {
                return Failure("invalid_worker_response", Limit(error));
            }
        }
        catch (Exception exception) when (exception is IOException
            or Win32Exception
            or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return Failure("worker_failed", Limit(exception.Message));
        }
    }

    private static void AddArgument(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(value);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
        }
    }

    private static DuplicateHashWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, DuplicateHashCapabilities.Version, code, message);

    private static string Limit(string value) => value[..Math.Min(value.Length, 512)];
}
