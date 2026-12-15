using System.Diagnostics;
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
        var targetFps = Math.Max(1, fps);
        var minFps = Math.Max(2, fps / 3);
        var encW = EstimateEncodeWidth(capture, maxWidth);
        var encH = EstimateEncodeHeight(capture, maxWidth);
        VideoEncoder encoder = VideoEncoder.Create(requestedCodec, encW, encH, fps);
        var first = true;
        ulong lastHash = 0;
        var haveHash = false;
        var sw = new Stopwatch();
        var unchangedSkips = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                sw.Restart();

                if (codecSwitch.TryConsume(out var next) && next != encoder.ScreenCodecKind)
                {
                    encoder.Dispose();
                    encoder = VideoEncoder.Create(next, encW, encH, fps);
                    first = true;
                    haveHash = false;
                    Console.WriteLine($"Codec switched to {encoder.ScreenCodecKind}.");
                }

                FrameMessage? frame = null;
                var codec = encoder.ScreenCodecKind;

                if (encoder.IsJpegFallback)
                {
                    var (jpeg, hash) = capture.CaptureJpeg(maxWidth, quality: 55);
                    if (!first && haveHash && hash == lastHash)
                    {
                        unchangedSkips++;
                    }
                    else
                    {
                        lastHash = hash;
                        haveHash = true;
                        first = false;
                        unchangedSkips = 0;
                        frame = new FrameMessage(desktopWidth, desktopHeight, ScreenCodec.Jpeg, FrameFlags.Keyframe, jpeg);
                    }
                }
                else
                {
                    var (w, h, bgr, hash) = capture.CaptureBgr(maxWidth);
                    if (!first && haveHash && hash == lastHash)
                    {
                        unchangedSkips++;
                    }
                    else
                    {
                        // Force a keyframe after a long skip so Master can recover if needed.
                        var forceKey = first || unchangedSkips >= targetFps * 2;
                        var encoded = encoder.EncodeBgr(bgr, w, h, forceKeyframe: forceKey);
                        first = false;
                        lastHash = hash;
                        haveHash = true;
                        unchangedSkips = 0;

                        if (encoded.Data.Length > 0)
                        {
                            var flags = encoded.IsKeyframe ? FrameFlags.Keyframe : FrameFlags.None;
                            frame = new FrameMessage(desktopWidth, desktopHeight, codec, flags, encoded.Data);
                        }
                    }
                }

                if (frame is not null)
                    await send(frame.Value, ct).ConfigureAwait(false);

                // Deadline pacing: only sleep remaining budget; shed FPS when capture/encode runs long
                // (Task Manager / high-motion desktops make BitBlt+encode blow the fixed delay).
                var elapsed = sw.Elapsed;
                var budgetMs = 1000.0 / Math.Max(1, targetFps);
                if (elapsed.TotalMilliseconds > budgetMs * 1.25)
                    targetFps = Math.Max(minFps, targetFps - 1);
                else if (elapsed.TotalMilliseconds < budgetMs * 0.45 && unchangedSkips == 0)
                    targetFps = Math.Min(fps, targetFps + 1);

                var remaining = TimeSpan.FromMilliseconds(budgetMs) - elapsed;
                if (remaining > TimeSpan.FromMilliseconds(2))
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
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
