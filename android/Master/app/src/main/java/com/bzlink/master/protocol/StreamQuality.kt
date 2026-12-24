package com.bzlink.master.protocol

/** Matches BzLink.Protocol.StreamQuality. */
enum class StreamQuality(val id: Byte) {
    Good(0),
    Better(1),
    Best(2);

    val displayName: String
        get() = when (this) {
            Best -> "Best"
            Better -> "Better"
            Good -> "Good"
        }

    companion object {
        fun fromId(id: Byte): StreamQuality =
            entries.firstOrNull { it.id == id } ?: Better

        fun normalize(value: StreamQuality): StreamQuality =
            if (value in entries) value else Better
    }
}

/**
 * Encode budgets derived from [StreamQuality].
 * Best ≈ LAN trial (VP8, ~1920, ~6 Mbps, cpu-used 5, 15 fps) on Windows Client.
 * Android Master forces JPEG because VP8/VP9/AV1 decode is not shipped yet.
 */
data class QualityProfile(
    val quality: StreamQuality,
    val codec: ScreenCodec,
    val maxWidth: Int,
    val bitRate: Long,
    val cpuUsed: Int,
    val fps: Int,
    val jpegQuality: Int,
) {
    companion object {
        fun forQuality(
            quality: StreamQuality,
            codecOverride: ScreenCodec? = null,
        ): QualityProfile {
            val q = StreamQuality.normalize(quality)
            val base = when (q) {
                StreamQuality.Best -> QualityProfile(
                    quality = StreamQuality.Best,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 1920,
                    bitRate = 6_000_000L,
                    cpuUsed = 5,
                    fps = 15,
                    jpegQuality = 85,
                )
                StreamQuality.Better -> QualityProfile(
                    quality = StreamQuality.Better,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 1600,
                    bitRate = 3_000_000L,
                    cpuUsed = 6,
                    fps = 12,
                    jpegQuality = 70,
                )
                StreamQuality.Good -> QualityProfile(
                    quality = StreamQuality.Good,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 1280,
                    bitRate = 1_500_000L,
                    cpuUsed = 8,
                    fps = 8,
                    jpegQuality = 55,
                )
            }
            return if (codecOverride == null) base else base.copy(codec = codecOverride)
        }

        /** Lowest encode budget that still meets this quality floor. */
        fun floor(
            quality: StreamQuality,
            codecOverride: ScreenCodec? = null,
        ): QualityProfile {
            val q = StreamQuality.normalize(quality)
            val base = when (q) {
                StreamQuality.Best -> QualityProfile(
                    quality = StreamQuality.Best,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 1280,
                    bitRate = 1_500_000L,
                    cpuUsed = 6,
                    fps = 8,
                    jpegQuality = 55,
                )
                StreamQuality.Better -> QualityProfile(
                    quality = StreamQuality.Better,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 1280,
                    bitRate = 1_200_000L,
                    cpuUsed = 7,
                    fps = 6,
                    jpegQuality = 50,
                )
                StreamQuality.Good -> QualityProfile(
                    quality = StreamQuality.Good,
                    codec = ScreenCodec.Vp8,
                    maxWidth = 960,
                    bitRate = 800_000L,
                    cpuUsed = 8,
                    fps = 4,
                    jpegQuality = 40,
                )
            }
            return if (codecOverride == null) base else base.copy(codec = codecOverride)
        }
    }
}
