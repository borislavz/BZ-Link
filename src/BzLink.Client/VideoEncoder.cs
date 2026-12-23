using BzLink.Protocol;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace BzLink.Client;

internal sealed class VideoEncoder : IDisposable
{
    private readonly ScreenCodec _codec;
    private readonly CodecContext? _enc;
    private readonly VideoFrameConverter? _sws;
    private readonly Packet? _packet;
    private Frame? _src;
    private Frame? _yuv;
    private long _pts;
    private int _width;
    private int _height;
    private int _framesSinceKey;

    public ScreenCodec ScreenCodecKind => _codec;
    public bool IsJpegFallback => _codec == ScreenCodec.Jpeg;
    public int EncodeWidth => _width;
    public int EncodeHeight => _height;

    private VideoEncoder(ScreenCodec codec, CodecContext? enc, int width, int height)
    {
        _codec = codec;
        _enc = enc;
        _width = width;
        _height = height;
        if (enc is not null)
        {
            _sws = new VideoFrameConverter();
            _packet = new Packet();
        }
    }

    /// <summary>Max capture/encode width. Mild caps only — do not starve VP9/AV1 vs VP8.</summary>
    public static int MaxWidthFor(ScreenCodec codec, int requestedMax) => codec switch
    {
        ScreenCodec.Av1 => Math.Min(requestedMax, 1280),
        ScreenCodec.Vp9 => Math.Min(requestedMax, 1600),
        _ => requestedMax,
    };

    /// <summary>Target FPS cap. AV1 slightly below VP9; both near VP8 usability.</summary>
    public static int FpsFor(ScreenCodec codec, int requestedFps) => codec switch
    {
        ScreenCodec.Av1 => Math.Min(requestedFps, 7),
        ScreenCodec.Vp9 => Math.Min(requestedFps, 8),
        _ => requestedFps,
    };

    public static VideoEncoder Create(QualityProfile profile, int width, int height)
    {
        width = Math.Max(2, width & ~1);
        height = Math.Max(2, height & ~1);
        var fps = Math.Max(1, FpsFor(profile.Codec, profile.Fps));
        var requested = profile.Codec;

        if (requested == ScreenCodec.Jpeg)
            return new VideoEncoder(ScreenCodec.Jpeg, null, width, height);

        try
        {
            return requested switch
            {
                ScreenCodec.Av1 => CreateFfmpeg(ScreenCodec.Av1, "libaom-av1", width, height, fps, profile),
                ScreenCodec.Vp9 => CreateFfmpeg(ScreenCodec.Vp9, "libvpx-vp9", width, height, fps, profile),
                _ => CreateFfmpeg(ScreenCodec.Vp8, "libvpx", width, height, fps, profile),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Encoder {requested} failed ({ex.Message}); falling back.");
            if (requested is ScreenCodec.Av1 or ScreenCodec.Vp9)
            {
                try
                {
                    var vp8Profile = profile with { Codec = ScreenCodec.Vp8 };
                    return CreateFfmpeg(ScreenCodec.Vp8, "libvpx", width, height, Math.Max(1, fps), vp8Profile);
                }
                catch { /* fall through */ }
            }

            return new VideoEncoder(ScreenCodec.Jpeg, null, width, height);
        }
    }

    private static VideoEncoder CreateFfmpeg(
        ScreenCodec screenCodec,
        string encoderName,
        int width,
        int height,
        int fps,
        QualityProfile profile)
    {
        var ffCodec = Sdcb.FFmpeg.Codecs.Codec.FindEncoderByName(encoderName);
        if (ffCodec is null)
            throw new InvalidOperationException($"Encoder {encoderName} not found.");

        // Prefer quality-preset bitrate; keep a small codec-specific floor for VP9/AV1 when used.
        var bitRate = profile.BitRate > 0
            ? profile.BitRate
            : screenCodec switch
            {
                ScreenCodec.Av1 => 1_800_000L,
                ScreenCodec.Vp9 => 1_400_000L,
                _ => 1_000_000L,
            };

        var enc = new CodecContext(ffCodec)
        {
            Width = width,
            Height = height,
            TimeBase = new AVRational(1, fps),
            Framerate = new AVRational(fps, 1),
            PixelFormat = AVPixelFormat.Yuv420p,
            BitRate = bitRate,
            GopSize = Math.Max(4, fps), // ~1s keyframes; lower latency than 2s
            MaxBFrames = 0,
            ThreadCount = Math.Clamp(Environment.ProcessorCount, 2, 4),
        };

        // Low-delay: no frame reordering / minimal buffering.
        enc.Flags |= AV_CODEC_FLAG.LowDelay;

        var cpuUsed = Math.Clamp(profile.CpuUsed, 0, 16);
        var opts = BuildRealtimeOptions(screenCodec, cpuUsed);
        enc.Open(ffCodec, opts);
        var line =
            $"Encoder ready: {screenCodec} {width}x{height} @{fps}fps bitrate={enc.BitRate} cpu-used={cpuUsed} " +
            $"quality={profile.Quality}";
        Console.WriteLine(line);
        try
        {
            var logPath = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? ".",
                "bzlink-encoder.log");
            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { /* best-effort diagnostic log */ }
        return new VideoEncoder(screenCodec, enc, width, height);
    }

    private static MediaDictionary BuildRealtimeOptions(ScreenCodec codec, int cpuUsed)
    {
        var cpu = cpuUsed.ToString();
        return codec switch
        {
            // Without usage=realtime, libaom stays in "good" mode and is unusable for live share.
            ScreenCodec.Av1 => new MediaDictionary
            {
                ["usage"] = "realtime",
                ["cpu-used"] = cpu,
                ["row-mt"] = "1",
                ["tiles"] = "2x1",
                ["lag-in-frames"] = "0",
            },
            ScreenCodec.Vp9 => new MediaDictionary
            {
                ["deadline"] = "realtime",
                ["cpu-used"] = cpu,
                ["row-mt"] = "1",
                ["tile-columns"] = "2",
                ["frame-parallel"] = "1",
                ["lag-in-frames"] = "0",
            },
            _ => new MediaDictionary
            {
                ["deadline"] = "realtime",
                ["cpu-used"] = cpu,
                ["lag-in-frames"] = "0",
            },
        };
    }

    public EncodedFrame EncodeBgr(byte[] bgr, int width, int height, bool forceKeyframe)
    {
        if (_enc is null || _sws is null || _packet is null)
            throw new InvalidOperationException("JPEG fallback encoder has no video codec context.");

        width = Math.Max(2, width & ~1);
        height = Math.Max(2, height & ~1);
        if (width != _width || height != _height)
            throw new InvalidOperationException("Capture size changed; reconnect session.");

        EnsureFrames(width, height);

        unsafe
        {
            fixed (byte* p = bgr)
            {
                byte* dst = (byte*)_src!.Data[0];
                var stride = _src.Linesize[0];
                for (var y = 0; y < height; y++)
                    Buffer.MemoryCopy(p + y * width * 3, dst + y * stride, width * 3, width * 3);
            }
        }

        _sws.ConvertFrame(_src!, _yuv!);
        _yuv!.Pts = _pts++;
        if (forceKeyframe || _framesSinceKey >= _enc.GopSize)
        {
            _yuv.PictType = AVPictureType.I;
            _framesSinceKey = 0;
        }
        else
        {
            _yuv.PictType = AVPictureType.None;
            _framesSinceKey++;
        }

        _enc.SendFrame(_yuv);
        byte[]? payload = null;
        var key = false;
        while (true)
        {
            _packet.Unref();
            var r = _enc.ReceivePacket(_packet);
            if (r is CodecResult.Again or CodecResult.EOF)
                break;
            if (r != CodecResult.Success)
                break;
            payload = _packet.Data.ToArray();
            key = ((int)_packet.Flags & 1) != 0;
        }

        return new EncodedFrame(payload ?? Array.Empty<byte>(), key || forceKeyframe);
    }

    private void EnsureFrames(int width, int height)
    {
        if (_src is not null)
            return;

        _src = new Frame { Width = width, Height = height, Format = (int)AVPixelFormat.Bgr24 };
        _src.EnsureBuffer();
        _yuv = new Frame { Width = width, Height = height, Format = (int)AVPixelFormat.Yuv420p };
        _yuv.EnsureBuffer();
    }

    public void Dispose()
    {
        _packet?.Dispose();
        _sws?.Dispose();
        _src?.Dispose();
        _yuv?.Dispose();
        _enc?.Dispose();
    }

    internal readonly record struct EncodedFrame(byte[] Data, bool IsKeyframe);
}
