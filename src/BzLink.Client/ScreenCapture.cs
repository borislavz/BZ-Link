using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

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

    /// <summary>BGR24 packed bitmap, even dimensions (for YUV420).</summary>
    public (int Width, int Height, byte[] Bgr) CaptureBgr(int maxWidth)
    {
        lock (_gate)
        {
            using var bitmap = CaptureBitmap(maxWidth);
            var w = bitmap.Width & ~1;
            var h = bitmap.Height & ~1;
            if (w <= 0 || h <= 0)
                throw new InvalidOperationException("Invalid capture size.");

            var rect = new Rectangle(0, 0, w, h);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var stride = data.Stride;
                var bgr = new byte[w * h * 3];
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(data.Scan0 + y * stride, bgr, y * w * 3, w * 3);
                }

                return (w, h, bgr);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
    }

    public byte[] CaptureJpeg(int maxWidth, int quality)
    {
        lock (_gate)
        {
            using var bitmap = CaptureBitmap(maxWidth);
            _jpegBuffer ??= new MemoryStream(256 * 1024);
            _jpegBuffer.SetLength(0);
            var encoder = GetJpegEncoder();
            using var eps = new EncoderParameters(1);
            eps.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            bitmap.Save(_jpegBuffer, encoder, eps);
            return _jpegBuffer.ToArray();
        }
    }

    private Bitmap CaptureBitmap(int maxWidth)
    {
        var (ox, oy, width, height) = GetVirtualScreenBounds();
        var scale = width > maxWidth ? (double)maxWidth / width : 1.0;
        var outW = Math.Max(2, (int)(width * scale)) & ~1;
        var outH = Math.Max(2, (int)(height * scale)) & ~1;

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        var memDc = NativeMethods.CreateCompatibleDC(screenDc);
        var hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
        var old = NativeMethods.SelectObject(memDc, hBitmap);

        try
        {
            NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, ox, oy, NativeMethods.SRCCOPY);
            using var full = Image.FromHbitmap(hBitmap);
            if (scale < 1.0 || full.Width != outW || full.Height != outH)
                return new Bitmap(full, outW, outH);
            return new Bitmap(full);
        }
        finally
        {
            NativeMethods.SelectObject(memDc, old);
            NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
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
