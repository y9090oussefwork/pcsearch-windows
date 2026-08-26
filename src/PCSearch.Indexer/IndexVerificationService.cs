using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Indexer;

public sealed class IndexVerificationService
{
    private readonly IIndexStore _store;
    private readonly IIndexExclusionPolicy _exclusions;

    public IndexVerificationService(IIndexStore store, IIndexExclusionPolicy? exclusions = null)
    {
        _store = store;
        _exclusions = exclusions ?? new IndexExclusionPolicy();
    }

    public async Task<IndexVerificationReport> VerifyAsync(IndexRoot root, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<IndexedEntrySnapshot> indexed = await _store.ReadSnapshotAsync(root.Id, cancellationToken).ConfigureAwait(false);
        Dictionary<string, FileMetadata> actual = Enumerate(root.Path, cancellationToken);
        var indexedByPath = indexed.ToDictionary(entry => entry.NormalizedPath, StringComparer.Ordinal);
        string[] missing = actual.Keys
            .Except(indexedByPath.Keys, StringComparer.Ordinal)
            .Select(path => actual[path].FullPath)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] extra = indexedByPath.Keys
            .Except(actual.Keys, StringComparer.Ordinal)
            .Select(path => indexedByPath[path].FullPath)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] wrong = actual.Keys
            .Intersect(indexedByPath.Keys, StringComparer.Ordinal)
            .Where(path => !MetadataMatches(actual[path], indexedByPath[path]))
            .Select(path => actual[path].FullPath)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] duplicatePaths = indexed
            .GroupBy(entry => entry.NormalizedPath, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new IndexVerificationReport(missing, extra, wrong, duplicatePaths);
    }

    private Dictionary<string, FileMetadata> Enumerate(string rootPath, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, FileMetadata>(StringComparer.Ordinal);
        var directories = new Stack<string>();
        directories.Push(rootPath);
        while (directories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = directories.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_exclusions.IsExcluded(child))
                {
                    continue;
                }

                try
                {
                    FileMetadata metadata = FileSystemScanner.CreateMetadata(child);
                    entries[metadata.NormalizedPath] = metadata;
                    if (metadata.IsDirectory && !metadata.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        directories.Push(child);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return entries;
    }

    private static bool MetadataMatches(FileMetadata actual, IndexedEntrySnapshot indexed) =>
        string.Equals(actual.Name, indexed.Name, StringComparison.Ordinal)
        && string.Equals(actual.FullPath, indexed.FullPath, StringComparison.Ordinal)
        && actual.Size == indexed.Size
        && actual.IsDirectory == indexed.IsDirectory;
}
