package com.bzlink.master.protocol

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets

data class HelloMessage(
    val machineName: String,
    val screenWidth: Int,
    val screenHeight: Int,
    val protocolVersion: Int,
) {
    companion object {
        fun decode(data: ByteArray): HelloMessage {
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
            val nameLen = buf.short.toInt() and 0xFFFF
            val nameBytes = ByteArray(nameLen)
            buf.get(nameBytes)
            val name = String(nameBytes, StandardCharsets.UTF_8)
            val width = buf.int
            val height = buf.int
            val version = buf.int
            return HelloMessage(name, width, height, version)
        }
    }
}

data class HelloAckMessage(
    val accepted: Boolean,
    val codec: ScreenCodec,
    val reason: String,
) {
    fun encode(): ByteArray {
        val reasonBytes = reason.toByteArray(StandardCharsets.UTF_8)
        val buf = ByteBuffer.allocate(4 + reasonBytes.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(if (accepted) 1 else 0)
        buf.put(codec.id)
        buf.putShort(reasonBytes.size.toShort())
        buf.put(reasonBytes)
        return buf.array()
    }
}

data class FrameMessage(
    val width: Int,
    val height: Int,
    val codec: ScreenCodec,
    val flags: FrameFlags,
    val payload: ByteArray,
) {
    companion object {
        fun decode(data: ByteArray): FrameMessage {
            // New layout: 10-byte header. Old JPEG layout was 8-byte header.
            if (data.size >= 10) {
                val codecByte = data[8]
                if (codecByte <= ScreenCodec.Vp9.id) {
                    val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
                    val width = buf.int
                    val height = buf.int
                    val codec = ScreenCodec.fromId(buf.get()) ?: ScreenCodec.Jpeg
                    val flags = FrameFlags(buf.get())
                    val payload = data.copyOfRange(10, data.size)
                    return FrameMessage(width, height, codec, flags, payload)
                }
            }
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
            val width = buf.int
            val height = buf.int
            val jpeg = data.copyOfRange(8, data.size)
            return FrameMessage(width, height, ScreenCodec.Jpeg, FrameFlags.Keyframe, jpeg)
        }
    }

    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is FrameMessage) return false
        return width == other.width &&
            height == other.height &&
            codec == other.codec &&
            flags == other.flags &&
            payload.contentEquals(other.payload)
    }

    override fun hashCode(): Int {
        var result = width
        result = 31 * result + height
        result = 31 * result + codec.hashCode()
        result = 31 * result + flags.hashCode()
        result = 31 * result + payload.contentHashCode()
        return result
    }
}

enum class MouseButtonKind(val id: Byte) {
    Left(0),
    Right(1),
    Middle(2),
}

data class MouseMoveMessage(val x: Int, val y: Int) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(x)
        buf.putInt(y)
        return buf.array()
    }
}

data class MouseButtonMessage(
    val x: Int,
    val y: Int,
    val button: MouseButtonKind,
    val isDown: Boolean,
) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(10).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(x)
        buf.putInt(y)
        buf.put(button.id)
        buf.put(if (isDown) 1 else 0)
        return buf.array()
    }
}

data class MouseWheelMessage(val x: Int, val y: Int, val delta: Int) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(12).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(x)
        buf.putInt(y)
        buf.putInt(delta)
        return buf.array()
    }
}

data class KeyEventMessage(val virtualKey: UShort, val isDown: Boolean) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(3).order(ByteOrder.LITTLE_ENDIAN)
        buf.putShort(virtualKey.toShort())
        buf.put(if (isDown) 1 else 0)
        return buf.array()
    }
}

data class SetCodecMessage(val codec: ScreenCodec) {
    fun encode(): ByteArray = byteArrayOf(codec.id)
}

/** Bidirectional UTF-8 text clipboard (frame payload = raw UTF-8). */
data class ClipboardMessage(val text: String) {
    fun encode(): ByteArray {
        val bytes = text.toByteArray(StandardCharsets.UTF_8)
        require(bytes.size <= ProtocolConstants.MAX_CLIPBOARD_UTF8_BYTES) {
            "Clipboard text too large: ${bytes.size}"
        }
        return bytes
    }

    companion object {
        fun decode(data: ByteArray): ClipboardMessage {
            val slice = if (data.size > ProtocolConstants.MAX_CLIPBOARD_UTF8_BYTES) {
                data.copyOf(ProtocolConstants.MAX_CLIPBOARD_UTF8_BYTES)
            } else {
                data
            }
            return ClipboardMessage(String(slice, StandardCharsets.UTF_8))
        }
    }
}
