using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace BzLink.Client;

internal sealed class ScreenCapture : IDisposable
{
    private readonly object _gate = new();
    private MemoryStream? _jpegBuffer;

    public (int Width, int Height) GetVirtualScreenSize()
    {
        var bounds = GetVirtualScreenBounds();
        return (bounds.Width, bounds.Height);
    }

    public (int OriginX, int OriginY, int Width, int Height) GetVirtualScreenBounds()
    {
        var x = NativeMethods.GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        var y = NativeMethods.GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        var w = NativeMethods.GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
        var h = NativeMethods.GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        if (w <= 0 || h <= 0)
            return (0, 0, NativeMethods.GetSystemMetrics(0), NativeMethods.GetSystemMetrics(1));
        return (x, y, w, h);
    }

    public byte[] CaptureJpeg(int maxWidth, int quality)
    {
        lock (_gate)
        {
            var (ox, oy, width, height) = GetVirtualScreenBounds();
            var scale = width > maxWidth ? (double)maxWidth / width : 1.0;
            var outW = Math.Max(1, (int)(width * scale));
            var outH = Math.Max(1, (int)(height * scale));

            var screenDc = NativeMethods.GetDC(IntPtr.Zero);
            var memDc = NativeMethods.CreateCompatibleDC(screenDc);
            var hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            var old = NativeMethods.SelectObject(memDc, hBitmap);

            try
            {
                NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, ox, oy, NativeMethods.SRCCOPY);
                using var full = Image.FromHbitmap(hBitmap);

                _jpegBuffer ??= new MemoryStream(256 * 1024);
                _jpegBuffer.SetLength(0);
                var encoder = GetJpegEncoder();
                using var eps = new EncoderParameters(1);
                eps.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);

                if (scale < 1.0)
                {
                    using var scaled = new Bitmap(full, outW, outH);
                    scaled.Save(_jpegBuffer, encoder, eps);
                }
                else
                {
                    full.Save(_jpegBuffer, encoder, eps);
                }

                return _jpegBuffer.ToArray();
            }
            finally
            {
                NativeMethods.SelectObject(memDc, old);
                NativeMethods.DeleteObject(hBitmap);
                NativeMethods.DeleteDC(memDc);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    private static ImageCodecInfo GetJpegEncoder()
    {
        foreach (var codec in ImageCodecInfo.GetImageEncoders())
        {
            if (codec.FormatID == ImageFormat.Jpeg.Guid)
                return codec;
        }

        throw new InvalidOperationException("JPEG encoder not found.");
    }

    public void Dispose()
    {
        _jpegBuffer?.Dispose();
        _jpegBuffer = null;
    }
}
