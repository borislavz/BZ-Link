package com.bzlink.master.protocol

/** Matches BzLink.Protocol.ScreenCodec. */
enum class ScreenCodec(val id: Byte) {
    Jpeg(0),
    Vp8(1),
    Av1(2),
    Vp9(3);

    companion object {
        fun fromId(id: Byte): ScreenCodec? = entries.firstOrNull { it.id == id }
    }
}

@JvmInline
value class FrameFlags(val value: Byte) {
    val isKeyframe: Boolean get() = (value.toInt() and 1) != 0

    companion object {
        val None = FrameFlags(0)
        val Keyframe = FrameFlags(1)
    }
}

object ProtocolConstants {
    const val PROTOCOL_VERSION = 4
    const val SESSION_PORT = 19500
    const val MAX_PAYLOAD_BYTES = 16 * 1024 * 1024
    const val DEFAULT_BROKER_WS = "wss://bz-link.fly.dev/ws"
    const val MAX_CLIPBOARD_UTF8_BYTES = 1024 * 1024
}
