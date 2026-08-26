using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;
using PCSearch.Windows.Ntfs;

namespace PCSearch.JournalService;

public sealed class JournalPipeWorker : BackgroundService
{
    private const int MaximumConcurrentClients = 4;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private readonly IChangeJournalReader _reader;
    private readonly IVolumeDiscoveryService _volumes;
    private readonly ILogger<JournalPipeWorker> _logger;
    private readonly string _pipeName;

    public JournalPipeWorker(
        IChangeJournalReader reader,
        IVolumeDiscoveryService volumes,
        ILogger<JournalPipeWorker> logger)
        : this(reader, volumes, logger, JournalPipeProtocol.PipeName)
    {
    }

    public JournalPipeWorker(
        IChangeJournalReader reader,
        IVolumeDiscoveryService volumes,
        ILogger<JournalPipeWorker> logger,
        string pipeName)
    {
        _reader = reader;
        _volumes = volumes;
        _logger = logger;
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("PCSearch journal service started");
        using var clientSlots = new SemaphoreSlim(MaximumConcurrentClients, MaximumConcurrentClients);
        var activeClients = new HashSet<Task>();
        var activeClientsSync = new object();
        while (!stoppingToken.IsCancellationRequested)
        {
            await clientSlots.WaitAsync(stoppingToken).ConfigureAwait(false);
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe(_pipeName);
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                Task client = HandleClientAsync(pipe, clientSlots, stoppingToken);
                pipe = null;
                lock (activeClientsSync)
                {
                    activeClients.Add(client);
                }

                _ = client.ContinueWith(
                    completed =>
                    {
                        lock (activeClientsSync)
                        {
                            activeClients.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                pipe?.Dispose();
                clientSlots.Release();
                break;
            }
            catch (Exception exception)
            {
                pipe?.Dispose();
                clientSlots.Release();
                _logger.LogWarning(exception, "Journal pipe accept failed");
                await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken).ConfigureAwait(false);
            }
        }

        Task[] remaining;
        lock (activeClientsSync)
        {
            remaining = activeClients.ToArray();
        }

        await Task.WhenAll(remaining).ConfigureAwait(false);
    }

    private async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        SemaphoreSlim clientSlots,
        CancellationToken stoppingToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                await ProcessClientAsync(pipe, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Journal pipe request failed");
            }
            finally
            {
                clientSlots.Release();
            }
        }
    }

    private async Task ProcessClientAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(RequestTimeout);
        CancellationToken requestToken = requestTimeout.Token;
        JournalServiceRequest request;
        try
        {
            request = await JournalPipeProtocol.ReadAsync<JournalServiceRequest>(
                pipe,
                requestToken,
                JournalPipeProtocol.MaximumRequestBytes).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or JsonException)
        {
            await JournalPipeProtocol.WriteAsync(pipe, new JournalServiceResponse(Error: "Invalid journal request."), requestToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (request.ProtocolVersion != JournalProtocolVersion.Current)
            {
                throw new InvalidDataException("Unsupported journal protocol version.");
            }

            string rootPath = ValidateRootAsClient(pipe, request.RootPath);
            VolumeDescriptor actualVolume = await _volumes.FindForPathAsync(rootPath, requestToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The requested volume is not mounted.");
            if (!string.Equals(actualVolume.StableVolumeId, request.Volume.StableVolumeId, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("The supplied volume identity does not match the requested root.");
            }

            JournalServiceResponse response = request.Operation switch
            {
                "query" => new JournalServiceResponse(
                    Snapshot: await _reader.QueryAsync(actualVolume, rootPath, requestToken).ConfigureAwait(false)),
                "read" => new JournalServiceResponse(
                    Batch: SanitizeResolvedPaths(
                        pipe,
                        await _reader.ReadAsync(
                            actualVolume,
                            rootPath,
                            request.JournalId,
                            request.StartUsn,
                            Math.Clamp(request.MaxRecords, 1, 65_536),
                            requestToken).ConfigureAwait(false))),
                _ => throw new InvalidDataException("Unknown journal request type."),
            };
            await JournalPipeProtocol.WriteAsync(pipe, response, requestToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(exception, "Journal request was rejected or could not be completed");
            await JournalPipeProtocol.WriteAsync(
                pipe,
                new JournalServiceResponse(Error: "The journal request could not be completed safely."),
                requestToken).ConfigureAwait(false);
        }
    }

    private static NamedPipeServerStream CreatePipe(string pipeName)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        SecurityIdentifier? serverIdentity = WindowsIdentity.GetCurrent().User;
        if (serverIdentity is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                serverIdentity,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            64 * 1024,
            64 * 1024,
            security);
    }

    private static string ValidateRootAsClient(NamedPipeServerStream pipe, string requestedRoot)
    {
        string rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requestedRoot));
        if (!Path.IsPathFullyQualified(rootPath) || rootPath.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Device paths are not accepted as index roots.");
        }

        bool accessible = false;
        pipe.RunAsClient(() =>
        {
            try
            {
                _ = File.GetAttributes(rootPath);
                using IEnumerator<string> enumerator = Directory.EnumerateFileSystemEntries(rootPath).GetEnumerator();
                _ = enumerator.MoveNext();
                accessible = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                accessible = false;
            }
        });
        if (!accessible)
        {
            throw new UnauthorizedAccessException("The pipe client cannot access the requested root.");
        }

        return rootPath;
    }

    private static JournalBatch SanitizeResolvedPaths(NamedPipeServerStream pipe, JournalBatch batch)
    {
        var sanitized = new List<JournalChange>(batch.Changes.Count);
        foreach (JournalChange change in batch.Changes)
        {
            string? visiblePath = change.ResolvedPath;
            if (visiblePath is not null)
            {
                bool accessible = false;
                pipe.RunAsClient(() =>
                {
                    try
                    {
                        _ = File.GetAttributes(visiblePath);
                        accessible = true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        accessible = false;
                    }
                });
                if (!accessible)
                {
                    visiblePath = null;
                }
            }

            sanitized.Add(change with { ResolvedPath = visiblePath });
        }

        return batch with { Changes = sanitized };
    }
}
