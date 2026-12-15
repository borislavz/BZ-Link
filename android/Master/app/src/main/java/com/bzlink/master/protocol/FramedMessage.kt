package com.bzlink.master.protocol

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
}
