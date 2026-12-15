namespace BzLink.Protocol;

/// <summary>Screen stream codec selected by Master (or Client fallback).</summary>
public enum ScreenCodec : byte
{
    Jpeg = 0,
    Vp8 = 1,
    Av1 = 2,
    Vp9 = 3,
}

[Flags]
public enum FrameFlags : byte
{
    None = 0,
    Keyframe = 1,
}
