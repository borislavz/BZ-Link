using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace BzLink.Client;

internal sealed class ScreenCapture : IDisposable
{
    private readonly object _gate = new();
    private MemoryStream? _jpegBuffer;
    private IntPtr _memDc = IntPtr.Zero;
    private IntPtr _hBitmap = IntPtr.Zero;
    private IntPtr _oldObj = IntPtr.Zero;
    private int _bufW;
    private int _bufH;
    private byte[]? _bgr;
    private ImageCodecInfo? _jpegEncoder;
    private Bitmap? _jpegBitmap;
    private int _jpegBmpW;
    private int _jpegBmpH;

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

    /// <summary>BGR24 packed bitmap, even dimensions (for YUV420). Reuses internal buffer.</summary>
    public (int Width, int Height, byte[] Bgr, ulong ContentHash) CaptureBgr(int maxWidth)
    {
        lock (_gate)
        {
            var (w, h) = CaptureScaled(maxWidth, out var bgr);
            var hash = FrameHash.Compute(bgr, w * h * 3);
            return (w, h, bgr, hash);
        }
    }

    public (byte[] Jpeg, ulong ContentHash) CaptureJpeg(int maxWidth, int quality)
    {
        lock (_gate)
        {
            var (w, h) = CaptureScaled(maxWidth, out var bgr);
            var hash = FrameHash.Compute(bgr, w * h * 3);

            EnsureJpegBitmap(w, h);
            var bitmap = _jpegBitmap!;
            var rect = new Rectangle(0, 0, w, h);
            var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (var y = 0; y < h; y++)
                    Marshal.Copy(bgr, y * w * 3, data.Scan0 + y * data.Stride, w * 3);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            _jpegBuffer ??= new MemoryStream(256 * 1024);
            _jpegBuffer.SetLength(0);
            _jpegEncoder ??= GetJpegEncoder();
            using var eps = new EncoderParameters(1);
            eps.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            bitmap.Save(_jpegBuffer, _jpegEncoder, eps);
            return (_jpegBuffer.ToArray(), hash);
        }
    }

    /// <summary>
    /// StretchBlt straight to the encode size (avoids full-res BitBlt + GDI+ rescale).
    /// Reuses a compatible bitmap/DC and the BGR scratch buffer.
    /// </summary>
    private (int Width, int Height) CaptureScaled(int maxWidth, out byte[] bgr)
    {
        var (ox, oy, width, height) = GetVirtualScreenBounds();
        var scale = width > maxWidth ? (double)maxWidth / width : 1.0;
        var outW = Math.Max(2, (int)(width * scale)) & ~1;
        var outH = Math.Max(2, (int)(height * scale)) & ~1;

        EnsureScratch(outW, outH);

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        try
        {
            // COLORONCOLOR is much cheaper than HALFTONE and keeps capture usable when
            // Task Scheduler / mmc keep the desktop dirty every tick.
            NativeMethods.SetStretchBltMode(_memDc, NativeMethods.COLORONCOLOR);
            var ok = NativeMethods.StretchBlt(
                _memDc, 0, 0, outW, outH,
                screenDc, ox, oy, width, height,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            if (!ok)
            {
                // Fallback without CAPTUREBLT if the combination is rejected.
                NativeMethods.StretchBlt(
                    _memDc, 0, 0, outW, outH,
                    screenDc, ox, oy, width, height,
                    NativeMethods.SRCCOPY);
            }

            // 24bpp DIB rows are DWORD-aligned; pack into tightly packed BGR for the encoder.
            var stride = (outW * 3 + 3) & ~3;
            var dibBytes = stride * outH;
            var packed = outW * outH * 3;
            if (_bgr is null || _bgr.Length < Math.Max(dibBytes, packed))
                _bgr = new byte[Math.Max(dibBytes, packed)];

            var bi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = outW,
                    biHeight = -outH, // top-down
                    biPlanes = 1,
                    biBitCount = 24,
                    biCompression = 0,
                    biSizeImage = (uint)dibBytes,
                },
            };

            var got = NativeMethods.GetDIBits(_memDc, _hBitmap, 0, (uint)outH, _bgr, ref bi, NativeMethods.DIB_RGB_COLORS);
            if (got == 0)
                throw new InvalidOperationException("GetDIBits failed during screen capture.");

            if (stride != outW * 3)
            {
                // Compact padded rows in-place into packed BGR.
                for (var y = 1; y < outH; y++)
                    Buffer.BlockCopy(_bgr, y * stride, _bgr, y * outW * 3, outW * 3);
            }

            bgr = _bgr;
            return (outW, outH);
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void EnsureScratch(int width, int height)
    {
        if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero && _bufW == width && _bufH == height)
            return;

        ReleaseScratch();

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        try
        {
            _memDc = NativeMethods.CreateCompatibleDC(screenDc);
            _hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            _oldObj = NativeMethods.SelectObject(_memDc, _hBitmap);
            _bufW = width;
            _bufH = height;
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void EnsureJpegBitmap(int width, int height)
    {
        if (_jpegBitmap is not null && _jpegBmpW == width && _jpegBmpH == height)
            return;

        _jpegBitmap?.Dispose();
        _jpegBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        _jpegBmpW = width;
        _jpegBmpH = height;
    }

    private void ReleaseScratch()
    {
        if (_memDc != IntPtr.Zero && _oldObj != IntPtr.Zero)
            NativeMethods.SelectObject(_memDc, _oldObj);
        if (_hBitmap != IntPtr.Zero)
            NativeMethods.DeleteObject(_hBitmap);
        if (_memDc != IntPtr.Zero)
            NativeMethods.DeleteDC(_memDc);
        _oldObj = IntPtr.Zero;
        _hBitmap = IntPtr.Zero;
        _memDc = IntPtr.Zero;
        _bufW = 0;
        _bufH = 0;
        _jpegBitmap?.Dispose();
        _jpegBitmap = null;
        _jpegBmpW = 0;
        _jpegBmpH = 0;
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
        lock (_gate)
        {
            ReleaseScratch();
            _jpegBuffer?.Dispose();
            _jpegBuffer = null;
            _bgr = null;
        }
    }
}

/// <summary>Cheap content fingerprint — samples the packed BGR region for skip-unchanged checks.</summary>
internal static class FrameHash
{
    public static ulong Compute(byte[] data, int length)
    {
        length = Math.Clamp(length, 0, data.Length);
        ulong h = 14695981039346656037UL;
        var step = Math.Max(1, length / 8192);
        for (var i = 0; i < length; i += step)
        {
            h ^= data[i];
            h *= 1099511628211UL;
        }

        h ^= (ulong)length;
        return h;
    }
}
