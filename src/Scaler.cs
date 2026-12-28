using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LumiaView;

/// <summary>Turns, scales and draws pictures on all CPU cores. GDI+ uses one, which is too slow for 60 fps in a big window.</summary>
internal static class Scaler
{
    /// <summary>Rotates clockwise by 90, 180 or 270 degrees.</summary>
    public static void Rotate(int[] src, int width, int height, int[] dst, int cw)
    {
        int outWidth = cw == 180 ? width : height;
        Parallel.For(0, cw == 180 ? height : width, y =>
        {
            for (int x = 0; x < outWidth; x++)
                dst[y * outWidth + x] = cw switch
                {
                    90 => src[(height - 1 - x) * width + y],
                    180 => src[(height - 1 - y) * width + width - 1 - x],
                    _ => src[x * width + width - 1 - y],
                };
        });
    }

    /// <param name="cubic">Catmull-Rom, which looks sharper. Otherwise bilinear.</param>
    public static void Scale(int[] src, int width, int height, int[] dst, int outWidth, int outHeight, bool cubic)
    {
        int taps = cubic ? 4 : 2;
        var (xi, xw) = Weights(width, outWidth, cubic);
        var (yi, yw) = Weights(height, outHeight, cubic);
        Parallel.For(0, outHeight, () => new Vector4[width], (y, _, row) =>
        {
            // Blend whole source rows first, then the pixels along the resulting row.
            Array.Clear(row);
            for (int t = 0; t < taps; t++)
            {
                float w = yw[y * taps + t];
                var line = src.AsSpan(yi[y * taps + t] * width, width);
                for (int x = 0; x < line.Length; x++) row[x] += Unpack(line[x]) * w;
            }
            var o = dst.AsSpan(y * outWidth, outWidth);
            for (int x = 0, k = 0; x < o.Length; x++)
            {
                var v = new Vector4(0.5f);
                for (int t = 0; t < taps; t++, k++) v += row[xi[k]] * xw[k];
                v = Vector4.Clamp(v, Vector4.Zero, new Vector4(255));
                o[x] = unchecked((int)0xFF000000) | (int)v.X << 16 | (int)v.Y << 8 | (int)v.Z;
            }
            return row;
        }, _ => { });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Unpack(int c) => new(c >> 16 & 255, c >> 8 & 255, c & 255, 0);

    private static (int[] Index, float[] Weight) Weights(int size, int outSize, bool cubic)
    {
        int taps = cubic ? 4 : 2;
        var index = new int[outSize * taps];
        var weight = new float[outSize * taps];
        for (int i = 0; i < outSize; i++)
        {
            float p = (i + 0.5f) * size / outSize - 0.5f;
            int first = (int)MathF.Floor(p);
            float f = p - first;
            float[] w = cubic
                ? [f * (-0.5f + f * (1 - 0.5f * f)), 1 + f * f * (-2.5f + 1.5f * f), f * (0.5f + f * (2 - 1.5f * f)), f * f * (-0.5f + 0.5f * f)]
                : [1 - f, f];
            for (int t = 0; t < taps; t++)
            {
                index[i * taps + t] = Math.Clamp(first + t - (cubic ? 1 : 0), 0, size - 1);
                weight[i * taps + t] = w[t];
            }
        }
        return (index, weight);
    }

    /// <summary>Copies pixels to the screen without scaling.</summary>
    public static unsafe void Blit(Graphics g, int[] pixels, Rectangle at)
    {
        var header = new BitmapInfoHeader { Size = sizeof(BitmapInfoHeader), Width = at.Width, Height = -at.Height, Planes = 1, BitCount = 32 };
        IntPtr hdc = g.GetHdc();
        try
        {
            fixed (int* p = pixels)
                SetDIBitsToDevice(hdc, at.X, at.Y, at.Width, at.Height, 0, 0, 0, at.Height, p, &header, 0);
        }
        finally { g.ReleaseHdc(hdc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }

    [DllImport("gdi32.dll")]
    private static extern unsafe int SetDIBitsToDevice(IntPtr hdc, int x, int y, int w, int h, int sx, int sy, int start, int lines, void* bits, BitmapInfoHeader* info, int usage);
}

/// <summary>Everything between a stored frame and the window: smoothing, turning, scaling. Reuses its buffers.</summary>
internal sealed class FrameRenderer
{
    private int[] _raw = [], _smooth = [], _turned = [], _out = [];
    private long _version;
    private FrameInfo _info;
    private (int Cw, Size Size, StreamMode Mode) _done;

    public bool HasFrame => _version != 0;
    public FrameInfo Info => _info;

    /// <summary>Draws the newest frame. True if it is one that wasn't drawn before.</summary>
    public bool Draw(Graphics g, FrameStore frames, int extraRotation, Size area, StreamMode mode)
    {
        bool fresh = frames.CopyPixels(ref _raw, ref _version, out var info);
        if (fresh) _info = info;
        if (!HasFrame || area.Width <= 0 || area.Height <= 0) return false;
        int cw = ((_info.UprightRotation + extraRotation) % 360 + 360) % 360;
        var at = Rectangle.Round(new ViewMap(_info, cw, new RectangleF(PointF.Empty, area)).Bounds);
        if (at.Width <= 0 || at.Height <= 0) return false;
        if (fresh || _done != (cw, at.Size, mode))
        {
            Prepare(cw, at.Size, mode);
            _done = (cw, at.Size, mode);
        }
        Scaler.Blit(g, _out, at);
        return fresh;
    }

    private void Prepare(int cw, Size size, StreamMode mode)
    {
        int n = _info.Width * _info.Height;
        var from = _raw;
        if (mode == StreamMode.Quality)
        {
            Grow(ref _smooth, n);
            Enhancer.Smooth(from, _smooth, _info.Width, _info.Height);
            from = _smooth;
        }
        if (cw != 0)
        {
            Grow(ref _turned, n);
            Scaler.Rotate(from, _info.Width, _info.Height, _turned, cw);
            from = _turned;
        }
        var shape = ViewMap.RotatedSize(_info, cw);
        Grow(ref _out, size.Width * size.Height);
        Scaler.Scale(from, shape.Width, shape.Height, _out, size.Width, size.Height, mode == StreamMode.Quality);
    }

    private static void Grow(ref int[] a, int n) { if (a.Length < n) a = new int[n]; }
}
