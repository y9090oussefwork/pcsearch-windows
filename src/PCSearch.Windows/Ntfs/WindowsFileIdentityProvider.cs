using System.Buffers.Binary;
using System.Globalization;
using PCSearch.Core.Models;
using PCSearch.Core.Services;

namespace PCSearch.Windows.Ntfs;

public sealed class WindowsFileIdentityProvider : IFileIdentityProvider
{
    private const int FileIdInfo = 18;

    public bool TryGetIdentity(string path, out FileIdentity? identity)
    {
        using var handle = NativeMethods.CreateFileW(
            path,
            0,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
            0,
            NativeMethods.OpenExisting,
            NativeMethods.FileFlagBackupSemantics,
            0);
        if (handle.IsInvalid)
        {
            identity = null;
            return false;
        }

        var buffer = new byte[24];
        if (!NativeMethods.GetFileInformationByHandleEx(handle, FileIdInfo, buffer, (uint)buffer.Length))
        {
            identity = null;
            return false;
        }

        ulong volumeSerial = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(0, 8));
        ulong fileReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8, 8));
        identity = new FileIdentity(
            fileReference.ToString("X16", CultureInfo.InvariantCulture),
            null,
            volumeSerial.ToString("X16", CultureInfo.InvariantCulture));
        return true;
    }
}
