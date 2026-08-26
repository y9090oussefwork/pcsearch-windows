using System.IO;
using System.IO.Pipes;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Windows.Ntfs;

public sealed class JournalPipeClient : IChangeJournalReader
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private readonly string _pipeName;
    private readonly bool _requireTrustedServer;

    public JournalPipeClient()
        : this(JournalPipeProtocol.PipeName)
    {
    }

    public JournalPipeClient(string pipeName)
        : this(pipeName, true)
    {
    }

    internal JournalPipeClient(string pipeName, bool requireTrustedServer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _requireTrustedServer = requireTrustedServer;
    }

    public async Task<JournalSnapshot> QueryAsync(
        VolumeDescriptor volume,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            JournalServiceResponse response = await SendAsync(
                new JournalServiceRequest("query", volume, rootPath),
                cancellationToken).ConfigureAwait(false);
            if (response.Snapshot is not null)
            {
                return response.Snapshot;
            }

            return new JournalSnapshot(JournalAvailability.JournalUnavailable, 0, 0, 0, 0, response.Error);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return new JournalSnapshot(JournalAvailability.ServiceUnavailable, 0, 0, 0, 0, exception.Message);
        }
    }

    public async Task<JournalBatch> ReadAsync(
        VolumeDescriptor volume,
        string rootPath,
        ulong journalId,
        long startUsn,
        int maxRecords,
        CancellationToken cancellationToken = default)
    {
        JournalServiceResponse response = await SendAsync(
            new JournalServiceRequest("read", volume, rootPath, journalId, startUsn, maxRecords),
            cancellationToken).ConfigureAwait(false);
        if (response.Batch is not null)
        {
            return response.Batch;
        }

        throw new IOException(response.Error ?? "The journal service did not return a change batch.");
    }

    private async Task<JournalServiceResponse> SendAsync(JournalServiceRequest request, CancellationToken cancellationToken)
    {
        await using var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Impersonation);
        using var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectionTimeout.CancelAfter(ConnectionTimeout);
        try
        {
            await pipe.ConnectAsync(connectionTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The PCSearch journal service is not available.");
        }

        if (_requireTrustedServer)
        {
            EnsureLocalSystemServer(pipe);
        }

        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(RequestTimeout);
        try
        {
            await JournalPipeProtocol.WriteAsync(pipe, request, requestTimeout.Token).ConfigureAwait(false);
            return await JournalPipeProtocol.ReadAsync<JournalServiceResponse>(pipe, requestTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The PCSearch journal service did not answer in time.");
        }
    }

    private static void EnsureLocalSystemServer(NamedPipeClientStream pipe)
    {
        IntPtr ownerSid;
        IntPtr securityDescriptor;
        uint error = GetSecurityInfo(
            pipe.SafePipeHandle,
            SeObjectType.KernelObject,
            SecurityInformation.Owner,
            out ownerSid,
            out _,
            out _,
            out _,
            out securityDescriptor);
        if (error != 0)
        {
            throw new UnauthorizedAccessException(
                "The PCSearch journal service identity could not be verified.",
                new Win32Exception((int)error));
        }

        try
        {
            var owner = new SecurityIdentifier(ownerSid);
            if (!owner.IsWellKnown(WellKnownSidType.LocalSystemSid))
            {
                throw new UnauthorizedAccessException("The journal pipe is not owned by the LocalSystem service.");
            }
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
            {
                _ = LocalFree(securityDescriptor);
            }
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(
        Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid handle,
        SeObjectType objectType,
        SecurityInformation securityInformation,
        out IntPtr ownerSid,
        out IntPtr groupSid,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private enum SeObjectType : uint
    {
        KernelObject = 6,
    }

    [Flags]
    private enum SecurityInformation : uint
    {
        Owner = 0x00000001,
    }
}
