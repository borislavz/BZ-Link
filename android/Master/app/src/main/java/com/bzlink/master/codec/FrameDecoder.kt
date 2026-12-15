package com.bzlink.master.codec

import android.graphics.Bitmap
import com.bzlink.master.protocol.FrameMessage
import com.bzlink.master.protocol.ScreenCodec

/**
 * Isolates screen-frame decode so future codecs (VP9 / AV1) can plug in
 * without changing the session or UI layers.
 *
 * MVP: [JpegDecoder] only. Do not implement VP9/AV1 here yet.
 */
interface FrameDecoder {
    fun supports(codec: ScreenCodec): Boolean
    fun decode(frame: FrameMessage): Bitmap?
    fun release()
}

/**
 * Stub for a future MediaCodec / libvpx VP9 path.
 * Not implemented in this MVP — kept so the codec boundary stays clear.
 */
@Suppress("unused")
class Vp9DecoderStub : FrameDecoder {
    override fun supports(codec: ScreenCodec): Boolean = codec == ScreenCodec.Vp9
    override fun decode(frame: FrameMessage): Bitmap? {
        // TODO(future): decode VP9 Annex-B / length-prefixed packets via MediaCodec.
        return null
    }
    override fun release() = Unit
}

/**
 * Stub for a future MediaCodec AV1 path.
 * Not implemented in this MVP — kept so the codec boundary stays clear.
 */
@Suppress("unused")
class Av1DecoderStub : FrameDecoder {
    override fun supports(codec: ScreenCodec): Boolean = codec == ScreenCodec.Av1
    override fun decode(frame: FrameMessage): Bitmap? {
        // TODO(future): decode AV1 via MediaCodec (API 31+) or a bundled decoder.
        return null
    }
    override fun release() = Unit
}

/**
 * Routes frames to the decoder that supports the codec in the frame header.
 * Currently only JPEG is wired; VP8/VP9/AV1 fall through as null (ignored).
 */
class FrameDecoderRouter(
    private val jpeg: FrameDecoder = JpegDecoder(),
    // Future: inject Vp9Decoder / Av1Decoder / Vp8Decoder implementations.
) : FrameDecoder {
    override fun supports(codec: ScreenCodec): Boolean = jpeg.supports(codec)

    override fun decode(frame: FrameMessage): Bitmap? {
        return when (frame.codec) {
            ScreenCodec.Jpeg -> jpeg.decode(frame)
            ScreenCodec.Vp8,
            ScreenCodec.Vp9,
            ScreenCodec.Av1,
            -> {
                // Future codecs: plug in behind FrameDecoder. MVP requests JPEG in HelloAck.
                null
            }
        }
    }

    override fun release() {
        jpeg.release()
    }
}
