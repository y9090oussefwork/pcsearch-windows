using PCSearch.Core.Models;

namespace PCSearch.Core.Services;

public interface IFileScanner
{
    Task ScanAsync(IndexRoot root, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<IndexScanResult> ScanForCheckpointAsync(
        IndexRoot root,
        JournalSnapshot? baseline = null,
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task UpsertPathAsync(IndexRoot root, string path, CancellationToken cancellationToken = default);
    bool TryCreateMetadata(string path, out FileMetadata? metadata);
}
