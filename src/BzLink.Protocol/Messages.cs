using System.Buffers.Binary;
using System.Text;

namespace BzLink.Protocol;

public readonly record struct HelloMessage(string MachineName, int ScreenWidth, int ScreenHeight, int ProtocolVersion)
{
    public byte[] Encode()
    {
        var nameBytes = Encoding.UTF8.GetBytes(MachineName);
        var buffer = new byte[2 + nameBytes.Length + 12];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), (ushort)nameBytes.Length);
        nameBytes.CopyTo(buffer.AsSpan(2));
        var o = 2 + nameBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(o), ScreenWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(o + 4), ScreenHeight);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(o + 8), ProtocolVersion);
        return buffer;
    }

    public static HelloMessage Decode(ReadOnlySpan<byte> data)
    {
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var name = Encoding.UTF8.GetString(data.Slice(2, nameLen));
        var o = 2 + nameLen;
        return new HelloMessage(
            name,
            BinaryPrimitives.ReadInt32LittleEndian(data[o..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[(o + 4)..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[(o + 8)..]));
    }
}

/// <summary>Master → Client: accept + requested screen codec + quality preset.</summary>
public readonly record struct HelloAckMessage(
    bool Accepted,
    ScreenCodec Codec,
    string Reason,
    StreamQuality Quality = StreamQuality.Better)
{
    public byte[] Encode()
    {
        var reasonBytes = Encoding.UTF8.GetBytes(Reason ?? string.Empty);
        // v5: [accepted][codec][quality][reasonLen u16][reason]
        var buffer = new byte[5 + reasonBytes.Length];
        buffer[0] = Accepted ? (byte)1 : (byte)0;
        buffer[1] = (byte)Codec;
        buffer[2] = (byte)QualityProfile.Normalize(Quality);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(3, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(buffer.AsSpan(5));
        return buffer;
    }

    public static HelloAckMessage Decode(ReadOnlySpan<byte> data)
    {
        // v5:  [accepted][codec][quality][reasonLen u16][reason]
        // v2+: [accepted][codec][reasonLen u16][reason]
        // v1:  [accepted][reasonLen u16][reason] — treat as JPEG
        if (data.Length >= 5)
        {
            var reasonLenV5 = BinaryPrimitives.ReadUInt16LittleEndian(data[3..]);
            if (5 + reasonLenV5 == data.Length)
            {
                return new HelloAckMessage(
                    data[0] != 0,
                    (ScreenCodec)data[1],
                    Encoding.UTF8.GetString(data.Slice(5, reasonLenV5)),
                    QualityProfile.Normalize((StreamQuality)data[2]));
            }
        }

        if (data.Length >= 4)
        {
            var reasonLenV2 = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
            if (4 + reasonLenV2 == data.Length)
            {
                return new HelloAckMessage(
                    data[0] != 0,
                    (ScreenCodec)data[1],
                    Encoding.UTF8.GetString(data.Slice(4, reasonLenV2)),
                    StreamQuality.Better);
            }
        }

        var reasonLen = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        return new HelloAckMessage(
            data[0] != 0,
            ScreenCodec.Jpeg,
            Encoding.UTF8.GetString(data.Slice(3, reasonLen)),
            StreamQuality.Good);
    }
}

public readonly record struct FrameMessage(int Width, int Height, ScreenCodec Codec, FrameFlags Flags, byte[] Payload)
{
    public byte[] Encode()
    {
        var buffer = new byte[10 + Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), Height);
        buffer[8] = (byte)Codec;
        buffer[9] = (byte)Flags;
        Payload.CopyTo(buffer.AsSpan(10));
        return buffer;
    }

    public static FrameMessage Decode(byte[] data)
    {
        // New layout: 10-byte header. Old JPEG layout was 8-byte header (width/height only).
        if (data.Length >= 10)
        {
            var codecByte = data[8];
            if (codecByte <= (byte)ScreenCodec.Vp9)
            {
                var width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
                var height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
                var codec = (ScreenCodec)codecByte;
                var flags = (FrameFlags)data[9];
                var payload = new byte[data.Length - 10];
                Buffer.BlockCopy(data, 10, payload, 0, payload.Length);
                return new FrameMessage(width, height, codec, flags, payload);
            }
        }

        // Legacy JPEG frames
        {
            var width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
            var height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
            var jpeg = new byte[data.Length - 8];
            Buffer.BlockCopy(data, 8, jpeg, 0, jpeg.Length);
            return new FrameMessage(width, height, ScreenCodec.Jpeg, FrameFlags.Keyframe, jpeg);
        }
    }
}

public enum MouseButtonKind : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
}

public readonly record struct MouseMoveMessage(int X, int Y)
{
    public byte[] Encode()
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), X);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), Y);
        return buffer;
    }

    public static MouseMoveMessage Decode(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..]));
}

public readonly record struct MouseButtonMessage(int X, int Y, MouseButtonKind Button, bool IsDown)
{
    public byte[] Encode()
    {
        var buffer = new byte[10];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), X);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), Y);
        buffer[8] = (byte)Button;
        buffer[9] = IsDown ? (byte)1 : (byte)0;
        return buffer;
    }

    public static MouseButtonMessage Decode(ReadOnlySpan<byte> data) =>
        new(
            BinaryPrimitives.ReadInt32LittleEndian(data),
            BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            (MouseButtonKind)data[8],
            data[9] != 0);
}

public readonly record struct MouseWheelMessage(int X, int Y, int Delta)
{
    public byte[] Encode()
    {
        var buffer = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), X);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), Y);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), Delta);
        return buffer;
    }

    public static MouseWheelMessage Decode(ReadOnlySpan<byte> data) =>
        new(
            BinaryPrimitives.ReadInt32LittleEndian(data),
            BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[8..]));
}

public readonly record struct KeyEventMessage(ushort VirtualKey, bool IsDown)
{
    public byte[] Encode()
    {
        var buffer = new byte[3];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), VirtualKey);
        buffer[2] = IsDown ? (byte)1 : (byte)0;
        return buffer;
    }

    public static KeyEventMessage Decode(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadUInt16LittleEndian(data), data[2] != 0);
}

/// <summary>Master → Client: switch screen codec / quality mid-session.</summary>
public readonly record struct SetCodecMessage(
    ScreenCodec Codec,
    StreamQuality Quality = StreamQuality.Better)
{
    public byte[] Encode() => new[] { (byte)Codec, (byte)QualityProfile.Normalize(Quality) };

    public static SetCodecMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 1)
            return new SetCodecMessage(ScreenCodec.Vp8, StreamQuality.Better);

        var codec = (ScreenCodec)data[0];
        if (codec is not (ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1))
            codec = ScreenCodec.Vp8;

        var quality = data.Length >= 2
            ? QualityProfile.Normalize((StreamQuality)data[1])
            : StreamQuality.Better;
        return new SetCodecMessage(codec, quality);
    }
}

/// <summary>Master → Client: live receive observations for adaptive encode budgets.</summary>
public readonly record struct NetworkStatsMessage(float Mbps, ushort DroppedFrames)
{
    public byte[] Encode()
    {
        var buffer = new byte[6];
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(0, 4), Mbps);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), DroppedFrames);
        return buffer;
    }

    public static NetworkStatsMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6)
            return new NetworkStatsMessage(0, 0);
        return new NetworkStatsMessage(
            BinaryPrimitives.ReadSingleLittleEndian(data),
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]));
    }
}

/// <summary>Client → Master: adaptive working budget under the selected quality ceiling.</summary>
public readonly record struct AdaptStatusMessage(
    StreamQuality Ceiling,
    ScreenCodec Codec,
    int MaxWidth,
    long BitRate,
    int Fps,
    int JpegQuality,
    bool AdaptedDown)
{
    public byte[] Encode()
    {
        var buffer = new byte[16];
        buffer[0] = (byte)QualityProfile.Normalize(Ceiling);
        buffer[1] = (byte)Codec;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(2), MaxWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(6), (int)Math.Clamp(BitRate, 0, int.MaxValue));
        buffer[10] = (byte)Math.Clamp(Fps, 0, 255);
        buffer[11] = (byte)Math.Clamp(JpegQuality, 0, 255);
        buffer[12] = AdaptedDown ? (byte)1 : (byte)0;
        return buffer;
    }

    public static AdaptStatusMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13)
        {
            return new AdaptStatusMessage(
                StreamQuality.Better, ScreenCodec.Vp8, 1600, 3_000_000, 12, 70, false);
        }

        var codec = (ScreenCodec)data[1];
        if (codec is not (ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1))
            codec = ScreenCodec.Vp8;

        return new AdaptStatusMessage(
            QualityProfile.Normalize((StreamQuality)data[0]),
            codec,
            BinaryPrimitives.ReadInt32LittleEndian(data[2..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[6..]),
            data[10],
            data[11],
            data[12] != 0);
    }

    public string FormatBrief()
    {
        var ceil = QualityProfile.For(Ceiling);
        var rateMb = BitRate / 1_000_000.0;
        var ceilMb = ceil.BitRate / 1_000_000.0;
        if (!AdaptedDown)
            return $"{Ceiling} ceil {ceilMb:0.#}Mb/{ceil.MaxWidth}/{ceil.Fps}fps";
        return $"{Ceiling} adapt {rateMb:0.#}Mb/{MaxWidth}/{Fps}fps (ceil {ceilMb:0.#}Mb)";
    }
}

/// <summary>Bidirectional UTF-8 text clipboard (frame payload = raw UTF-8).</summary>
public readonly record struct ClipboardMessage(string Text)
{
    public const int MaxUtf8Bytes = 1024 * 1024;

    public byte[] Encode()
    {
        var bytes = Encoding.UTF8.GetBytes(Text ?? string.Empty);
        if (bytes.Length > MaxUtf8Bytes)
            throw new InvalidOperationException($"Clipboard text too large: {bytes.Length}");
        return bytes;
    }

    public static ClipboardMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxUtf8Bytes)
            data = data[..MaxUtf8Bytes];
        return new ClipboardMessage(Encoding.UTF8.GetString(data));
    }
}

/// <summary>Preferred file-chunk payload size (well under <see cref="FramedMessage.MaxPayloadBytes"/>).</summary>
public static class FileTransferConstants
{
    public const int ChunkBytes = 512 * 1024;
}

public enum FileTransferDirection : byte
{
    MasterToClient = 0,
    ClientToMaster = 1,
}

public enum FileAckStatus : byte
{
    Accepted = 0,
    Complete = 1,
    Error = 2,
    Cancelled = 3,
}

/// <summary>Start of a single-file transfer.</summary>
public readonly record struct FileOfferMessage(
    uint TransferId,
    FileTransferDirection Direction,
    long FileSize,
    uint TotalChunks,
    string FileName)
{
    public byte[] Encode()
    {
        var nameBytes = Encoding.UTF8.GetBytes(SanitizeFileName(FileName));
        if (nameBytes.Length > 512)
            throw new InvalidOperationException("File name too long.");
        var buffer = new byte[1 + 4 + 8 + 4 + 2 + nameBytes.Length];
        buffer[0] = (byte)Direction;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1), TransferId);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(5), FileSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(13), TotalChunks);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(17), (ushort)nameBytes.Length);
        nameBytes.CopyTo(buffer.AsSpan(19));
        return buffer;
    }

    public static FileOfferMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 19)
            throw new InvalidOperationException("FileOffer too short.");
        var direction = (FileTransferDirection)data[0];
        var id = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
        var size = BinaryPrimitives.ReadInt64LittleEndian(data[5..]);
        var chunks = BinaryPrimitives.ReadUInt32LittleEndian(data[13..]);
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data[17..]);
        if (data.Length < 19 + nameLen)
            throw new InvalidOperationException("FileOffer name truncated.");
        var name = SanitizeFileName(Encoding.UTF8.GetString(data.Slice(19, nameLen)));
        return new FileOfferMessage(id, direction, size, chunks, name);
    }

    public static string SanitizeFileName(string? name)
    {
        var leaf = Path.GetFileName((name ?? "file").Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(leaf))
            leaf = "file";
        foreach (var c in Path.GetInvalidFileNameChars())
            leaf = leaf.Replace(c, '_');
        return leaf;
    }
}

/// <summary>One chunk of a single-file transfer.</summary>
public readonly record struct FileChunkMessage(uint TransferId, uint ChunkIndex, byte[] Data)
{
    public byte[] Encode()
    {
        var data = Data ?? Array.Empty<byte>();
        if (data.Length > FramedMessage.MaxPayloadBytes - 12)
            throw new InvalidOperationException($"File chunk too large: {data.Length}");
        var buffer = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), TransferId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), ChunkIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), (uint)data.Length);
        data.CopyTo(buffer.AsSpan(12));
        return buffer;
    }

    public static FileChunkMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            throw new InvalidOperationException("FileChunk too short.");
        var id = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var index = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        if (data.Length < 12 + len)
            throw new InvalidOperationException("FileChunk data truncated.");
        var payload = data.Slice(12, (int)len).ToArray();
        return new FileChunkMessage(id, index, payload);
    }
}

/// <summary>Accept / complete / error / cancel for a file transfer.</summary>
public readonly record struct FileAckMessage(uint TransferId, FileAckStatus Status, string Message)
{
    public byte[] Encode()
    {
        var msgBytes = Encoding.UTF8.GetBytes(Message ?? string.Empty);
        if (msgBytes.Length > 1024)
            msgBytes = msgBytes.AsSpan(0, 1024).ToArray();
        var buffer = new byte[4 + 1 + 2 + msgBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), TransferId);
        buffer[4] = (byte)Status;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(5), (ushort)msgBytes.Length);
        msgBytes.CopyTo(buffer.AsSpan(7));
        return buffer;
    }

    public static FileAckMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7)
            throw new InvalidOperationException("FileAck too short.");
        var id = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var status = (FileAckStatus)data[4];
        var msgLen = BinaryPrimitives.ReadUInt16LittleEndian(data[5..]);
        var message = data.Length >= 7 + msgLen
            ? Encoding.UTF8.GetString(data.Slice(7, msgLen))
            : string.Empty;
        return new FileAckMessage(id, status, message);
    }
}
