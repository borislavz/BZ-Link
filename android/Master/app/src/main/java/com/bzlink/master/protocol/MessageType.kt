package com.bzlink.master.protocol

/** Matches BzLink.Protocol.MessageType (byte values). */
enum class MessageType(val id: Byte) {
    Hello(1),
    HelloAck(2),
    Frame(3),
    SetCodec(4),
    MouseMove(10),
    MouseButton(11),
    MouseWheel(12),
    KeyEvent(20),
    /** UTF-8 text clipboard payload (either direction). */
    Clipboard(30),
    /** Empty request; peer should reply with [Clipboard]. */
    ClipboardRequest(31),
    /** Announce a single-file transfer (name + size + chunk count). */
    FileOffer(40),
    /** One chunk of file bytes for an in-flight transfer. */
    FileChunk(41),
    /** Accept / progress / complete / error for a file transfer. */
    FileAck(42),
    /** Master asks Client to pick a local file and send it. */
    FilePickRequest(43),
    /** Master → Client: observed receive Mbps / drop pressure for adaptive encode. */
    NetworkStats(50),
    /** Client → Master: current adaptive encode budget vs quality ceiling. */
    AdaptStatus(51),
    Disconnect(90);

    companion object {
        fun fromId(id: Byte): MessageType? = entries.firstOrNull { it.id == id }
    }
}
