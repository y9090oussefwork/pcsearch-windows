using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Windows.Ntfs;

public sealed class WindowsVolumeDiscoveryService : IVolumeDiscoveryService
{
    private const int ErrorNoMoreFiles = 18;
    private static readonly nint InvalidHandleValue = new(-1);

    public Task<IReadOnlyList<VolumeDescriptor>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var volumes = new List<VolumeDescriptor>();
        var buffer = new StringBuilder(1024);
        nint handle = NativeMethods.FindFirstVolumeW(buffer, (uint)buffer.Capacity);
        if (handle == InvalidHandleValue)
        {
            return Task.FromResult<IReadOnlyList<VolumeDescriptor>>(volumes);
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string volumeGuid = buffer.ToString();
                IReadOnlyList<string> mountPaths = GetMountPaths(volumeGuid);
                string? mountPath = mountPaths.FirstOrDefault(path => Directory.Exists(path));
                if (mountPath is not null && TryDescribe(volumeGuid, mountPath, out VolumeDescriptor? descriptor))
                {
                    volumes.Add(descriptor!);
                }

                buffer.Clear();
                if (!NativeMethods.FindNextVolumeW(handle, buffer, (uint)buffer.Capacity))
                {
                    if (Marshal.GetLastWin32Error() != ErrorNoMoreFiles)
                    {
                        // A transient volume enumeration failure is isolated to discovery.
                    }

                    break;
                }
            }
        }
        finally
        {
            NativeMethods.FindVolumeClose(handle);
        }

        return Task.FromResult<IReadOnlyList<VolumeDescriptor>>(volumes);
    }

    public async Task<VolumeDescriptor?> FindForPathAsync(string path, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(path);
        IReadOnlyList<VolumeDescriptor> volumes = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        return volumes
            .Where(volume => PathNormalizer.IsSameOrDescendant(fullPath, volume.CurrentMountPath))
            .OrderByDescending(volume => volume.CurrentMountPath.Length)
            .FirstOrDefault();
    }

    private static bool TryDescribe(string volumeGuid, string mountPath, out VolumeDescriptor? descriptor)
    {
        var label = new StringBuilder(261);
        var fileSystem = new StringBuilder(64);
        if (!NativeMethods.GetVolumeInformationW(
                volumeGuid,
                label,
                (uint)label.Capacity,
                out uint serial,
                out _,
                out _,
                fileSystem,
                (uint)fileSystem.Capacity))
        {
            descriptor = null;
            return false;
        }

        string normalizedGuid = volumeGuid.TrimEnd('\\').ToUpperInvariant();
        string serialText = serial.ToString("X8", CultureInfo.InvariantCulture);
        uint driveType = NativeMethods.GetDriveTypeW(mountPath);
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty;
        descriptor = new VolumeDescriptor(
            $"{normalizedGuid}|{serialText}",
            volumeGuid,
            fileSystem.ToString(),
            serialText,
            Path.TrimEndingDirectorySeparator(mountPath) + Path.DirectorySeparatorChar,
            label.ToString(),
            true,
            driveType == 2,
            string.Equals(Path.GetPathRoot(mountPath), systemRoot, StringComparison.OrdinalIgnoreCase),
            string.Equals(fileSystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase));
        return true;
    }

    private static string[] GetMountPaths(string volumeGuid)
    {
        uint required;
        char[] initial = new char[1024];
        if (!NativeMethods.GetVolumePathNamesForVolumeNameW(volumeGuid, initial, (uint)initial.Length, out required))
        {
            if (required <= initial.Length)
            {
                return [];
            }

            initial = new char[required];
            if (!NativeMethods.GetVolumePathNamesForVolumeNameW(volumeGuid, initial, (uint)initial.Length, out required))
            {
                return [];
            }
        }

        string multiString = new(initial);
        return multiString.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
