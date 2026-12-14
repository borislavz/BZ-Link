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

public readonly record struct HelloAckMessage(bool Accepted, string Reason)
{
    public byte[] Encode()
    {
        var reasonBytes = Encoding.UTF8.GetBytes(Reason ?? string.Empty);
        var buffer = new byte[3 + reasonBytes.Length];
        buffer[0] = Accepted ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(buffer.AsSpan(3));
        return buffer;
    }

    public static HelloAckMessage Decode(ReadOnlySpan<byte> data)
    {
        var accepted = data[0] != 0;
        var reasonLen = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        var reason = Encoding.UTF8.GetString(data.Slice(3, reasonLen));
        return new HelloAckMessage(accepted, reason);
    }
}

public readonly record struct FrameMessage(int Width, int Height, byte[] JpegBytes)
{
    public byte[] Encode()
    {
        var buffer = new byte[8 + JpegBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), Height);
        JpegBytes.CopyTo(buffer.AsSpan(8));
        return buffer;
    }

    public static FrameMessage Decode(byte[] data)
    {
        var width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
        var jpeg = new byte[data.Length - 8];
        Buffer.BlockCopy(data, 8, jpeg, 0, jpeg.Length);
        return new FrameMessage(width, height, jpeg);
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
