using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using System.Diagnostics;
using System.Security.Principal;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Database;
using PCSearch.Indexer;

namespace PCSearch.Indexer.Tests;

public sealed class FileSystemScannerTests
{
    [Fact]
    public async Task ScanIndexesNestedArabicAndUnicodeNames()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(Path.Combine(rootPath, "مستندات"));
        await File.WriteAllTextAsync(Path.Combine(rootPath, "مستندات", "فاتورة الكهرباء.txt"), "content is intentionally not indexed");
        await File.WriteAllTextAsync(Path.Combine(rootPath, "Résumé.md"), "text");

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);

        await scanner.ScanAsync(root);

        Assert.Single(await store.SearchAsync("فاتورة"));
        IReadOnlyList<SearchResult> pathResults = await store.SearchAsync("مستندات");
        Assert.Equal(2, pathResults.Count);
        Assert.Contains(pathResults, result => result.Name == "فاتورة الكهرباء.txt");
        Assert.Single(await store.SearchAsync("RÉSUMÉ"));
        Assert.Equal(3, await store.CountAsync(root.Id));
    }

    [Fact]
    public async Task ScanIndexesWindowsLongPathsWithoutTruncatingUnicodeNames()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        string deepPath = rootPath;
        for (int index = 0; index < 5; index++)
        {
            deepPath = Path.Combine(deepPath, $"segment-{index:D2}-{new string('x', 44)}");
        }
        Directory.CreateDirectory(deepPath);
        string filePath = Path.Combine(deepPath, "نتيجة-طويلة-📁-searchable.txt");
        await File.WriteAllTextAsync(filePath, "long path fixture");
        Assert.True(filePath.Length > 260, $"Expected a path beyond MAX_PATH, got {filePath.Length} characters.");

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);

        await scanner.ScanAsync(root);

        SearchResult result = Assert.Single(await store.SearchAsync("طويلة-📁-search"));
        Assert.Equal(Path.GetFullPath(filePath), result.FullPath, ignoreCase: true);
    }

    [Fact]
    public async Task ScanSkipsPermissionDeniedSubtreeAndContinuesWithAccessibleFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        string restrictedPath = Path.Combine(rootPath, "restricted");
        Directory.CreateDirectory(restrictedPath);
        await File.WriteAllTextAsync(Path.Combine(rootPath, "accessible-result.txt"), "visible");
        await File.WriteAllTextAsync(Path.Combine(restrictedPath, "must-stay-hidden.txt"), "hidden");
        string sid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The current Windows SID is unavailable.");

        Assert.Equal(0, await RunIcaclsAsync(restrictedPath, "/inheritance:r", "/deny", $"*{sid}:(OI)(CI)(F)"));
        try
        {
            await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
            await store.InitializeAsync();
            IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
            var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);

            await scanner.ScanAsync(root);

            Assert.Single(await store.SearchAsync("accessible-result"));
            Assert.Empty(await store.SearchAsync("must-stay-hidden"));
        }
        finally
        {
            await RunIcaclsAsync(restrictedPath, "/remove:d", $"*{sid}");
            await RunIcaclsAsync(restrictedPath, "/inheritance:e");
        }
    }

    [Fact]
    public async Task SecondScanReconcilesDeletedFiles()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string filePath = Path.Combine(rootPath, "temporary.txt");
        await File.WriteAllTextAsync(filePath, "text");

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        await scanner.ScanAsync(root);
        File.Delete(filePath);

        await scanner.ScanAsync(await store.GetOrCreateRootAsync(rootPath));

        Assert.Empty(await store.SearchAsync("temporary"));
    }

    [Fact]
    public async Task ScanPreservesEveryPathForAnNtfsHardLinkIdentity()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(rootPath);
        string firstPath = Path.Combine(rootPath, "original.txt");
        string secondPath = Path.Combine(rootPath, "linked-name.txt");
        await File.WriteAllTextAsync(firstPath, "same NTFS stream");
        await File.WriteAllTextAsync(secondPath, "same NTFS stream");
        var identities = new FixedIdentityProvider(firstPath, secondPath);

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        VolumeDescriptor descriptor = new(
            "TEST|AABBCCDD", "volume", "NTFS", "AABBCCDD", Path.GetPathRoot(rootPath)!, "Test", true, false, false, true);
        IndexedVolume volume = await store.UpsertVolumeAsync(descriptor);
        IndexRoot root = await store.GetOrCreateRootForVolumeAsync(rootPath, volume.Id, descriptor.CurrentMountPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance, identityProvider: identities);

        await scanner.ScanAsync(root);

        Assert.Equal(2, await store.CountAsync(root.Id));
        Assert.Single(await store.SearchAsync("original"));
        Assert.Single(await store.SearchAsync("linked-name"));
        Assert.True(await store.HasMultiplePathsForIdentityAsync(root.Id, volume.Id, FixedIdentityProvider.Identity));
        Assert.True((await new IndexVerificationService(store).VerifyAsync(root)).IsConsistent);
    }

    [Fact]
    public async Task TargetedUpsertIndexesDirectoryReparsePointWithoutTraversingItsTarget()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        string outsidePath = Path.Combine(folder.Path, "outside");
        Directory.CreateDirectory(rootPath);
        Directory.CreateDirectory(outsidePath);
        await File.WriteAllTextAsync(Path.Combine(outsidePath, "must-not-be-indexed.txt"), "outside");
        string linkPath = Path.Combine(rootPath, "linked-directory");
        using (var process = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/d /c mklink /J \"{linkPath}\" \"{outsidePath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the junction creation command."))
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);

        await scanner.UpsertPathAsync(root, linkPath);

        Assert.Equal(1, await store.CountAsync(root.Id));
        Assert.Single(await store.SearchAsync("linked-directory"));
        Assert.Empty(await store.SearchAsync("must-not-be-indexed"));
        Directory.Delete(linkPath);
    }

    [Fact]
    public async Task InterruptedScanResumesFromDurableDirectoryQueue()
    {
        using var folder = new TemporaryFolder();
        string rootPath = Path.Combine(folder.Path, "root");
        Directory.CreateDirectory(Path.Combine(rootPath, "first"));
        Directory.CreateDirectory(Path.Combine(rootPath, "second"));
        await File.WriteAllTextAsync(Path.Combine(rootPath, "first", "one.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(rootPath, "second", "two.txt"), "two");

        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "data", "index.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
        var scanner = new FileSystemScanner(store, NullLogger<FileSystemScanner>.Instance);
        using var interrupted = new CancellationTokenSource();
        var progress = new InlineProgress<IndexProgress>(item =>
        {
            if (!item.IsComplete && item.CompletedDirectories >= 1)
            {
                interrupted.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scanner.ScanForCheckpointAsync(root, progress: progress, cancellationToken: interrupted.Token));
        Assert.True(await store.HasActiveScanAsync(root.Id));

        IndexScanResult resumed = await scanner.ScanForCheckpointAsync(root);
        Assert.True(resumed.Resumed);
        await store.CompleteScanAsync(root.Id, resumed.ScanVersion);

        Assert.False(await store.HasActiveScanAsync(root.Id));
        Assert.Equal(4, await store.CountAsync(root.Id));
        Assert.Single(await store.SearchAsync("one.txt"));
        Assert.Single(await store.SearchAsync("two.txt"));
    }

    private sealed class FixedIdentityProvider : IFileIdentityProvider
    {
        public const string Identity = "000000000000BEEF";
        private readonly HashSet<string> _paths;

        public FixedIdentityProvider(params string[] paths) =>
            _paths = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public bool TryGetIdentity(string path, out FileIdentity? identity)
        {
            string fullPath = Path.GetFullPath(path);
            string fileReference = _paths.Contains(fullPath)
                ? Identity
                : Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath)).ToString("X16", CultureInfo.InvariantCulture);
            identity = new FileIdentity(fileReference, null, "AABBCCDD");
            return true;
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static async Task<int> RunIcaclsAsync(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo("icacls.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(path);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("icacls.exe did not start.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
