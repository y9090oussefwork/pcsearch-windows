using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

#pragma warning disable CA1838 // Classic Win32 APIs require mutable UTF-16 buffers; calls are infrequent control-plane operations.

namespace PCSearch.Windows.Ntfs;

internal static class NativeMethods
{
    internal const uint GenericRead = 0x80000000;
    internal const uint GenericWrite = 0x40000000;
    internal const uint FileShareRead = 0x00000001;
    internal const uint FileShareWrite = 0x00000002;
    internal const uint FileShareDelete = 0x00000004;
    internal const uint OpenExisting = 3;
    internal const uint FileFlagBackupSemantics = 0x02000000;
    internal const uint FsctlReadUsnJournal = 0x000900BB;
    internal const uint FsctlCreateUsnJournal = 0x000900E7;
    internal const uint FsctlQueryUsnJournal = 0x000900F4;
    internal const int ErrorHandleEof = 38;
    internal const int ErrorJournalDeleteInProgress = 1178;
    internal const int ErrorJournalNotActive = 1179;
    internal const int ErrorJournalEntryDeleted = 1181;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        nint inputBuffer,
        uint inputBufferSize,
        out UsnJournalDataV2 outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        ref ReadUsnJournalDataV1 inputBuffer,
        uint inputBufferSize,
        byte[] outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        ref CreateUsnJournalData inputBuffer,
        uint inputBufferSize,
        nint outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern SafeFileHandle OpenFileById(
        SafeFileHandle volumeHint,
        ref FileIdDescriptor fileId,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint flagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder path,
        uint pathLength,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int informationClass,
        byte[] information,
        uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeNameForVolumeMountPointW(
        string mountPoint,
        StringBuilder volumeName,
        uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumePathNameW(
        string fileName,
        StringBuilder volumePathName,
        uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeInformationW(
        string rootPath,
        StringBuilder volumeName,
        uint volumeNameSize,
        out uint serialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder fileSystemName,
        uint fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint FindFirstVolumeW(StringBuilder volumeName, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FindNextVolumeW(nint findHandle, StringBuilder volumeName, uint bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FindVolumeClose(nint findHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumePathNamesForVolumeNameW(
        string volumeName,
        char[] volumePathNames,
        uint bufferLength,
        out uint returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint GetDriveTypeW(string rootPathName);
}

[StructLayout(LayoutKind.Sequential)]
internal struct UsnJournalDataV2
{
    internal ulong UsnJournalId;
    internal long FirstUsn;
    internal long NextUsn;
    internal long LowestValidUsn;
    internal long MaxUsn;
    internal ulong MaximumSize;
    internal ulong AllocationDelta;
    internal ushort MinSupportedMajorVersion;
    internal ushort MaxSupportedMajorVersion;
    internal uint Flags;
    internal ulong RangeTrackChunkSize;
    internal long RangeTrackFileSizeThreshold;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ReadUsnJournalDataV1
{
    internal long StartUsn;
    internal uint ReasonMask;
    internal uint ReturnOnlyOnClose;
    internal ulong Timeout;
    internal ulong BytesToWaitFor;
    internal ulong UsnJournalId;
    internal ushort MinMajorVersion;
    internal ushort MaxMajorVersion;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CreateUsnJournalData
{
    internal ulong MaximumSize;
    internal ulong AllocationDelta;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FileIdDescriptor
{
    internal uint Size;
    internal int Type;
    internal ulong FileIdLow;
    internal ulong FileIdHigh;
}

#pragma warning restore CA1838
