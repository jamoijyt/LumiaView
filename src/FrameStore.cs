using System.Buffers;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LumiaView;

/// <summary>Holds the newest frame. The USB thread writes it; the window and the recorder each copy it out.</summary>
internal sealed class FrameStore
{
    private static readonly int[] Rgb565 = BuildTable();
    private readonly object _lock = new();
    private int[] _pixels = [];
    private FrameInfo _info;
    private long _version;

    public long Version => Interlocked.Read(ref _version);
    public FrameInfo Info { get { lock (_lock) return _info; } }

    public void Update(ReadOnlySpan<byte> data, FrameInfo info, int stride, int offset)
    {
        lock (_lock)
        {
            if (_pixels.Length != info.Width * info.Height) _pixels = new int[info.Width * info.Height];
            for (int y = 0; y < info.Height; y++)
            {
                var row = data.Slice(offset + y * stride, info.Width * info.BytesPerPixel);
                var dst = _pixels.AsSpan(y * info.Width, info.Width);
                if (info.BytesPerPixel == 4) { MemoryMarshal.Cast<byte, int>(row).CopyTo(dst); continue; }
                var src = MemoryMarshal.Cast<byte, ushort>(row);
                for (int x = 0; x < dst.Length; x++) dst[x] = Rgb565[src[x]];
            }
            _info = info;
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Copies the newest frame's pixels if it is newer than <paramref name="version"/>.</summary>
    public bool CopyPixels(ref int[] pixels, ref long version, out FrameInfo info)
    {
        lock (_lock)
        {
            info = _info;
            if (version == _version) return false;
            if (pixels.Length < _pixels.Length) pixels = new int[_pixels.Length];
            _pixels.CopyTo(pixels, 0);
            version = _version;
            return true;
        }
    }

    /// <summary>Copies the newest frame into <paramref name="bitmap"/> if it is newer than <paramref name="version"/>.</summary>
    public bool CopyTo(ref Bitmap? bitmap, ref long version, out FrameInfo info, StreamMode mode = StreamMode.Performance)
    {
        int[]? raw = null;
        lock (_lock)
        {
            info = _info;
            if (_version == 0 || version == _version) return false;
            if (mode == StreamMode.Quality)
            {
                raw = ArrayPool<int>.Shared.Rent(_pixels.Length);
                _pixels.CopyTo(raw, 0);
            }
            else Fill(ref bitmap, _pixels, info);
            version = _version;
        }
        if (raw == null) return true;
        // The slow part runs outside the lock, so it never holds up the USB thread.
        var smooth = ArrayPool<int>.Shared.Rent(raw.Length);
        Enhancer.Smooth(raw, smooth, info.Width, info.Height);
        Fill(ref bitmap, smooth, info);
        ArrayPool<int>.Shared.Return(raw);
        ArrayPool<int>.Shared.Return(smooth);
        return true;
    }

    private static void Fill(ref Bitmap? bitmap, int[] pixels, FrameInfo info)
    {
        if (bitmap == null || bitmap.Width != info.Width || bitmap.Height != info.Height)
        {
            bitmap?.Dispose();
            bitmap = new Bitmap(info.Width, info.Height, PixelFormat.Format32bppRgb);
        }
        var bits = bitmap.LockBits(new Rectangle(0, 0, info.Width, info.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try { Marshal.Copy(pixels, 0, bits.Scan0, info.Width * info.Height); } // 32 bpp rows have no padding
        finally { bitmap.UnlockBits(bits); }
    }

    private static int[] BuildTable()
    {
        var t = new int[65536];
        for (int i = 0; i < t.Length; i++)
        {
            int r = i >> 11, g = (i >> 5) & 63, b = i & 31;
            t[i] = unchecked((int)0xFF000000) | (r << 3 | r >> 2) << 16 | (g << 2 | g >> 4) << 8 | (b << 3 | b >> 2);
        }
        return t;
    }
}
