using PCSearch.Core.Models;
using PCSearch.Windows.Ntfs;

namespace PCSearch.Windows.Tests;

public sealed class WindowsIdentityTests
{
    [Fact]
    public async Task DiscoversMountedVolumeForActualTestPath()
    {
        var discovery = new WindowsVolumeDiscoveryService();
        VolumeDescriptor? volume = await discovery.FindForPathAsync(AppContext.BaseDirectory);

        Assert.NotNull(volume);
        Assert.True(volume.IsReady);
        Assert.NotEmpty(volume.StableVolumeId);
        Assert.NotEmpty(volume.VolumeGuid);
        Assert.NotEmpty(volume.CurrentMountPath);
    }

    [Fact]
    public async Task FileIdentitySurvivesUnicodeRenameOnNtfs()
    {
        using var folder = new TemporaryFolder();
        string original = Path.Combine(folder.Path, "تقرير أغسطس 😀.txt");
        string renamed = Path.Combine(folder.Path, "تقرير نهائي.txt");
        await File.WriteAllTextAsync(original, "identity");
        var provider = new WindowsFileIdentityProvider();

        Assert.True(provider.TryGetIdentity(original, out FileIdentity? before));
        File.Move(original, renamed);
        Assert.True(provider.TryGetIdentity(renamed, out FileIdentity? after));

        Assert.NotNull(before);
        Assert.Equal(before.FileReference, after?.FileReference);
        Assert.Equal(before.VolumeSerialNumber, after?.VolumeSerialNumber);
    }

    [Fact]
    public async Task NativeJournalProbeReportsAvailabilityTruthfully()
    {
        var discovery = new WindowsVolumeDiscoveryService();
        VolumeDescriptor? volume = await discovery.FindForPathAsync(AppContext.BaseDirectory);
        Assert.NotNull(volume);
        var reader = new NativeUsnJournalReader();

        JournalSnapshot snapshot = await reader.QueryAsync(volume, AppContext.BaseDirectory);

        Assert.Contains(snapshot.Availability,
        new[]
        {
            JournalAvailability.Available,
            JournalAvailability.AccessDenied,
            JournalAvailability.JournalUnavailable,
            JournalAvailability.UnsupportedFileSystem,
        });
        if (snapshot.IsAvailable)
        {
            Assert.True(snapshot.NextUsn >= snapshot.FirstUsn);
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.WindowsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
