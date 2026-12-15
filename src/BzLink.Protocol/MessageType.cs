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
    Disconnect = 90,
}
