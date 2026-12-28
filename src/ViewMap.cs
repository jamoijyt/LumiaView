using System.Drawing.Drawing2D;

namespace LumiaView;

/// <summary>Fits the phone image, rotated clockwise by 0/90/180/270 degrees, into a rectangle, and maps points back.</summary>
internal readonly struct ViewMap
{
    private readonly FrameInfo _frame;
    private readonly int _cw;
    private readonly float _scale;
    private readonly PointF _centre;

    public RectangleF Bounds { get; }

    public ViewMap(FrameInfo frame, int cw, RectangleF area)
    {
        _frame = frame;
        _cw = ((cw % 360) + 360) % 360;
        var size = RotatedSize(frame, _cw);
        _scale = Math.Min(area.Width / size.Width, area.Height / size.Height);
        _centre = new PointF(area.X + area.Width / 2, area.Y + area.Height / 2);
        float w = size.Width * _scale, h = size.Height * _scale;
        Bounds = new RectangleF(_centre.X - w / 2, _centre.Y - h / 2, w, h);
    }

    public static Size RotatedSize(FrameInfo f, int cw) =>
        cw % 180 == 0 ? new Size(f.Width, f.Height) : new Size(f.Height, f.Width);

    public void Draw(Graphics g, Bitmap image, StreamMode mode = StreamMode.Performance)
    {
        g.InterpolationMode = _scale == 1 ? InterpolationMode.NearestNeighbor
            : mode == StreamMode.Quality ? InterpolationMode.HighQualityBicubic : InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var state = g.Save();
        g.TranslateTransform(_centre.X, _centre.Y);
        g.RotateTransform(_cw);
        g.ScaleTransform(_scale, _scale);
        g.DrawImage(image, new RectangleF(-_frame.Width / 2f, -_frame.Height / 2f, _frame.Width, _frame.Height));
        g.Restore(state);
    }

    /// <summary>Window point to portrait phone-screen pixels, clamped to the screen.</summary>
    public Point ToPhone(PointF p)
    {
        float dx = (p.X - _centre.X) / _scale, dy = (p.Y - _centre.Y) / _scale;
        (float x, float y) = _cw switch
        {
            90 => (dy, -dx),
            180 => (-dx, -dy),
            270 => (-dy, dx),
            _ => (dx, dy),
        };
        x = (x + _frame.Width / 2f) * _frame.ScreenWidth / _frame.Width;
        y = (y + _frame.Height / 2f) * _frame.ScreenHeight / _frame.Height;
        return new Point(Math.Clamp((int)x, 0, _frame.ScreenWidth - 1), Math.Clamp((int)y, 0, _frame.ScreenHeight - 1));
    }
}
