using System.Buffers.Binary;
using System.Net.WebSockets;

namespace BzLink.Protocol;

/// <summary>
/// Message-oriented channel over WebSocket. Each binary frame is
/// [int32 LE payloadLengthIncludingType][byte type][payload] — same layout as TCP framing.
/// </summary>
public sealed class WebSocketChannel
{
    private readonly WebSocket _ws;
    private readonly byte[] _header = new byte[5];

    public WebSocketChannel(WebSocket ws) => _ws = ws;

    public bool IsOpen => _ws.State == WebSocketState.Open;

    /// <summary>Close status after a clean peer close, or socket state if none was received.</summary>
    public string DescribeClose(string? fallback = null) => WebSocketCloseInfo.Describe(_ws, fallback);

    public async Task WriteAsync(MessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var length = 1 + payload.Length;
        if (length > FramedMessage.MaxPayloadBytes)
            throw new InvalidOperationException($"Message too large: {length}");

        var buffer = new byte[4 + length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), length);
        buffer[4] = (byte)type;
        payload.CopyTo(buffer.AsMemory(5));
        await _ws.SendAsync(buffer, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    public async Task<(MessageType Type, byte[] Payload)?> ReadAsync(CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var result = await _ws.ReceiveAsync(chunk, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Binary)
            {
                // Ignore unexpected text after pairing.
                if (result.EndOfMessage && ms.Length == 0)
                    continue;
                throw new InvalidDataException("Expected binary WebSocket frame.");
            }

            ms.Write(chunk, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }

        var data = ms.ToArray();
        if (data.Length < 5)
            throw new InvalidDataException("Truncated WebSocket frame.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
        if (length < 1 || length > FramedMessage.MaxPayloadBytes || data.Length != 4 + length)
            throw new InvalidDataException($"Invalid WS frame length: {length} (buf={data.Length}).");

        var type = (MessageType)data[4];
        var payloadLen = length - 1;
        var payload = payloadLen == 0 ? Array.Empty<byte>() : data.AsSpan(5, payloadLen).ToArray();
        return (type, payload);
    }

    public async Task CloseAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }
    }
}
