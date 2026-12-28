namespace LumiaView;

/// <summary>Shows the phone's screen and turns the mouse into a finger.</summary>
internal sealed class PhoneView : Control
{
    private readonly PhoneSession _session;
    private readonly FrameRenderer _renderer = new();
    private int _queued, _extraRotation;
    private bool _touching;
    private long _lastMove, _lastPaint;
    private int _shown;
    private StreamMode _mode;
    private readonly System.Windows.Forms.Timer _late = new();

    /// <summary>Quality smooths the colours, scales more carefully, and shows at most about 30 frames per second.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public StreamMode Mode
    {
        get => _mode;
        set { _mode = value; Invalidate(); }
    }

    /// <summary>Number of different frames drawn since the last call.</summary>
    public int TakeShownCount() { int n = _shown; _shown = 0; return n; }

    /// <summary>Clockwise degrees chosen by the user, on top of the phone's own orientation.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int ExtraRotation
    {
        get => _extraRotation;
        set { _extraRotation = value % 360; Invalidate(); }
    }

    public PhoneView(PhoneSession session)
    {
        _session = session;
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Theme.Back;
        session.FrameArrived += Refresh;
        session.StatusChanged += Refresh;
        _late.Tick += (_, _) => { _late.Stop(); Invalidate(); };
    }

    // Called on the USB thread; frames that arrive while a repaint is pending are skipped.
    private new void Refresh()
    {
        if (!IsHandleCreated || Interlocked.Exchange(ref _queued, 1) == 1) return;
        try { BeginInvoke(Show); }
        catch (InvalidOperationException) { } // closing
    }

    private new void Show()
    {
        _queued = 0;
        int wait = _mode == StreamMode.Quality ? (int)(_lastPaint + 30 - Environment.TickCount64) : 0;
        if (wait > 0)
        {
            // Too soon. Paint later instead of never, so the last frame of a movement always appears.
            if (!_late.Enabled) { _late.Interval = wait; _late.Start(); }
            return;
        }
        Invalidate();
        Update(); // paint now; otherwise painting waits until the message queue is empty
    }

    private ViewMap Map => new(_renderer.Info, _renderer.Info.UprightRotation + _extraRotation, ClientRectangle);

    protected override void OnPaint(PaintEventArgs e)
    {
        var status = _session.Status;
        if (status.State != LinkState.Live) { PaintMessage(e.Graphics, status); return; }
        _lastPaint = Environment.TickCount64;
        if (_renderer.Draw(e.Graphics, _session.Frames, _extraRotation, ClientSize, _mode)) _shown++;
    }

    private void PaintMessage(Graphics g, Status s)
    {
        (string title, string text) = s.State switch
        {
            LinkState.NoPhone => ("Plug in your Lumia", "Connect it with a USB cable and unlock it."),
            LinkState.WaitingForPhone => ("Look at your phone", "Unlock it and tap Yes when it asks to allow screen projection."),
            LinkState.Stopped => ("Projection stopped", "Press Connect to start again."),
            _ => ("Can't show the phone", ""),
        };
        if (s.Detail.Length > 0) text = text.Length > 0 ? $"{text}\n\n{s.Detail}" : s.Detail;
        int pad = LogicalToDeviceUnits(32);
        var area = Rectangle.Inflate(ClientRectangle, -pad, 0);
        using var big = new Font("Segoe UI Semilight", 20);
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak;
        int titleHeight = TextRenderer.MeasureText(g, title, big, area.Size, flags).Height;
        int y = Height / 2 - titleHeight - pad / 2;
        TextRenderer.DrawText(g, title, big, new Rectangle(area.X, y, area.Width, titleHeight), Theme.Text, flags);
        y += titleHeight + pad / 3;
        TextRenderer.DrawText(g, text, Font, new Rectangle(area.X, y, area.Width, Height - y), Theme.Dim, flags);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_session.Status.State != LinkState.Live || !_renderer.HasFrame) return;
        if (e.Button == MouseButtons.Right) { _session.Press(PhoneButton.Back, true); return; }
        if (e.Button != MouseButtons.Left || !Map.Bounds.Contains(e.Location)) return;
        _touching = true;
        var p = Map.ToPhone(e.Location);
        _session.TouchDown(p.X, p.Y);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // Same limit as the official viewer: at most one move every 12 ms. The release always has the final position.
        if (!_touching || Environment.TickCount64 - _lastMove < 12) return;
        _lastMove = Environment.TickCount64;
        var p = Map.ToPhone(e.Location);
        _session.TouchMove(p.X, p.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) _session.Press(PhoneButton.Back, false);
        if (e.Button == MouseButtons.Left) Release(e.Location);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) Release(PointToClient(MousePosition));
    }

    private void Release(Point at)
    {
        if (!_touching) return;
        _touching = false;
        var p = Map.ToPhone(at);
        _session.TouchUp(p.X, p.Y);
    }

    /// <summary>The picture as shown (upright), at the phone's transmitted resolution, or twice that in Quality mode. Null before the first frame.</summary>
    public Bitmap? Snapshot()
    {
        Bitmap? raw = null;
        long version = 0;
        if (!_session.Frames.CopyTo(ref raw, ref version, out var info, _mode)) return null;
        using (raw)
        {
            int cw = info.UprightRotation + _extraRotation;
            var size = ViewMap.RotatedSize(info, cw);
            if (_mode == StreamMode.Quality) size *= 2;
            var shot = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(shot);
            new ViewMap(info, cw, new RectangleF(PointF.Empty, size)).Draw(g, raw!, _mode);
            return shot;
        }
    }
}

internal static class Theme
{
    public static readonly Color Back = Color.FromArgb(18, 18, 20), Panel = Color.FromArgb(32, 32, 36), Button = Color.FromArgb(48, 48, 54),
        Hover = Color.FromArgb(64, 64, 72), Text = Color.FromArgb(240, 240, 242), Dim = Color.FromArgb(168, 168, 176),
        Disabled = Color.FromArgb(120, 120, 128),
        Accent = Color.FromArgb(0, 103, 184), Record = Color.FromArgb(196, 43, 28);
}

/// <summary>Flat button that never takes the keyboard focus, so shortcuts keep working.</summary>
internal sealed class FlatKey : Button
{
    public FlatKey(string text, Color? colour = null)
    {
        SetStyle(ControlStyles.Selectable, false);
        Text = text;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = colour ?? Theme.Button;
        FlatAppearance.MouseOverBackColor = colour is { } c ? ControlPaint.Light(c, 0.2f) : Theme.Hover;
        ForeColor = Theme.Text;
        UseMnemonic = false;
        Dock = DockStyle.Fill;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Enabled) { base.OnPaint(e); return; }
        // Windows draws disabled text almost black, which can't be read on a dark button.
        e.Graphics.Clear(BackColor);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Theme.Disabled, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}
