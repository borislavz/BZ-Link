using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BzLink.Protocol;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace BzLink.Master;

internal sealed class VideoDecoder : IDisposable
{
    private CodecContext? _dec;
    private readonly VideoFrameConverter _sws = new();
    private Frame? _bgr;
    private ScreenCodec _codec = ScreenCodec.Jpeg;
    private int _width;
    private int _height;

    public void Configure(ScreenCodec codec, int width, int height)
    {
        if (_dec is not null && _codec == codec && _width == width && _height == height)
            return;

        DisposeDecoder();
        _codec = codec;
        _width = width;
        _height = height;

        if (codec == ScreenCodec.Jpeg)
            return;

        var id = codec switch
        {
            ScreenCodec.Av1 => AVCodecID.Av1,
            ScreenCodec.Vp9 => AVCodecID.Vp9,
            _ => AVCodecID.Vp8,
        };
        var c = Sdcb.FFmpeg.Codecs.Codec.FindDecoderById(id);
        _dec = new CodecContext(c);
        _dec.Open(c);
    }

    public BitmapSource? Decode(FrameMessage frame)
    {
        if (frame.Codec == ScreenCodec.Jpeg || frame.Payload.Length == 0)
            return DecodeJpeg(frame.Payload);

        Configure(frame.Codec, frame.Width, frame.Height);
        if (_dec is null)
            return DecodeJpeg(frame.Payload);

        unsafe
        {
            AVPacket* raw = ffmpeg.av_packet_alloc();
            try
            {
                fixed (byte* p = frame.Payload)
                {
                    raw->data = p;
                    raw->size = frame.Payload.Length;
                    var err = ffmpeg.avcodec_send_packet(_dec, raw);
                    if (err < 0)
                        return null;

                    using var outFrame = new Frame();
                    var r = _dec.ReceiveFrame(outFrame);
                    if (r != CodecResult.Success)
                        return null;

                    _bgr?.Dispose();
                    _bgr = new Frame
                    {
                        Width = outFrame.Width,
                        Height = outFrame.Height,
                        Format = (int)AVPixelFormat.Bgr24,
                    };
                    _bgr.EnsureBuffer();
                    _sws.ConvertFrame(outFrame, _bgr);
                    return ToBitmapSource(_bgr);
                }
            }
            finally
            {
                raw->data = null;
                raw->size = 0;
                ffmpeg.av_packet_free(&raw);
            }
        }
    }

    private static BitmapSource? DecodeJpeg(byte[] jpeg)
    {
        if (jpeg.Length == 0) return null;
        var image = new BitmapImage();
        using var ms = new System.IO.MemoryStream(jpeg);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static BitmapSource ToBitmapSource(Frame bgr)
    {
        var w = bgr.Width;
        var h = bgr.Height;
        var stride = bgr.Linesize[0];
        var pixels = new byte[stride * h];
        Marshal.Copy(bgr.Data[0], pixels, 0, pixels.Length);

        var bmp = BitmapSource.Create(
            w, h, 96, 96,
            PixelFormats.Bgr24,
            null,
            pixels,
            stride);
        bmp.Freeze();
        return bmp;
    }

    private void DisposeDecoder()
    {
        _dec?.Dispose();
        _dec = null;
        _bgr?.Dispose();
        _bgr = null;
    }

    public void Dispose()
    {
        DisposeDecoder();
        _sws.Dispose();
    }
}
