using Microsoft.Extensions.Logging;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;
using System.Diagnostics;

namespace PCSearch.Indexer;

public sealed class FileSystemScanner : IFileScanner
{
    private const int BatchSize = 1024;
    private readonly IIndexStore _store;
    private readonly ILogger<FileSystemScanner> _logger;
    private readonly IIndexExclusionPolicy _exclusions;
    private readonly IFileIdentityProvider? _identityProvider;

    public FileSystemScanner(
        IIndexStore store,
        ILogger<FileSystemScanner> logger,
        IIndexExclusionPolicy? exclusions = null,
        IFileIdentityProvider? identityProvider = null)
    {
        _store = store;
        _logger = logger;
        _exclusions = exclusions ?? new IndexExclusionPolicy();
        _identityProvider = identityProvider;
    }

    public async Task ScanAsync(IndexRoot root, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        IndexScanResult scan = await ScanForCheckpointAsync(root, null, progress, cancellationToken).ConfigureAwait(false);
        await _store.CompleteScanAsync(root.Id, scan.ScanVersion, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IndexScanResult> ScanForCheckpointAsync(
        IndexRoot root,
        JournalSnapshot? baseline = null,
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(root.Path))
        {
            throw new DirectoryNotFoundException($"The indexed folder does not exist: {root.Path}");
        }

        IndexScanSession session = await _store.BeginOrResumeScanAsync(
            root.Id,
            root.Path,
            baseline,
            cancellationToken).ConfigureAwait(false);
        bool wasResumed = session.IsResumed;
        long startingDiscovered = session.Discovered;
        var elapsed = Stopwatch.StartNew();
        ReportProgress(root.Path, session, wasResumed, elapsed, startingDiscovered, progress);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root.Path))
            {
                throw new DirectoryNotFoundException($"The indexed location is no longer available: {root.Path}");
            }

            IReadOnlyList<string> pending = await _store.GetPendingScanDirectoriesAsync(
                root.Id,
                session.ScanVersion,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (pending.Count == 0)
            {
                break;
            }

            string directory = pending[0];
            long directoryDiscovered = 0;
            long directoryIndexed = 0;
            long directorySkipped = 0;
            var batch = new List<FileMetadata>(BatchSize);
            var discoveredDirectories = new List<string>();
            if (!Directory.Exists(directory))
            {
                session = await _store.CheckpointScanDirectoryAsync(
                    root.Id,
                    session.ScanVersion,
                    directory,
                    [],
                    0,
                    0,
                    1,
                    cancellationToken).ConfigureAwait(false);
                session = session with { IsResumed = wasResumed };
                ReportProgress(root.Path, session, wasResumed, elapsed, startingDiscovered, progress, directory);
                continue;
            }

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception exception) when (IsRecoverableFileSystemException(exception))
            {
                if (!Directory.Exists(root.Path))
                {
                    throw new DirectoryNotFoundException($"The indexed location is no longer available: {root.Path}", exception);
                }

                await _store.PreserveSubtreeForScanAsync(
                    root.Id,
                    session.ScanVersion,
                    directory,
                    cancellationToken).ConfigureAwait(false);
                session = await _store.CheckpointScanDirectoryAsync(
                    root.Id,
                    session.ScanVersion,
                    directory,
                    [],
                    0,
                    0,
                    1,
                    cancellationToken).ConfigureAwait(false);
                session = session with { IsResumed = wasResumed };
                _logger.LogWarning(exception, "Skipping inaccessible directory {DirectoryPath}", directory);
                ReportProgress(root.Path, session, wasResumed, elapsed, startingDiscovered, progress, directory);
                continue;
            }

            try
            {
                foreach (string entryPath in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    directoryDiscovered++;
                    if (_exclusions.IsExcluded(entryPath))
                    {
                        directorySkipped++;
                        continue;
                    }

                    try
                    {
                        FileMetadata metadata = CreateMetadataWithIdentity(entryPath);
                        batch.Add(metadata);
                        directoryIndexed++;

                        if (metadata.IsDirectory && !metadata.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            discoveredDirectories.Add(entryPath);
                        }
                    }
                    catch (Exception exception) when (IsRecoverableFileSystemException(exception))
                    {
                        directorySkipped++;
                        _logger.LogDebug(exception, "Skipping filesystem entry {EntryPath}", entryPath);
                    }

                    if (batch.Count >= BatchSize)
                    {
                        await _store.UpsertBatchAsync(root.Id, session.ScanVersion, batch, cancellationToken).ConfigureAwait(false);
                        batch.Clear();
                        ReportProgress(
                            root.Path,
                            session,
                            wasResumed,
                            elapsed,
                            startingDiscovered,
                            progress,
                            entryPath,
                            directoryDiscovered,
                            directoryIndexed,
                            directorySkipped,
                            discoveredDirectories.Count);
                    }
                }
            }
            catch (Exception exception) when (IsRecoverableFileSystemException(exception))
            {
                if (!Directory.Exists(root.Path))
                {
                    throw new DirectoryNotFoundException($"The indexed location is no longer available: {root.Path}", exception);
                }

                directorySkipped++;
                if (exception is not DirectoryNotFoundException and not FileNotFoundException)
                {
                    await _store.PreserveSubtreeForScanAsync(
                        root.Id,
                        session.ScanVersion,
                        directory,
                        cancellationToken).ConfigureAwait(false);
                }
                _logger.LogWarning(exception, "Enumeration stopped early for {DirectoryPath}", directory);
            }

            if (batch.Count > 0)
            {
                await _store.UpsertBatchAsync(root.Id, session.ScanVersion, batch, cancellationToken).ConfigureAwait(false);
            }

            session = await _store.CheckpointScanDirectoryAsync(
                root.Id,
                session.ScanVersion,
                directory,
                discoveredDirectories,
                directoryDiscovered,
                directoryIndexed,
                directorySkipped,
                cancellationToken).ConfigureAwait(false);
            session = session with { IsResumed = wasResumed };
            ReportProgress(root.Path, session, wasResumed, elapsed, startingDiscovered, progress, directory);
        }

        ReportProgress(root.Path, session, wasResumed, elapsed, startingDiscovered, progress, isComplete: true);
        _logger.LogInformation(
            "Indexed {IndexedCount} entries under {RootPath}; skipped {SkippedCount}",
            session.Indexed,
            root.Path,
            session.Skipped);
        return new IndexScanResult(session.ScanVersion, session.Baseline, wasResumed);
    }

    private static void ReportProgress(
        string rootPath,
        IndexScanSession session,
        bool wasResumed,
        Stopwatch elapsed,
        long startingDiscovered,
        IProgress<IndexProgress>? progress,
        string? currentPath = null,
        long partialDiscovered = 0,
        long partialIndexed = 0,
        long partialSkipped = 0,
        long newlyDiscoveredDirectories = 0,
        bool isComplete = false)
    {
        if (progress is null)
        {
            return;
        }

        long discovered = session.Discovered + partialDiscovered;
        long indexed = session.Indexed + partialIndexed;
        long skipped = session.Skipped + partialSkipped;
        long pendingDirectories = session.PendingDirectories + newlyDiscoveredDirectories;
        long completedDirectories = session.CompletedDirectories;
        double seconds = Math.Max(0.001, elapsed.Elapsed.TotalSeconds);
        double rate = Math.Max(0, discovered - startingDiscovered) / seconds;
        long? estimatedTotal = null;
        if (isComplete)
        {
            estimatedTotal = Math.Max(1, discovered);
        }
        else if (session.KnownItemCount > 0)
        {
            estimatedTotal = Math.Max(session.KnownItemCount, discovered);
        }

        if (!isComplete && completedDirectories >= 32 && discovered > 0)
        {
            double averageItemsPerDirectory = discovered / (double)completedDirectories;
            long dynamicEstimate = discovered + (long)Math.Ceiling(averageItemsPerDirectory * pendingDirectories);
            estimatedTotal = Math.Max(estimatedTotal ?? 0, dynamicEstimate);
        }

        TimeSpan? remaining = null;
        if (elapsed.Elapsed >= TimeSpan.FromSeconds(3)
            && rate >= 1
            && estimatedTotal is long total
            && total > discovered)
        {
            double remainingSeconds = (total - discovered) / rate;
            if (remainingSeconds <= TimeSpan.FromDays(30).TotalSeconds)
            {
                remaining = TimeSpan.FromSeconds(remainingSeconds);
            }
        }

        progress.Report(new IndexProgress(
            rootPath,
            discovered,
            indexed,
            skipped,
            isComplete,
            currentPath,
            completedDirectories,
            pendingDirectories,
            wasResumed,
            rate,
            estimatedTotal,
            remaining));
    }

    public async Task UpsertPathAsync(IndexRoot root, string path, CancellationToken cancellationToken = default)
    {
        if (!PathNormalizer.IsSameOrDescendant(path, root.Path))
        {
            return;
        }

        if (_exclusions.IsExcluded(path))
        {
            return;
        }

        if (File.Exists(path))
        {
            await _store.UpsertAsync(root.Id, root.ScanVersion, CreateMetadataWithIdentity(path), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!Directory.Exists(path))
        {
            return;
        }

        FileMetadata rootMetadata = CreateMetadataWithIdentity(path);
        var batch = new List<FileMetadata>(BatchSize) { rootMetadata };
        if (rootMetadata.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            await _store.UpsertBatchAsync(root.Id, root.ScanVersion, batch, cancellationToken).ConfigureAwait(false);
            return;
        }

        var directories = new Stack<string>();
        directories.Push(path);

        while (directories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = directories.Pop();
            try
            {
                foreach (string entryPath in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (_exclusions.IsExcluded(entryPath))
                    {
                        continue;
                    }

                    FileMetadata metadata = CreateMetadataWithIdentity(entryPath);
                    batch.Add(metadata);
                    if (metadata.IsDirectory && !metadata.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        directories.Push(entryPath);
                    }

                    if (batch.Count >= BatchSize)
                    {
                        await _store.UpsertBatchAsync(root.Id, root.ScanVersion, batch, cancellationToken).ConfigureAwait(false);
                        batch.Clear();
                    }
                }
            }
            catch (Exception exception) when (IsRecoverableFileSystemException(exception))
            {
                _logger.LogDebug(exception, "Targeted indexing skipped {DirectoryPath}", directory);
            }
        }

        if (batch.Count > 0)
        {
            await _store.UpsertBatchAsync(root.Id, root.ScanVersion, batch, cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryCreateMetadata(string path, out FileMetadata? metadata)
    {
        try
        {
            if (_exclusions.IsExcluded(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                metadata = null;
                return false;
            }

            metadata = CreateMetadataWithIdentity(path);
            return true;
        }
        catch (Exception exception) when (IsRecoverableFileSystemException(exception))
        {
            _logger.LogDebug(exception, "Metadata could not be read for {Path}", path);
            metadata = null;
            return false;
        }
    }

    private FileMetadata CreateMetadataWithIdentity(string path)
    {
        FileMetadata metadata = CreateMetadata(path);
        if (_identityProvider is null || !_identityProvider.TryGetIdentity(path, out FileIdentity? identity) || identity is null)
        {
            return metadata with
            {
                ContentNeedsReindex = !metadata.IsDirectory,
                OcrNeedsReindex = !metadata.IsDirectory,
                EmbeddingNeedsReindex = !metadata.IsDirectory,
            };
        }

        string? parentReference = identity.ParentFileReference;
        if (parentReference is null)
        {
            string? parentPath = Path.GetDirectoryName(metadata.FullPath);
            if (!string.IsNullOrEmpty(parentPath)
                && _identityProvider.TryGetIdentity(parentPath, out FileIdentity? parentIdentity))
            {
                parentReference = parentIdentity?.FileReference;
            }
        }

        return metadata with
        {
            FileReference = identity.FileReference,
            ParentFileReference = parentReference,
            ContentNeedsReindex = !metadata.IsDirectory,
            OcrNeedsReindex = !metadata.IsDirectory,
            EmbeddingNeedsReindex = !metadata.IsDirectory,
        };
    }

    internal static FileMetadata CreateMetadata(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        bool isDirectory = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        info.Refresh();
        long size = isDirectory ? 0 : ((FileInfo)info).Length;
        string fullPath = Path.GetFullPath(path);
        string name = info.Name;

        return new FileMetadata(
            name,
            fullPath,
            PathNormalizer.NormalizeSearchText(name),
            PathNormalizer.NormalizePath(fullPath),
            isDirectory ? string.Empty : info.Extension.ToUpperInvariant(),
            size,
            info.CreationTimeUtc,
            info.LastWriteTimeUtc,
            DateTime.UtcNow,
            attributes,
            isDirectory);
    }

    private static bool IsRecoverableFileSystemException(Exception exception) =>
        exception is UnauthorizedAccessException
            or IOException
            or PathTooLongException
            or DirectoryNotFoundException
            or FileNotFoundException
            or System.Security.SecurityException;
}
