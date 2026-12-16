package com.bzlink.master.protocol

import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Length-prefixed framing matching BzLink.Protocol.FramedMessage / WebSocketChannel:
 * [int32 LE length including type][byte type][payload]
 */
object FramedMessage {
    fun encode(type: MessageType, payload: ByteArray): ByteArray {
        val length = 1 + payload.size
        require(length in 1..ProtocolConstants.MAX_PAYLOAD_BYTES) {
            "Message too large: $length"
        }
        val buf = ByteBuffer.allocate(4 + length).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(length)
        buf.put(type.id)
        buf.put(payload)
        return buf.array()
    }

    fun decode(data: ByteArray): Pair<MessageType, ByteArray> {
        require(data.size >= 5) { "Truncated frame (${data.size})" }
        val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)
        val length = buf.int
        require(length in 1..ProtocolConstants.MAX_PAYLOAD_BYTES && data.size == 4 + length) {
            "Invalid frame length: $length (buf=${data.size})"
        }
        val typeId = buf.get()
        val type = MessageType.fromId(typeId)
            ?: throw IllegalArgumentException("Unknown message type: $typeId")
        val payloadLen = length - 1
        val payload = if (payloadLen == 0) {
            ByteArray(0)
        } else {
            data.copyOfRange(5, 5 + payloadLen)
        }
        return type to payload
    }

    /** Write one framed message to a TCP stream (LAN / Tailscale). */
    fun write(out: OutputStream, type: MessageType, payload: ByteArray) {
        out.write(encode(type, payload))
        out.flush()
    }

    /**
     * Read one framed message from a TCP stream.
     * @return null on clean EOF before a frame starts
     */
    fun read(input: InputStream): Pair<MessageType, ByteArray>? {
        val header = ByteArray(5)
        if (!readExact(input, header)) return null
        val length = ByteBuffer.wrap(header, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int
        require(length in 1..ProtocolConstants.MAX_PAYLOAD_BYTES) {
            "Invalid frame length: $length"
        }
        val type = MessageType.fromId(header[4])
            ?: throw IllegalArgumentException("Unknown message type: ${header[4]}")
        val payloadLen = length - 1
        val payload = if (payloadLen == 0) {
            ByteArray(0)
        } else {
            val buf = ByteArray(payloadLen)
            if (!readExact(input, buf)) {
                throw IllegalStateException("Truncated frame payload")
            }
            buf
        }
        return type to payload
    }

    private fun readExact(input: InputStream, buffer: ByteArray): Boolean {
        var offset = 0
        while (offset < buffer.size) {
            val n = input.read(buffer, offset, buffer.size - offset)
            if (n < 0) return offset == 0
            offset += n
        }
        return true
    }
}
