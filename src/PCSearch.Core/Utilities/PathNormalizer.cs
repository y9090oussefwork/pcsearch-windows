using System.Text;

namespace PCSearch.Core.Utilities;

public static class PathNormalizer
{
    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Normalize(NormalizationForm.FormKC);

        if (fullPath.Length == 2 && fullPath[1] == Path.VolumeSeparatorChar)
        {
            fullPath += Path.DirectorySeparatorChar;
        }

        return fullPath.ToUpperInvariant();
    }

    public static string NormalizeSearchText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
    }

    public static bool IsSameOrDescendant(string candidate, string parent)
    {
        string normalizedCandidate = NormalizePath(candidate);
        string normalizedParent = NormalizePath(parent);
        if (string.Equals(normalizedCandidate, normalizedParent, StringComparison.Ordinal))
        {
            return true;
        }

        string parentWithSeparator = normalizedParent.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedParent
            : normalizedParent + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(parentWithSeparator, StringComparison.Ordinal);
    }
}
