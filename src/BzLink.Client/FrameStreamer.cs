using System.Diagnostics;
using BzLink.Protocol;

namespace BzLink.Client;

internal static class FrameStreamer
{
    public static async Task StreamAsync(
        ScreenCapture capture,
        QualityProfile requested,
        CodecSwitch codecSwitch,
        NetworkStatsInbox networkStats,
        int desktopWidth,
        int desktopHeight,
        Func<FrameMessage, CancellationToken, Task> send,
        Func<AdaptStatusMessage, CancellationToken, Task> sendAdaptStatus,
        CancellationToken ct,
        Action<double>? fpsReported = null)
    {
        var adapter = new StreamAdapter(requested);
        var profile = adapter.Working;
        var activeCodec = profile.Codec;
        var activeMaxWidth = VideoEncoder.MaxWidthFor(activeCodec, profile.MaxWidth);
        var activeFps = VideoEncoder.FpsFor(activeCodec, profile.Fps);
        var targetFps = Math.Max(1, activeFps);
        // Allow shedding down to 1 FPS under sustained load (Task Scheduler / mmc).
        var minFps = 1;
        var encW = EstimateEncodeWidth(capture, activeMaxWidth);
        var encH = EstimateEncodeHeight(capture, activeMaxWidth);
        VideoEncoder encoder = VideoEncoder.Create(profile, encW, encH);
        activeCodec = encoder.ScreenCodecKind; // may have fallen back at create time
        profile = profile with { Codec = activeCodec };
        var first = true;
        ulong lastHash = 0;
        var haveHash = false;
        var sw = new Stopwatch();
        var encodeSw = new Stopwatch();
        var unchangedSkips = 0;
        var slowStreak = 0;
        var sentInWindow = 0;
        var droppedInWindow = 0;
        var fpsWindowStart = Stopwatch.GetTimestamp();
        var jpegQuality = profile.JpegQuality;
        var jpegQualityMax = profile.JpegQuality;
        var jpegQualityMin = Math.Max(28, QualityProfile.Floor(profile.Quality, profile.Codec).JpegQuality);
        Task? sendInFlight = null;
        var statusSent = false;

        try
        {
            // Publish initial ceiling status so Master can show adapt UI immediately.
            await sendAdaptStatus(adapter.CurrentStatus(), ct).ConfigureAwait(false);
            statusSent = true;

            while (!ct.IsCancellationRequested)
            {
                sw.Restart();

                // Propagate a failed prior send so the session ends cleanly.
                if (sendInFlight is { IsCompleted: true })
                {
                    await sendInFlight.ConfigureAwait(false);
                    sendInFlight = null;
                }

                if (codecSwitch.TryConsume(out var nextCeiling))
                {
                    adapter.ResetCeiling(nextCeiling);
                    ApplyWorkingProfile(adapter.Working, ref encoder, ref profile, ref activeCodec,
                        ref activeMaxWidth, ref activeFps, ref targetFps, ref minFps, ref encW, ref encH,
                        capture, ref first, ref haveHash, ref slowStreak, ref jpegQuality, ref jpegQualityMax,
                        ref jpegQualityMin);
                    Console.WriteLine(
                        $"Stream ceiling → {encoder.ScreenCodecKind} {profile.Quality} " +
                        $"({encW}x{encH} @{profile.Fps}fps {profile.BitRate / 1_000_000.0:0.#}Mb).");
                    await sendAdaptStatus(adapter.CurrentStatus(), ct).ConfigureAwait(false);
                    statusSent = true;
                }

                if (networkStats.TryConsume(out var mbps, out var dropped))
                    adapter.NoteMasterStats(mbps, dropped);

                if (adapter.TryEvaluate(out var adapted, out var reason))
                {
                    ApplyWorkingProfile(adapted, ref encoder, ref profile, ref activeCodec,
                        ref activeMaxWidth, ref activeFps, ref targetFps, ref minFps, ref encW, ref encH,
                        capture, ref first, ref haveHash, ref slowStreak, ref jpegQuality, ref jpegQualityMax,
                        ref jpegQualityMin);
                    Console.WriteLine($"Adapt step-down/up: {reason} → {encoder.ScreenCodecKind} " +
                                      $"{profile.MaxWidth}px @{profile.Fps}fps {profile.BitRate / 1_000_000.0:0.#}Mb q={jpegQuality}");
                    await sendAdaptStatus(adapter.CurrentStatus(), ct).ConfigureAwait(false);
                    statusSent = true;
                }
                else if (adapter.TryConsumeStatus(out var pendingStatus))
                {
                    await sendAdaptStatus(pendingStatus, ct).ConfigureAwait(false);
                    statusSent = true;
                }
                else if (!statusSent)
                {
                    await sendAdaptStatus(adapter.CurrentStatus(), ct).ConfigureAwait(false);
                    statusSent = true;
                }

                FrameMessage? frame = null;
                var codec = encoder.ScreenCodecKind;

                if (encoder.IsJpegFallback)
                {
                    var (jpeg, hash) = capture.CaptureJpeg(activeMaxWidth, quality: jpegQuality);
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
                    var (w, h, bgr, hash) = capture.CaptureBgr(activeMaxWidth);
                    if (!first && haveHash && hash == lastHash)
                    {
                        unchangedSkips++;
                        slowStreak = Math.Max(0, slowStreak - 1);
                    }
                    else
                    {
                        var forceKey = first || unchangedSkips >= targetFps * 2;
                        encodeSw.Restart();
                        var encoded = encoder.EncodeBgr(bgr, w, h, forceKeyframe: forceKey);
                        var encodeMs = encodeSw.Elapsed.TotalMilliseconds;
                        first = false;
                        lastHash = hash;
                        haveHash = true;
                        unchangedSkips = 0;

                        // Auto-fallback: AV1/VP9 still too slow for live share → VP8.
                        // Never auto-pick VP9/AV1 for less traffic.
                        var budgetMs = 1000.0 / Math.Max(1, targetFps);
                        if (codec is ScreenCodec.Av1 or ScreenCodec.Vp9 && encodeMs > budgetMs * 1.6)
                        {
                            slowStreak++;
                            if (slowStreak >= 3)
                            {
                                Console.WriteLine($"{codec} encode ~{encodeMs:F0}ms — falling back to VP8 for usable FPS.");
                                var vp8 = profile with { Codec = ScreenCodec.Vp8 };
                                ApplyWorkingProfile(vp8, ref encoder, ref profile, ref activeCodec,
                                    ref activeMaxWidth, ref activeFps, ref targetFps, ref minFps, ref encW, ref encH,
                                    capture, ref first, ref haveHash, ref slowStreak, ref jpegQuality, ref jpegQualityMax,
                                    ref jpegQualityMin);
                                await PaceAsync(sw, targetFps, ct).ConfigureAwait(false);
                                continue;
                            }
                        }
                        else
                        {
                            slowStreak = 0;
                        }

                        if (encoded.Data.Length > 0)
                        {
                            var flags = encoded.IsKeyframe ? FrameFlags.Keyframe : FrameFlags.None;
                            frame = new FrameMessage(desktopWidth, desktopHeight, codec, flags, encoded.Data);
                        }
                    }
                }

                if (frame is not null)
                {
                    // Drop-oldest under network/Master backpressure: never stall capture/encode
                    // (or share CPU with input) waiting for a prior frame flush to finish.
                    if (sendInFlight is null || sendInFlight.IsCompleted)
                    {
                        if (sendInFlight is not null)
                            await sendInFlight.ConfigureAwait(false);

                        var toSend = frame.Value;
                        sendInFlight = send(toSend, ct);
                        sentInWindow++;
                        adapter.NoteSendOk();
                    }
                    else
                    {
                        droppedInWindow++;
                        adapter.NoteSendDrop();
                        // Network still flushing — shed load so the next accepted frame is fresher.
                        targetFps = Math.Max(minFps, targetFps - 1);
                        if (encoder.IsJpegFallback)
                            jpegQuality = Math.Max(jpegQualityMin, jpegQuality - 4);
                    }

                    var fpsElapsed = Stopwatch.GetElapsedTime(fpsWindowStart);
                    if (fpsElapsed.TotalSeconds >= 1.0)
                    {
                        fpsReported?.Invoke(sentInWindow / fpsElapsed.TotalSeconds);
                        if (droppedInWindow > 0)
                            Console.WriteLine($"Frame backpressure: sent={sentInWindow} dropped={droppedInWindow} fps~{targetFps} q={jpegQuality}");
                        sentInWindow = 0;
                        droppedInWindow = 0;
                        fpsWindowStart = Stopwatch.GetTimestamp();
                    }
                }

                // Deadline pacing + shed FPS when capture/encode overruns the budget.
                var elapsed = sw.Elapsed;
                var frameBudgetMs = 1000.0 / Math.Max(1, targetFps);
                if (elapsed.TotalMilliseconds > frameBudgetMs * 1.25)
                {
                    targetFps = Math.Max(minFps, targetFps - 1);
                    if (encoder.IsJpegFallback)
                        jpegQuality = Math.Max(jpegQualityMin, jpegQuality - 2);
                }
                else if (elapsed.TotalMilliseconds < frameBudgetMs * 0.45 && unchangedSkips == 0 && droppedInWindow == 0)
                {
                    targetFps = Math.Min(activeFps, targetFps + 1);
                    if (encoder.IsJpegFallback)
                        jpegQuality = Math.Min(jpegQualityMax, jpegQuality + 1);
                }

                var remaining = TimeSpan.FromMilliseconds(frameBudgetMs) - elapsed;
                if (remaining > TimeSpan.FromMilliseconds(2))
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (sendInFlight is not null)
            {
                try { await sendInFlight.ConfigureAwait(false); }
                catch { /* session tearing down */ }
            }

            encoder.Dispose();
        }
    }

    private static void ApplyWorkingProfile(
        QualityProfile next,
        ref VideoEncoder encoder,
        ref QualityProfile profile,
        ref ScreenCodec activeCodec,
        ref int activeMaxWidth,
        ref int activeFps,
        ref int targetFps,
        ref int minFps,
        ref int encW,
        ref int encH,
        ScreenCapture capture,
        ref bool first,
        ref bool haveHash,
        ref int slowStreak,
        ref int jpegQuality,
        ref int jpegQualityMax,
        ref int jpegQualityMin)
    {
        encoder.Dispose();
        profile = next;
        activeCodec = next.Codec;
        activeMaxWidth = VideoEncoder.MaxWidthFor(activeCodec, next.MaxWidth);
        activeFps = VideoEncoder.FpsFor(activeCodec, next.Fps);
        targetFps = Math.Max(1, activeFps);
        minFps = 1;
        encW = EstimateEncodeWidth(capture, activeMaxWidth);
        encH = EstimateEncodeHeight(capture, activeMaxWidth);
        encoder = VideoEncoder.Create(profile, encW, encH);
        activeCodec = encoder.ScreenCodecKind;
        profile = profile with { Codec = activeCodec };
        jpegQuality = profile.JpegQuality;
        jpegQualityMax = profile.JpegQuality;
        jpegQualityMin = Math.Max(28, QualityProfile.Floor(profile.Quality, profile.Codec).JpegQuality);
        first = true;
        haveHash = false;
        slowStreak = 0;
    }

    private static async Task PaceAsync(Stopwatch sw, int targetFps, CancellationToken ct)
    {
        var budget = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, targetFps));
        var remaining = budget - sw.Elapsed;
        if (remaining > TimeSpan.FromMilliseconds(2))
            await Task.Delay(remaining, ct).ConfigureAwait(false);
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
