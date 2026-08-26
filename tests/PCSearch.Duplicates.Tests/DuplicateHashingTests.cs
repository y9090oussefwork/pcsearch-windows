using System.Security.Cryptography;
using PCSearch.Core.Models;
using PCSearch.Duplicates;

namespace PCSearch.Duplicates.Tests;

public sealed class DuplicateHashingTests
{
    [Fact]
    public async Task QuickFingerprintSamplesLargeFileWhileFullHashMatchesSha256()
    {
        using var folder = new TemporaryFolder();
        string path = Path.Combine(folder.Path, "large.bin");
        byte[] content = new byte[2 * 1024 * 1024];
        RandomNumberGenerator.Fill(content);
        await File.WriteAllBytesAsync(path, content);
        FileInfo source = new(path);
        byte[] before = await File.ReadAllBytesAsync(path);
        var quickRequest = new DuplicateHashWorkerRequest(
            path,
            DuplicateHashKind.Quick,
            source.Length,
            source.LastWriteTimeUtc.Ticks);

        DuplicateHashWorkerResponse quick = await DuplicateFileHasher.ComputeAsync(quickRequest);
        DuplicateHashWorkerResponse full = await DuplicateFileHasher.ComputeAsync(quickRequest with { Kind = DuplicateHashKind.Full });

        Assert.True(quick.Success, quick.ErrorCode);
        Assert.Equal(3L * DuplicateHashCapabilities.SampleBytes, quick.BytesRead);
        Assert.True(full.Success, full.ErrorCode);
        Assert.Equal(source.Length, full.BytesRead);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), full.Hash);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task QuickFingerprintRejectsSameSizeFileWhenSampledContentDiffers()
    {
        using var folder = new TemporaryFolder();
        string firstPath = Path.Combine(folder.Path, "first.bin");
        string secondPath = Path.Combine(folder.Path, "second.bin");
        byte[] first = new byte[512 * 1024];
        byte[] second = new byte[first.Length];
        first[first.Length / 2] = 1;
        second[second.Length / 2] = 2;
        await File.WriteAllBytesAsync(firstPath, first);
        await File.WriteAllBytesAsync(secondPath, second);

        DuplicateHashWorkerResponse firstHash = await HashAsync(firstPath, DuplicateHashKind.Quick);
        DuplicateHashWorkerResponse secondHash = await HashAsync(secondPath, DuplicateHashKind.Quick);

        Assert.True(firstHash.Success);
        Assert.True(secondHash.Success);
        Assert.NotEqual(firstHash.Hash, secondHash.Hash);
    }

    [Fact]
    public async Task IsolatedWorkerReturnsExactHashAndRejectsStaleMetadata()
    {
        using var folder = new TemporaryFolder();
        string path = Path.Combine(folder.Path, "worker-source.txt");
        await File.WriteAllTextAsync(path, "offline exact duplicate worker acceptance");
        FileInfo source = new(path);
        string repositoryRoot = FindRepositoryRoot();
        string workerDll = Path.Combine(
            repositoryRoot,
            "src",
            "PCSearch.DuplicateWorker",
            "bin",
            "Debug",
            "net10.0-windows",
            "win-x64",
            "PCSearch.DuplicateWorker.dll");
        string dotnet = Path.Combine(repositoryRoot, ".tools", "dotnet", "dotnet.exe");
        var client = new DuplicateHashWorkerClient(new DuplicateHashingOptions(
            workerDll,
            HashTimeout: TimeSpan.FromSeconds(20),
            WorkerHostPath: dotnet));
        var candidate = new DuplicateHashCandidate(
            "p:test",
            path,
            source.Length,
            source.LastWriteTimeUtc,
            DuplicateHashKind.Full);

        DuplicateHashWorkerResponse response = await client.ComputeAsync(candidate);
        DuplicateHashWorkerResponse stale = await client.ComputeAsync(candidate with { Size = candidate.Size + 1 });

        Assert.True(response.Success, response.ErrorCode);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), response.Hash);
        Assert.False(stale.Success);
        Assert.Equal("source_changed", stale.ErrorCode);
    }

    private static async Task<DuplicateHashWorkerResponse> HashAsync(string path, DuplicateHashKind kind)
    {
        FileInfo source = new(path);
        return await DuplicateFileHasher.ComputeAsync(new DuplicateHashWorkerRequest(
            path,
            kind,
            source.Length,
            source.LastWriteTimeUtc.Ticks));
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.DuplicateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
