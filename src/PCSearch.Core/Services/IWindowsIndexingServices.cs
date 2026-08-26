using PCSearch.Core.Models;

namespace PCSearch.Core.Services;

public interface IVolumeDiscoveryService
{
    Task<IReadOnlyList<VolumeDescriptor>> DiscoverAsync(CancellationToken cancellationToken = default);
    Task<VolumeDescriptor?> FindForPathAsync(string path, CancellationToken cancellationToken = default);
}

public interface IChangeJournalReader
{
    Task<JournalSnapshot> QueryAsync(VolumeDescriptor volume, string rootPath, CancellationToken cancellationToken = default);
    Task<JournalBatch> ReadAsync(
        VolumeDescriptor volume,
        string rootPath,
        ulong journalId,
        long startUsn,
        int maxRecords,
        CancellationToken cancellationToken = default);
}

public interface IFileIdentityProvider
{
    bool TryGetIdentity(string path, out FileIdentity? identity);
}

public interface IIndexExclusionPolicy
{
    bool IsExcluded(string path);
}
