using System.Buffers.Binary;
using System.Security.Cryptography;
using PCSearch.Core.Models;

namespace PCSearch.Duplicates;

public static class DuplicateFileHasher
{
    private const int BufferBytes = 1024 * 1024;

    public static async Task<DuplicateHashWorkerResponse> ComputeAsync(
        DuplicateHashWorkerRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            string path = Path.GetFullPath(request.Path);
            var before = new FileInfo(path);
            if (!before.Exists)
            {
                return Failure("file_missing", "The source file no longer exists.");
            }

            if (before.Length != request.ExpectedSize
                || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            {
                return Failure("source_changed", "The source changed before hashing began.");
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            (string Hash, long BytesRead) computed = request.Kind == DuplicateHashKind.Quick
                ? await ComputeQuickAsync(stream, request.ExpectedSize, cancellationToken).ConfigureAwait(false)
                : await ComputeFullAsync(stream, cancellationToken).ConfigureAwait(false);

            before.Refresh();
            if (!before.Exists
                || before.Length != request.ExpectedSize
                || before.LastWriteTimeUtc.Ticks != request.ExpectedModifiedUtcTicks)
            {
                return Failure("source_changed", "The source changed while it was being hashed.");
            }

            return new DuplicateHashWorkerResponse(
                true,
                computed.Hash,
                computed.BytesRead,
                DuplicateHashCapabilities.Version);
        }
        catch (UnauthorizedAccessException exception)
        {
            return Failure("access_denied", Limit(exception.Message));
        }
        catch (IOException exception)
        {
            return Failure("io_error", Limit(exception.Message));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Failure("hash_failed", Limit(exception.Message));
        }
    }

    private static async Task<(string Hash, long BytesRead)> ComputeQuickAsync(
        FileStream stream,
        long size,
        CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("PCSEARCH-QUICK-SHA256-V1"u8);
        byte[] number = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(number, size);
        hash.AppendData(number);

        long bytesRead = 0;
        if (size <= DuplicateHashCapabilities.SampleBytes * 3L)
        {
            bytesRead = await AppendRangeAsync(hash, stream, 0, size, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            long middle = Math.Max(0, (size / 2) - (DuplicateHashCapabilities.SampleBytes / 2));
            long end = size - DuplicateHashCapabilities.SampleBytes;
            foreach (long offset in new[] { 0L, middle, end })
            {
                BinaryPrimitives.WriteInt64LittleEndian(number, offset);
                hash.AppendData(number);
                bytesRead += await AppendRangeAsync(
                    hash,
                    stream,
                    offset,
                    DuplicateHashCapabilities.SampleBytes,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return (Convert.ToHexString(hash.GetHashAndReset()), bytesRead);
    }

    private static async Task<(string Hash, long BytesRead)> ComputeFullAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[BufferBytes];
        long bytesRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            bytesRead += read;
        }

        return (Convert.ToHexString(hash.GetHashAndReset()), bytesRead);
    }

    private static async Task<long> AppendRangeAsync(
        IncrementalHash hash,
        FileStream stream,
        long offset,
        long length,
        CancellationToken cancellationToken)
    {
        stream.Position = offset;
        byte[] buffer = new byte[Math.Min(DuplicateHashCapabilities.SampleBytes, (int)Math.Min(length, int.MaxValue))];
        long remaining = length;
        long total = 0;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The source ended while a fingerprint sample was read.");
            }

            hash.AppendData(buffer, 0, read);
            remaining -= read;
            total += read;
        }

        return total;
    }

    private static DuplicateHashWorkerResponse Failure(string code, string? message) =>
        new(false, null, 0, DuplicateHashCapabilities.Version, code, message);

    private static string Limit(string value) => value[..Math.Min(value.Length, 512)];
}
