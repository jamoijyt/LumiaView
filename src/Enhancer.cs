namespace LumiaView;

/// <summary>What to favour: smooth motion, or the best-looking picture.</summary>
internal enum StreamMode { Performance, Quality }

/// <summary>Smooths the colour steps left by the phone's 16-bit colour, without blurring edges or text.</summary>
internal static class Enhancer
{
    // One step is 8 (red, blue) or 4 (green). Neighbours up to one step away are the same shade before rounding;
    // anything further apart is real detail.
    private const int StepRB = 9, StepG = 5;

    public static void Smooth(int[] src, int[] dst, int width, int height)
    {
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x, c = src[i];
                int cr = c >> 16 & 255, cg = c >> 8 & 255, cb = c & 255;
                int r = 0, g = 0, b = 0, n = 0;
                for (int dy = -2; dy <= 2; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= height) continue;
                    int row = yy * width;
                    for (int xx = Math.Max(0, x - 2); xx <= Math.Min(width - 1, x + 2); xx++)
                    {
                        int p = src[row + xx];
                        int pr = p >> 16 & 255, pg = p >> 8 & 255, pb = p & 255;
                        if (Math.Abs(pr - cr) > StepRB || Math.Abs(pg - cg) > StepG || Math.Abs(pb - cb) > StepRB) continue;
                        r += pr; g += pg; b += pb; n++;
                    }
                }
                dst[i] = unchecked((int)0xFF000000) | (r + n / 2) / n << 16 | (g + n / 2) / n << 8 | (b + n / 2) / n;
            }
        });
    }
}
