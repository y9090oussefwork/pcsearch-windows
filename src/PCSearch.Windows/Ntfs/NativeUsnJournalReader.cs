using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Windows.Ntfs;

public sealed class NativeUsnJournalReader : IChangeJournalReader
{
    private const int JournalBufferSize = 1024 * 1024;
    private const ulong DefaultJournalMaximumSize = 64UL * 1024 * 1024;
    private const ulong DefaultJournalAllocationDelta = 8UL * 1024 * 1024;

    public Task<JournalSnapshot> QueryAsync(VolumeDescriptor volume, string rootPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!volume.SupportsUsn)
        {
            return Task.FromResult(new JournalSnapshot(JournalAvailability.UnsupportedFileSystem, 0, 0, 0, 0));
        }

        using var handle = OpenVolume(volume, NativeMethods.GenericRead);
        if (handle.IsInvalid)
        {
            int openError = Marshal.GetLastWin32Error();
            JournalAvailability openAvailability = openError == 5 ? JournalAvailability.AccessDenied : JournalAvailability.JournalUnavailable;
            return Task.FromResult(new JournalSnapshot(openAvailability, 0, 0, 0, 0, new Win32Exception(openError).Message));
        }

        if (TryQuery(handle, out UsnJournalDataV2 journal, out int queryError))
        {
            return Task.FromResult(CreateSnapshot(journal));
        }

        if (queryError == NativeMethods.ErrorJournalNotActive)
        {
            JournalSnapshot creationResult = TryCreateAndQuery(volume);
            return Task.FromResult(creationResult);
        }

        int queryFailure = queryError;
        JournalAvailability queryAvailability = queryFailure is NativeMethods.ErrorJournalNotActive or NativeMethods.ErrorJournalDeleteInProgress
            ? JournalAvailability.JournalUnavailable
            : queryFailure == 5 ? JournalAvailability.AccessDenied : JournalAvailability.JournalUnavailable;
        return Task.FromResult(new JournalSnapshot(queryAvailability, 0, 0, 0, 0, new Win32Exception(queryFailure).Message));
    }

    private static bool TryQuery(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        out UsnJournalDataV2 journal,
        out int error)
    {
        bool succeeded = NativeMethods.DeviceIoControl(
                handle,
                NativeMethods.FsctlQueryUsnJournal,
                0,
                0,
                out journal,
                (uint)Marshal.SizeOf<UsnJournalDataV2>(),
                out _,
                0);
        error = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    private static JournalSnapshot TryCreateAndQuery(VolumeDescriptor volume)
    {
        using var writableHandle = OpenVolume(volume, NativeMethods.GenericRead | NativeMethods.GenericWrite);
        if (writableHandle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            JournalAvailability availability = error == 5 ? JournalAvailability.AccessDenied : JournalAvailability.JournalUnavailable;
            return new JournalSnapshot(availability, 0, 0, 0, 0, new Win32Exception(error).Message);
        }

        var create = new CreateUsnJournalData
        {
            MaximumSize = DefaultJournalMaximumSize,
            AllocationDelta = DefaultJournalAllocationDelta,
        };
        if (!NativeMethods.DeviceIoControl(
                writableHandle,
                NativeMethods.FsctlCreateUsnJournal,
                ref create,
                (uint)Marshal.SizeOf<CreateUsnJournalData>(),
                0,
                0,
                out _,
                0))
        {
            int error = Marshal.GetLastWin32Error();
            JournalAvailability availability = error == 5 ? JournalAvailability.AccessDenied : JournalAvailability.JournalUnavailable;
            return new JournalSnapshot(availability, 0, 0, 0, 0, new Win32Exception(error).Message);
        }

        if (!TryQuery(writableHandle, out UsnJournalDataV2 journal, out int queryError))
        {
            JournalAvailability availability = queryError == 5 ? JournalAvailability.AccessDenied : JournalAvailability.JournalUnavailable;
            return new JournalSnapshot(availability, 0, 0, 0, 0, new Win32Exception(queryError).Message);
        }

        return CreateSnapshot(journal);
    }

    private static JournalSnapshot CreateSnapshot(UsnJournalDataV2 journal) =>
        new(
            JournalAvailability.Available,
            journal.UsnJournalId,
            journal.FirstUsn,
            journal.NextUsn,
            journal.LowestValidUsn);

    public Task<JournalBatch> ReadAsync(
        VolumeDescriptor volume,
        string rootPath,
        ulong journalId,
        long startUsn,
        int maxRecords,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var handle = OpenVolume(volume, NativeMethods.GenericRead);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The NTFS volume could not be opened for journal recovery.");
        }

        var request = new ReadUsnJournalDataV1
        {
            StartUsn = startUsn,
            ReasonMask = uint.MaxValue,
            ReturnOnlyOnClose = 0,
            Timeout = 0,
            BytesToWaitFor = 0,
            UsnJournalId = journalId,
            MinMajorVersion = 2,
            MaxMajorVersion = 2,
        };
        var buffer = new byte[JournalBufferSize];
        if (!NativeMethods.DeviceIoControl(
                handle,
                NativeMethods.FsctlReadUsnJournal,
                ref request,
                (uint)Marshal.SizeOf<ReadUsnJournalDataV1>(),
                buffer,
                (uint)buffer.Length,
                out uint bytesReturned,
                0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NativeMethods.ErrorHandleEof)
            {
                return Task.FromResult(new JournalBatch(journalId, startUsn, startUsn, []));
            }

            throw new Win32Exception(error, "The NTFS change journal could not be read.");
        }

        if (bytesReturned < sizeof(long))
        {
            return Task.FromResult(new JournalBatch(journalId, startUsn, startUsn, []));
        }

        long nextUsn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0, sizeof(long)));
        var changes = new List<JournalChange>();
        int offset = sizeof(long);
        while (offset + 60 <= bytesReturned)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint recordLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, 4));
            ushort majorVersion = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 4, 2));
            if (recordLength < 60 || offset + recordLength > bytesReturned)
            {
                throw new InvalidDataException("The USN journal returned a malformed record.");
            }

            if (majorVersion == 2)
            {
                ulong fileReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 8, 8));
                ulong parentReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 16, 8));
                long usn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(offset + 24, 8));
                uint reason = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 40, 4));
                FileAttributes attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 52, 4));
                string? resolvedPath = TryResolvePath(handle, fileReference, rootPath);
                changes.Add(new JournalChange(fileReference, parentReference, usn, reason, attributes, resolvedPath));
            }

            offset += checked((int)recordLength);
        }

        return Task.FromResult(new JournalBatch(journalId, startUsn, nextUsn, changes));
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenVolume(VolumeDescriptor volume, uint desiredAccess)
    {
        string volumePath = volume.VolumeGuid.TrimEnd('\\');
        return NativeMethods.CreateFileW(
            volumePath,
            desiredAccess,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
            0,
            NativeMethods.OpenExisting,
            0,
            0);
    }

    private static string? TryResolvePath(Microsoft.Win32.SafeHandles.SafeFileHandle volume, ulong fileReference, string rootPath)
    {
        var descriptor = new FileIdDescriptor
        {
            Size = (uint)Marshal.SizeOf<FileIdDescriptor>(),
            Type = 0,
            FileIdLow = fileReference,
        };
        using var file = NativeMethods.OpenFileById(
            volume,
            ref descriptor,
            0,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
            0,
            NativeMethods.FileFlagBackupSemantics);
        if (file.IsInvalid)
        {
            return null;
        }

        var path = new StringBuilder(32768);
        uint length = NativeMethods.GetFinalPathNameByHandleW(file, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity)
        {
            return null;
        }

        string resolved = path.ToString();
        if (resolved.StartsWith("\\\\?\\", StringComparison.Ordinal))
        {
            resolved = resolved[4..];
        }

        return PathNormalizer.IsSameOrDescendant(resolved, rootPath) ? resolved : null;
    }

    internal static string FormatFileReference(ulong fileReference) =>
        fileReference.ToString("X16", CultureInfo.InvariantCulture);
}
