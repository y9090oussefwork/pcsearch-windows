using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Indexer;

public sealed class IndexExclusionPolicy : IIndexExclusionPolicy
{
    private readonly string[] _excludedRoots;

    public IndexExclusionPolicy(IEnumerable<string>? excludedRoots = null)
    {
        _excludedRoots = (excludedRoots ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool IsExcluded(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        return _excludedRoots.Any(root => PathNormalizer.IsSameOrDescendant(fullPath, root));
    }
}
