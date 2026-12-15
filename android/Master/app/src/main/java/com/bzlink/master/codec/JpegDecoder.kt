package com.bzlink.master.codec

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import com.bzlink.master.protocol.FrameMessage
import com.bzlink.master.protocol.ScreenCodec

/** Decodes JPEG screen frames from the Client (BzLink FrameMessage payload). */
class JpegDecoder : FrameDecoder {
    private val options = BitmapFactory.Options().apply {
        inPreferredConfig = Bitmap.Config.ARGB_8888
        inMutable = false
    }

    override fun supports(codec: ScreenCodec): Boolean = codec == ScreenCodec.Jpeg

    override fun decode(frame: FrameMessage): Bitmap? {
        if (frame.payload.isEmpty()) return null
        return BitmapFactory.decodeByteArray(frame.payload, 0, frame.payload.size, options)
    }

    override fun release() = Unit
}
