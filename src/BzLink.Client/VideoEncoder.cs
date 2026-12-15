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

    public static VideoEncoder Create(ScreenCodec requested, int width, int height, int fps)
    {
        width = Math.Max(2, width & ~1);
        height = Math.Max(2, height & ~1);

        if (requested == ScreenCodec.Jpeg)
            return new VideoEncoder(ScreenCodec.Jpeg, null, width, height);

        try
        {
            return requested switch
            {
                ScreenCodec.Av1 => CreateFfmpeg(ScreenCodec.Av1, "libaom-av1", width, height, fps),
                ScreenCodec.Vp9 => CreateFfmpeg(ScreenCodec.Vp9, "libvpx-vp9", width, height, fps),
                _ => CreateFfmpeg(ScreenCodec.Vp8, "libvpx", width, height, fps),
            };
        }
        catch
        {
            // Prefer a lighter video codec before JPEG if the requested one failed.
            if (requested is ScreenCodec.Av1 or ScreenCodec.Vp9)
            {
                try { return CreateFfmpeg(ScreenCodec.Vp8, "libvpx", width, height, fps); }
                catch { /* fall through */ }
            }

            return new VideoEncoder(ScreenCodec.Jpeg, null, width, height);
        }
    }

    private static VideoEncoder CreateFfmpeg(ScreenCodec screenCodec, string encoderName, int width, int height, int fps)
    {
        var ffCodec = Sdcb.FFmpeg.Codecs.Codec.FindEncoderByName(encoderName);
        if (ffCodec is null)
            throw new InvalidOperationException($"Encoder {encoderName} not found.");
        var enc = new CodecContext(ffCodec)
        {
            Width = width,
            Height = height,
            TimeBase = new AVRational(1, fps),
            Framerate = new AVRational(fps, 1),
            PixelFormat = AVPixelFormat.Yuv420p,
            BitRate = screenCodec switch
            {
                ScreenCodec.Av1 => 700_000,
                ScreenCodec.Vp9 => 900_000,
                _ => 1_200_000,
            },
            GopSize = Math.Max(8, fps * 2),
            MaxBFrames = 0,
            ThreadCount = 2,
        };

        var opts = screenCodec == ScreenCodec.Av1
            ? new MediaDictionary { ["cpu-used"] = "8" }
            : new MediaDictionary { ["deadline"] = "realtime", ["cpu-used"] = "8" };

        enc.Open(ffCodec, opts);
        return new VideoEncoder(screenCodec, enc, width, height);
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
