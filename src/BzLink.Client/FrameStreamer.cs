using BzLink.Protocol;

namespace BzLink.Client;

internal static class FrameStreamer
{
    public static async Task StreamAsync(
        ScreenCapture capture,
        ScreenCodec requestedCodec,
        CodecSwitch codecSwitch,
        int desktopWidth,
        int desktopHeight,
        int maxWidth,
        int fps,
        Func<FrameMessage, CancellationToken, Task> send,
        CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, fps));
        var encW = EstimateEncodeWidth(capture, maxWidth);
        var encH = EstimateEncodeHeight(capture, maxWidth);
        VideoEncoder encoder = VideoEncoder.Create(requestedCodec, encW, encH, fps);
        var first = true;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (codecSwitch.TryConsume(out var next) && next != encoder.ScreenCodecKind)
                {
                    encoder.Dispose();
                    encoder = VideoEncoder.Create(next, encW, encH, fps);
                    first = true;
                    Console.WriteLine($"Codec switched to {encoder.ScreenCodecKind}.");
                }

                FrameMessage frame;
                var codec = encoder.ScreenCodecKind;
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
        finally
        {
            encoder.Dispose();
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
