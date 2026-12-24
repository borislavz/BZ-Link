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
    val quality: StreamQuality = StreamQuality.Better,
) {
    fun encode(): ByteArray {
        val reasonBytes = reason.toByteArray(StandardCharsets.UTF_8)
        // v5: [accepted][codec][quality][reasonLen u16][reason]
        val buf = ByteBuffer.allocate(5 + reasonBytes.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(if (accepted) 1 else 0)
        buf.put(codec.id)
        buf.put(StreamQuality.normalize(quality).id)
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

data class SetCodecMessage(
    val codec: ScreenCodec,
    val quality: StreamQuality = StreamQuality.Better,
) {
    fun encode(): ByteArray = byteArrayOf(codec.id, StreamQuality.normalize(quality).id)
}

/** Master → Client: live receive observations for adaptive encode budgets. */
data class NetworkStatsMessage(
    val mbps: Float,
    val droppedFrames: Int,
) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(6).order(ByteOrder.LITTLE_ENDIAN)
        buf.putFloat(mbps)
        buf.putShort(droppedFrames.coerceIn(0, 0xFFFF).toShort())
        return buf.array()
    }
}

/** Client → Master: adaptive working budget under the selected quality ceiling. */
data class AdaptStatusMessage(
    val ceiling: StreamQuality,
    val codec: ScreenCodec,
    val maxWidth: Int,
    val bitRate: Long,
    val fps: Int,
    val jpegQuality: Int,
    val adaptedDown: Boolean,
) {
    fun formatBrief(): String {
        val ceil = QualityProfile.forQuality(ceiling)
        val rateMb = bitRate / 1_000_000.0
        val ceilMb = ceil.bitRate / 1_000_000.0
        return if (!adaptedDown) {
            String.format("%s ceil %.1fMb/%d/%dfps", ceiling.displayName, ceilMb, ceil.maxWidth, ceil.fps)
        } else {
            String.format(
                "%s adapt %.1fMb/%d/%dfps (ceil %.1fMb)",
                ceiling.displayName,
                rateMb,
                maxWidth,
                fps,
                ceilMb,
            )
        }
    }

    companion object {
        fun decode(data: ByteArray): AdaptStatusMessage {
            if (data.size < 13) {
                return AdaptStatusMessage(
                    StreamQuality.Better,
                    ScreenCodec.Vp8,
                    1600,
                    3_000_000L,
                    12,
                    70,
                    false,
                )
            }
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
            val ceiling = StreamQuality.fromId(buf.get())
            val codec = ScreenCodec.fromId(buf.get()) ?: ScreenCodec.Jpeg
            val maxWidth = buf.int
            val bitRate = buf.int.toLong()
            val fps = buf.get().toInt() and 0xFF
            val jpegQuality = buf.get().toInt() and 0xFF
            val adaptedDown = buf.get().toInt() != 0
            return AdaptStatusMessage(ceiling, codec, maxWidth, bitRate, fps, jpegQuality, adaptedDown)
        }
    }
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

object FileTransferConstants {
    const val CHUNK_BYTES: Int = 512 * 1024
}

enum class FileTransferDirection(val id: Byte) {
    MasterToClient(0),
    ClientToMaster(1);

    companion object {
        fun fromId(id: Byte): FileTransferDirection =
            entries.firstOrNull { it.id == id } ?: MasterToClient
    }
}

enum class FileAckStatus(val id: Byte) {
    Accepted(0),
    Complete(1),
    Error(2),
    Cancelled(3);

    companion object {
        fun fromId(id: Byte): FileAckStatus =
            entries.firstOrNull { it.id == id } ?: Error
    }
}

data class FileOfferMessage(
    val transferId: UInt,
    val direction: FileTransferDirection,
    val fileSize: Long,
    val totalChunks: UInt,
    val fileName: String,
) {
    fun encode(): ByteArray {
        val nameBytes = sanitizeFileName(fileName).toByteArray(StandardCharsets.UTF_8)
        require(nameBytes.size <= 512) { "File name too long." }
        val buf = ByteBuffer.allocate(1 + 4 + 8 + 4 + 2 + nameBytes.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(direction.id)
        buf.putInt(transferId.toInt())
        buf.putLong(fileSize)
        buf.putInt(totalChunks.toInt())
        buf.putShort(nameBytes.size.toShort())
        buf.put(nameBytes)
        return buf.array()
    }

    companion object {
        fun sanitizeFileName(name: String?): String {
            var leaf = (name ?: "file").replace('\\', '/').substringAfterLast('/')
            if (leaf.isBlank()) leaf = "file"
            val invalid = charArrayOf('<', '>', ':', '"', '|', '?', '*')
            for (c in invalid) leaf = leaf.replace(c, '_')
            return leaf
        }

        fun decode(data: ByteArray): FileOfferMessage {
            require(data.size >= 19) { "FileOffer too short." }
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
            val direction = FileTransferDirection.fromId(buf.get())
            val id = buf.int.toUInt()
            val size = buf.long
            val chunks = buf.int.toUInt()
            val nameLen = buf.short.toInt() and 0xFFFF
            require(data.size >= 19 + nameLen) { "FileOffer name truncated." }
            val nameBytes = ByteArray(nameLen)
            buf.get(nameBytes)
            return FileOfferMessage(
                id,
                direction,
                size,
                chunks,
                sanitizeFileName(String(nameBytes, StandardCharsets.UTF_8)),
            )
        }
    }
}

data class FileChunkMessage(
    val transferId: UInt,
    val chunkIndex: UInt,
    val data: ByteArray,
) {
    fun encode(): ByteArray {
        val buf = ByteBuffer.allocate(12 + data.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(transferId.toInt())
        buf.putInt(chunkIndex.toInt())
        buf.putInt(data.size)
        buf.put(data)
        return buf.array()
    }

    companion object {
        fun decode(payload: ByteArray): FileChunkMessage {
            require(payload.size >= 12) { "FileChunk too short." }
            val buf = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN)
            val id = buf.int.toUInt()
            val index = buf.int.toUInt()
            val len = buf.int
            require(payload.size >= 12 + len) { "FileChunk data truncated." }
            val data = ByteArray(len)
            buf.get(data)
            return FileChunkMessage(id, index, data)
        }
    }
}

data class FileAckMessage(
    val transferId: UInt,
    val status: FileAckStatus,
    val message: String,
) {
    fun encode(): ByteArray {
        var msgBytes = message.toByteArray(StandardCharsets.UTF_8)
        if (msgBytes.size > 1024) msgBytes = msgBytes.copyOf(1024)
        val buf = ByteBuffer.allocate(4 + 1 + 2 + msgBytes.size).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(transferId.toInt())
        buf.put(status.id)
        buf.putShort(msgBytes.size.toShort())
        buf.put(msgBytes)
        return buf.array()
    }

    companion object {
        fun decode(data: ByteArray): FileAckMessage {
            require(data.size >= 7) { "FileAck too short." }
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
            val id = buf.int.toUInt()
            val status = FileAckStatus.fromId(buf.get())
            val msgLen = buf.short.toInt() and 0xFFFF
            val message = if (data.size >= 7 + msgLen) {
                val bytes = ByteArray(msgLen)
                buf.get(bytes)
                String(bytes, StandardCharsets.UTF_8)
            } else {
                ""
            }
            return FileAckMessage(id, status, message)
        }
    }
}
