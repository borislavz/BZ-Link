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
    Disconnect(90);

    companion object {
        fun fromId(id: Byte): MessageType? = entries.firstOrNull { it.id == id }
    }
}
