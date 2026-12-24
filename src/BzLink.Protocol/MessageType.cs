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
    /// <summary>Announce a single-file transfer (name + size + chunk count).</summary>
    FileOffer = 40,
    /// <summary>One chunk of file bytes for an in-flight transfer.</summary>
    FileChunk = 41,
    /// <summary>Accept / progress / complete / error for a file transfer.</summary>
    FileAck = 42,
    /// <summary>Master asks Client to pick a local file (OpenFileDialog) and upload it.</summary>
    FilePickRequest = 43,
    /// <summary>Master → Client: observed receive Mbps / drop pressure for adaptive encode.</summary>
    NetworkStats = 50,
    /// <summary>Client → Master: current adaptive encode budget vs quality ceiling.</summary>
    AdaptStatus = 51,
    Disconnect = 90,
}
