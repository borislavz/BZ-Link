using BzLink.Protocol;

namespace BzLink.Client;

internal static class FrameStreamer
{
    public static async Task StreamAsync(
        ScreenCapture capture,
        ScreenCodec requestedCodec,
        int desktopWidth,
        int desktopHeight,
        int maxWidth,
        int fps,
        Func<FrameMessage, CancellationToken, Task> send,
        CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, fps));
        using var encoder = VideoEncoder.Create(requestedCodec, EstimateEncodeWidth(capture, maxWidth), EstimateEncodeHeight(capture, maxWidth), fps);
        var codec = encoder.ScreenCodecKind;
        var first = true;

        while (!ct.IsCancellationRequested)
        {
            FrameMessage frame;
            if (encoder.IsJpegFallback)
            {
                var jpeg = capture.CaptureJpeg(maxWidth, quality: 55);
                frame = new FrameMessage(desktopWidth, desktopHeight, ScreenCodec.Jpeg, FrameFlags.Keyframe, jpeg);
            }
            else
            {
                var (w, h, bgr) = capture.CaptureBgr(maxWidth);
                var encoded = encoder.EncodeBgr(bgr, w, h, forceKeyframe: first);
                first = false;
                if (encoded.Data.Length == 0)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                var flags = encoded.IsKeyframe ? FrameFlags.Keyframe : FrameFlags.None;
                frame = new FrameMessage(desktopWidth, desktopHeight, codec, flags, encoded.Data);
            }

            await send(frame, ct).ConfigureAwait(false);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static int EstimateEncodeWidth(ScreenCapture capture, int maxWidth)
    {
        var (w, _) = capture.GetVirtualScreenSize();
        var scaled = w > maxWidth ? maxWidth : w;
        return Math.Max(2, scaled & ~1);
    }

    private static int EstimateEncodeHeight(ScreenCapture capture, int maxWidth)
    {
        var (w, h) = capture.GetVirtualScreenSize();
        var scale = w > maxWidth ? (double)maxWidth / w : 1.0;
        return Math.Max(2, ((int)(h * scale)) & ~1);
    }
}
