using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace PCSearch.Windows.Ntfs;

public static class JournalPipeProtocol
{
    public const string PipeName = "PCSearch.Journal.v1";
    public const int MaximumRequestBytes = 64 * 1024;
    public const int MaximumMessageBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync<T>(PipeStream pipe, T value, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (payload.Length > MaximumMessageBytes)
        {
            throw new InvalidDataException("The journal service message exceeds the safety limit.");
        }

        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await pipe.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(
        PipeStream pipe,
        CancellationToken cancellationToken,
        int maximumMessageBytes = MaximumMessageBytes)
    {
        byte[] header = new byte[sizeof(int)];
        await ReadExactlyAsync(pipe, header, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maximumMessageBytes)
        {
            throw new InvalidDataException("The journal service sent an invalid message length.");
        }

        byte[] payload = new byte[length];
        await ReadExactlyAsync(pipe, payload, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new InvalidDataException("The journal service message was empty.");
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The journal service connection closed unexpectedly.");
            }

            offset += read;
        }
    }
}
