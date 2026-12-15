namespace BzLink.Protocol;

/// <summary>Screen stream codec. JPEG is internal fallback only (not shown in Master picker).</summary>
public enum ScreenCodec : byte
{
    Jpeg = 0,
    Vp8 = 1,
    Av1 = 2,
}

[Flags]
public enum FrameFlags : byte
{
    None = 0,
    Keyframe = 1,
}
