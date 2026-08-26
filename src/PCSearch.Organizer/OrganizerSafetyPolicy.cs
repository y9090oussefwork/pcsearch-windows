namespace PCSearch.Organizer;

public sealed record OrganizerSafetyOptions(IReadOnlyCollection<string>? ExplicitTestRoots = null);

public sealed class OrganizerSafetyPolicy
{
    private static readonly HashSet<string> RiskySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata", "appdata",
        ".git", ".hg", ".svn", "node_modules", ".nuget", "packages", "package cache",
        "bin", "obj", "build", "dist", "target", "steam", "steamapps", "epic games",
        "xboxgames", "cache", "caches",
    };

    private static readonly string[] RepositoryMarkers =
    [
        ".git", ".hg", ".svn", "package.json", "pnpm-workspace.yaml", "yarn.lock",
        "Cargo.toml", "go.mod", "pyproject.toml", "composer.json", "Directory.Build.props",
    ];

    private readonly string[] _explicitTestRoots;

    public OrganizerSafetyPolicy(OrganizerSafetyOptions? options = null)
    {
        _explicitTestRoots = (options?.ExplicitTestRoots ?? [])
            .Select(static path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .ToArray();
    }

    public OrganizerSafetyResult EvaluateRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return Deny("root_required", "Choose a specific indexed folder first.");
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Deny("invalid_root", "The selected folder path is invalid.");
        }

        if (!Directory.Exists(root))
        {
            return Deny("root_offline", "The selected folder is offline or no longer exists.");
        }

        if (Directory.GetParent(root) is null)
        {
            return Deny("drive_root_forbidden", "Choose a smaller personal folder, not an entire drive.");
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Deny("root_unreadable", "PCSearch could not safely inspect this folder.");
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return Deny("reparse_root_forbidden", "Linked and redirected folders are not organizer targets.");
        }

        string? explicitTestRoot = _explicitTestRoots.FirstOrDefault(allowed => IsWithin(root, allowed));
        foreach (string protectedPath in GetProtectedPaths())
        {
            if (IsWithin(root, protectedPath))
            {
                return Deny("protected_root", "Windows, application, and profile data folders are never reorganized.");
            }
        }

        for (DirectoryInfo? current = new(root); current is not null; current = current.Parent)
        {
            if (RiskySegments.Contains(current.Name))
            {
                return Deny("protected_context", "Package, build, game, and application folders are never reorganized.");
            }

            bool inspectRepositoryMarkers = explicitTestRoot is null || IsWithin(current.FullName, explicitTestRoot);
            if (inspectRepositoryMarkers && ContainsRepositoryMarker(current.FullName))
            {
                return Deny("source_repository", "Source repositories are never reorganized.");
            }
        }

        try
        {
            int dllCount = Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly).Take(2).Count();
            bool hasExecutable = Directory.EnumerateFiles(root, "*.exe", SearchOption.TopDirectoryOnly).Any();
            bool hasGameMarker = File.Exists(Path.Combine(root, "steam_appid.txt"))
                || File.Exists(Path.Combine(root, "appmanifest.acf"));
            if (hasGameMarker || (hasExecutable && dllCount > 0))
            {
                return Deny("application_directory", "This looks like an application or game folder, so no suggestions were made.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Deny("root_unreadable", "PCSearch could not safely inspect this folder.");
        }

        return OrganizerSafetyResult.Allowed;
    }

    public static bool IsSafeDestination(string rootPath, string destinationPath)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string organizerRoot = Path.Combine(root, OrganizerCapabilities.DestinationFolderName);
        return IsWithin(Path.GetFullPath(destinationPath), organizerRoot);
    }

    public static bool IsWithin(string candidatePath, string parentPath)
    {
        string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentPath));
        return string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsRepositoryMarker(string path)
    {
        foreach (string marker in RepositoryMarkers)
        {
            if (File.Exists(Path.Combine(path, marker)) || Directory.Exists(Path.Combine(path, marker)))
            {
                return true;
            }
        }

        try
        {
            return Directory.EnumerateFiles(path, "*.sln", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(path, "*.csproj", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static IEnumerable<string> GetProtectedPaths()
    {
        Environment.SpecialFolder[] folders =
        [
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
        ];
        foreach (Environment.SpecialFolder folder in folders)
        {
            string path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path))
            {
                yield return Path.GetFullPath(path);
            }
        }
    }

    private static OrganizerSafetyResult Deny(string code, string message) => new(false, code, message);
}
