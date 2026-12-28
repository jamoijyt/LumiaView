using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LumiaView;

/// <summary>A simulated Lumia that follows the real driver's state machine. Used by --demo and by the tests.</summary>
internal sealed class FakePhone : IPhoneFinder
{
    public Lumia Model { get; }
    /// <summary>Picture size, and the screen size the phone reports. Touches use the latter.</summary>
    public int W { get; }
    public int H { get; }
    public int ScreenW { get; }
    public int ScreenH { get; }
    private int Pitch => (W * 2 + 31) / 32 * 32; // a real 950 sends 450-pixel rows padded to 464

    public FakePhone(Lumia? model = null)
    {
        Model = model ?? Lumia.Find("Lumia 950")!;
        (W, H) = (Model.UsbPicture.Width, Model.UsbPicture.Height);
        (ScreenW, ScreenH) = (Model.Screen.Width, Model.Screen.Height);
        if (ScreenW == 1440) (ScreenW, ScreenH) = (720, 1280); // seen on a real 950
    }

    /// <summary>When set, headers leave the sizes out, like the oldest phone software.</summary>
    public bool NoSizes { get; set; }
    /// <summary>1024 on USB 3, 512 on USB 2.</summary>
    public int HeaderSize { get; set; } = 1024;
    private readonly object _lock = new();
    private int _generation;
    private float _scroll, _scrollFrom, _downY;
    private PointF? _finger;
    private string _screen = "Start";
    private long _lastInput;
    private double _nextFrame;
    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    // Driver states: 4 connected, 5 viewer stopped, 6 asking the user, 7 streaming, 8 stopped on the phone.
    public int State { get; private set; } = 4;
    public bool Plugged { get; set; } = true;
    public bool AutoAccept { get; set; } = true;
    public int AcceptDelay { get; set; }
    public int Orientation { get; set; } = 1;
    /// <summary>When set, frames are this solid colour, so tests can check colours.</summary>
    public Color? Solid { get; set; }
    /// <summary>When set, USB reads return this many bytes regardless of where frames begin and end.</summary>
    public int ReadChunk { get; set; }
    /// <summary>Draws a differently coloured pixel in each corner, so tests can check the position.</summary>
    public bool Corners { get; set; }
    public int Prompts { get; private set; }
    public List<byte> Requests { get; } = [];
    public List<(long Time, byte[] Message)> Inputs { get; } = [];

    public bool IsPresent() => Plugged;
    public IPhoneLink? Open() => Plugged ? new Link(this) : null;
    public string Hint() => "";
    public void Accept() { lock (_lock) if (State == 6) State = 7; }
    public void StopOnPhone() { lock (_lock) if (State is 6 or 7) State = 8; }

    private bool Control(byte request)
    {
        lock (_lock)
        {
            if (!Plugged) return false;
            Requests.Add(request);
            switch (request)
            {
                case Request.Stop: State = 5; return true;
                case Request.Start:
                    State = 6;
                    Prompts++;
                    int g = ++_generation;
                    if (AutoAccept) Task.Delay(AcceptDelay).ContinueWith(_ => { lock (_lock) if (g == _generation) Accept(); });
                    return true;
                case Request.Ready: return State is 6 or 7;
                default: return false;
            }
        }
    }

    private void Receive(byte[] m)
    {
        lock (_lock)
        {
            Inputs.Add((Environment.TickCount64, m));
            _lastInput = Environment.TickCount64;
            uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(o));
            if (U32(0x18) == 1)
            {
                if (m[0x20] == 1) _screen = (PhoneButton)U32(0x1C) switch { PhoneButton.Start => "Start", PhoneButton.Search => "Search", _ => "Back" };
                return;
            }
            if (U32(0x24) != (uint)ContactState.Down) { _finger = null; return; }
            var p = new PointF(BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(0x2C)) * (float)W / ScreenW,
                               BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(0x2E)) * (float)H / ScreenH);
            if (_finger == null) { _downY = p.Y; _scrollFrom = _scroll; }
            _finger = p;
            _scroll = Math.Clamp(_scrollFrom + p.Y - _downY, -900, 0);
        }
    }

    private byte[] Frame()
    {
        lock (_lock)
        {
            if (_finger != null && Environment.TickCount64 - _lastInput > 1000) _finger = null; // like the real phone
            using var bmp = new Bitmap(W, H, PixelFormat.Format16bppRgb565);
            using (var g = Graphics.FromImage(bmp)) if (Solid is { } c) g.Clear(c); else Paint(g);
            if (Corners)
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Black);
                bmp.SetPixel(0, 0, Color.Red); bmp.SetPixel(W - 1, 0, Color.Lime); bmp.SetPixel(0, H - 1, Color.Blue); bmp.SetPixel(W - 1, H - 1, Color.White);
            }
            var data = new byte[HeaderSize + Pitch * H];
            void U32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(o), v);
            void U16(int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(o), (ushort)v);
            U32(0, Protocol.Magic); U32(4, 2); U32(8, (uint)data.Length);
            U32(0x18, 16); U32(0x1C, (uint)Pitch);
            if (NoSizes) U32(0x1C, 0);
            else { U16(0x20, ScreenW); U16(0x22, ScreenH); U16(0x24, W); U16(0x26, H); }
            U16(0x28, Orientation);
            var bits = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format16bppRgb565);
            for (int y = 0; y < H; y++) Marshal.Copy(bits.Scan0 + y * bits.Stride, data, HeaderSize + y * Pitch, W * 2);
            bmp.UnlockBits(bits);
            return data;
        }
    }

    private void Paint(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Black);
        var state = g.Save();
        int w = W, h = H;
        // The real phone always sends a portrait picture, with landscape content lying on its side.
        if (Orientation == 2) { g.TranslateTransform(W, 0); g.RotateTransform(90); (w, h) = (H, W); }
        else if (Orientation == 8) { g.TranslateTransform(0, H); g.RotateTransform(-90); (w, h) = (H, W); }
        else if (Orientation == 4) { g.TranslateTransform(W, H); g.RotateTransform(180); }
        using var small = new Font("Segoe UI", 18, GraphicsUnit.Pixel);
        using var big = new Font("Segoe UI Light", 44, GraphicsUnit.Pixel);
        g.DrawString(DateTime.Now.ToString("HH:mm:ss"), small, Brushes.White, w - 90, 8);
        g.DrawString("Simulated phone", small, Brushes.White, 12, 8);
        g.SetClip(new Rectangle(0, 44, w, h - 44));
        Color[] tiles = [Color.FromArgb(0, 120, 215), Color.FromArgb(0, 153, 188), Color.FromArgb(16, 124, 16), Color.FromArgb(202, 80, 16), Color.FromArgb(135, 100, 184)];
        int columns = w / 146;
        for (int i = 0; i < 30; i++)
        {
            using var b = new SolidBrush(tiles[i * 7 % tiles.Length]);
            var r = new RectangleF(i % columns * 146 + 8, 130 + i / columns * 146 + _scroll, 138, 138);
            g.FillRectangle(b, r);
            g.DrawString($"Tile {i + 1}", small, Brushes.White, r.X + 8, r.Bottom - 32);
        }
        g.DrawString(_screen, big, Brushes.White, 8, 56 + _scroll);
        double t = Environment.TickCount64 / 600.0;
        g.FillEllipse(Brushes.White, (float)(w / 2 - 8 + Math.Sin(t) * (w / 2 - 24)), h - 24, 16, 16);
        g.Restore(state);
        if (_finger is { } f)
        {
            using var dot = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
            g.FillEllipse(dot, f.X - 26, f.Y - 26, 52, 52);
        }
    }

    private sealed class Link(FakePhone phone) : IPhoneLink
    {
        private readonly ManualResetEvent _done = new(false);
        private volatile bool _closed;
        private byte[]? _data;
        private byte[] _pending = [];

        public string Name => $"Simulated Lumia {phone.Model.Model}";
        public WaitHandle ReadDone => _done;
        public bool Control(byte request) => phone.Control(request);
        public bool Write(byte[] message) { if (!phone.Plugged) return false; phone.Receive(message); return true; }

        public void BeginRead()
        {
            _done.Reset();
            _data = null;
            Task.Run(async () =>
            {
                if (phone.ReadChunk == 0 || _pending.Length < phone.ReadChunk) // a new frame is needed
                do
                {
                    // Keeps to 60 Hz like a real screen; Task.Delay alone is too coarse for that.
                    double wait = phone._nextFrame - Now;
                    if (wait > 20) await Task.Delay((int)wait - 16);
                    SpinWait.SpinUntil(() => _closed || Now >= phone._nextFrame);
                    phone._nextFrame = Math.Max(phone._nextFrame + 1000.0 / 60, Now - 5);
                } while (!_closed && phone.Plugged && phone.State != 7);
                if (_closed) return;
                if (!phone.Plugged) _data = null;
                else if (phone.ReadChunk == 0) _data = phone.Frame();
                else
                {
                    while (_pending.Length < phone.ReadChunk) _pending = [.. _pending, .. phone.Frame()];
                    _data = _pending[..phone.ReadChunk];
                    _pending = _pending[phone.ReadChunk..];
                }
                try { _done.Set(); } catch (ObjectDisposedException) { }
            });
        }

        public ReadOnlySpan<byte> EndRead() => _data ?? throw new IOException("Unplugged.");
        public void Dispose() { _closed = true; _done.Dispose(); }
    }
}
