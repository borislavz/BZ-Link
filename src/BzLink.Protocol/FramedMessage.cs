using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace BzLink.Protocol;

/// <summary>
/// Length-prefixed framing: [int32 LE length including type][byte type][payload].
/// </summary>
public static class FramedMessage
{
    public const int MaxPayloadBytes = 16 * 1024 * 1024;

    public static async Task WriteAsync(NetworkStream stream, MessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var length = 1 + payload.Length;
        if (length > MaxPayloadBytes)
            throw new InvalidOperationException($"Message too large: {length}");

        var header = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), length);
        header[4] = (byte)type;
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(MessageType Type, byte[] Payload)?> ReadAsync(NetworkStream stream, CancellationToken ct = default)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        if (length < 1 || length > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid frame length: {length}");

        var type = (MessageType)header[4];
        var payloadLen = length - 1;
        var payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
        if (payloadLen > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return (type, payload);
    }

    public static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }

        return true;
    }

    public static byte[] EncodeUtf8(string value) => Encoding.UTF8.GetBytes(value);

    public static string DecodeUtf8(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);
}
