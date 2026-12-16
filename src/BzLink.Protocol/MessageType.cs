namespace BzLink.Protocol;

public enum MessageType : byte
{
    Hello = 1,
    HelloAck = 2,
    Frame = 3,
    SetCodec = 4,
    MouseMove = 10,
    MouseButton = 11,
    MouseWheel = 12,
    KeyEvent = 20,
    /// <summary>UTF-8 text clipboard payload (either direction).</summary>
    Clipboard = 30,
    /// <summary>Empty request; peer should reply with <see cref="Clipboard"/>.</summary>
    ClipboardRequest = 31,
    Disconnect = 90,
}
