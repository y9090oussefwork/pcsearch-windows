using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers.Binary;
using System.IO.Pipes;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.JournalService;
using PCSearch.Windows.Ntfs;

namespace PCSearch.Windows.Tests;

public sealed class JournalPipeSecurityTests
{
    [Fact(Timeout = 10_000)]
    public async Task AuthenticatedLocalClientCanOnlyRequestMatchingAccessibleRoot()
    {
        using var folder = new TemporaryFolder();
        VolumeDescriptor volume = new(
            "PIPE-TEST|12345678",
            "\\\\?\\Volume{12345678-1234-1234-1234-123456789ABC}\\",
            "NTFS",
            "12345678",
            Path.GetPathRoot(folder.Path)!,
            "Pipe Test",
            true,
            false,
            false,
            true);
        string pipeName = $"PCSearchJournal-Test-{Guid.NewGuid():N}";
        var worker = new JournalPipeWorker(
            new FakeJournalReader(),
            new FakeVolumeDiscovery(volume),
            NullLogger<JournalPipeWorker>.Instance,
            pipeName);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var client = new JournalPipeClient(pipeName, requireTrustedServer: false);
            JournalSnapshot accepted = await client.QueryAsync(volume, folder.Path);
            Assert.Equal(JournalAvailability.Available, accepted.Availability);
            Assert.Equal((ulong)42, accepted.JournalId);

            JournalSnapshot rejected = await client.QueryAsync(volume with { StableVolumeId = "SPOOFED" }, folder.Path);
            Assert.Equal(JournalAvailability.JournalUnavailable, rejected.Availability);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task DefaultClientRejectsPipeNotOwnedByLocalSystem()
    {
        using var folder = new TemporaryFolder();
        VolumeDescriptor volume = CreateVolume(folder.Path);
        string pipeName = $"PCSearchJournal-Untrusted-{Guid.NewGuid():N}";
        var worker = CreateWorker(volume, pipeName);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            JournalSnapshot result = await new JournalPipeClient(pipeName).QueryAsync(volume, folder.Path);
            Assert.Equal(JournalAvailability.ServiceUnavailable, result.Availability);
            Assert.Contains("LocalSystem", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task SlowClientDoesNotBlockOtherAuthenticatedClients()
    {
        using var folder = new TemporaryFolder();
        VolumeDescriptor volume = CreateVolume(folder.Path);
        string pipeName = $"PCSearchJournal-Slow-{Guid.NewGuid():N}";
        var worker = CreateWorker(volume, pipeName);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await using var slowClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await slowClient.ConnectAsync(2_000);

            JournalSnapshot result = await new JournalPipeClient(pipeName, requireTrustedServer: false).QueryAsync(volume, folder.Path);
            Assert.True(
                result.Availability == JournalAvailability.Available,
                result.Diagnostic);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task OversizedMalformedAndWrongVersionRequestsDoNotStopService()
    {
        using var folder = new TemporaryFolder();
        VolumeDescriptor volume = CreateVolume(folder.Path);
        string pipeName = $"PCSearchJournal-Malformed-{Guid.NewGuid():N}";
        var worker = CreateWorker(volume, pipeName);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await using (var oversized = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await oversized.ConnectAsync(2_000);
                byte[] header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, JournalPipeProtocol.MaximumRequestBytes + 1);
                await oversized.WriteAsync(header);
                JournalServiceResponse response = await JournalPipeProtocol.ReadAsync<JournalServiceResponse>(oversized, CancellationToken.None);
                Assert.NotNull(response.Error);
            }

            await using (var malformed = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await malformed.ConnectAsync(2_000);
                byte[] payload = "{"u8.ToArray();
                byte[] header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                await malformed.WriteAsync(header);
                await malformed.WriteAsync(payload);
                JournalServiceResponse response = await JournalPipeProtocol.ReadAsync<JournalServiceResponse>(malformed, CancellationToken.None);
                Assert.NotNull(response.Error);
            }

            await using (var wrongVersion = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await wrongVersion.ConnectAsync(2_000);
                await JournalPipeProtocol.WriteAsync(
                    wrongVersion,
                    new JournalServiceRequest("query", volume, folder.Path, ProtocolVersion: 999),
                    CancellationToken.None);
                JournalServiceResponse response = await JournalPipeProtocol.ReadAsync<JournalServiceResponse>(wrongVersion, CancellationToken.None);
                Assert.NotNull(response.Error);
            }

            var client = new JournalPipeClient(pipeName, requireTrustedServer: false);
            for (int index = 0; index < 40; index++)
            {
                Assert.Equal(JournalAvailability.Available, (await client.QueryAsync(volume, folder.Path)).Availability);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    private static JournalPipeWorker CreateWorker(VolumeDescriptor volume, string pipeName) =>
        new(
            new FakeJournalReader(),
            new FakeVolumeDiscovery(volume),
            NullLogger<JournalPipeWorker>.Instance,
            pipeName);

    private static VolumeDescriptor CreateVolume(string rootPath) => new(
        "PIPE-TEST|12345678",
        "\\\\?\\Volume{12345678-1234-1234-1234-123456789ABC}\\",
        "NTFS",
        "12345678",
        Path.GetPathRoot(rootPath)!,
        "Pipe Test",
        true,
        false,
        false,
        true);

    private sealed class FakeJournalReader : IChangeJournalReader
    {
        public Task<JournalSnapshot> QueryAsync(VolumeDescriptor volume, string rootPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new JournalSnapshot(JournalAvailability.Available, 42, 10, 20, 10));

        public Task<JournalBatch> ReadAsync(
            VolumeDescriptor volume,
            string rootPath,
            ulong journalId,
            long startUsn,
            int maxRecords,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new JournalBatch(journalId, startUsn, startUsn, []));
    }

    private sealed class FakeVolumeDiscovery(VolumeDescriptor volume) : IVolumeDiscoveryService
    {
        public Task<IReadOnlyList<VolumeDescriptor>> DiscoverAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VolumeDescriptor>>([volume]);

        public Task<VolumeDescriptor?> FindForPathAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<VolumeDescriptor?>(volume);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.PipeTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }

}
