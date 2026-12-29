using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using LumiaView;
using LinkState = LumiaView.LinkState;

if (args is ["--decode", var bin])
{
    var raw = File.ReadAllBytes(bin);
    Protocol.TryParse(raw, out var fi, out int st, out int of);
    var fs = new FrameStore();
    fs.Update(raw, fi, st, of);
    foreach (var mode in Enum.GetValues<StreamMode>()) { Bitmap? bm = null; long ver = 0; fs.CopyTo(ref bm, ref ver, out _, mode); bm!.Save(Path.ChangeExtension(bin, mode + ".png")); }
    Console.WriteLine($"{fi} stride {st} offset {of}");
    return 0;
}
if (args is ["--probe", var folder]) return Probe.Run(folder);
if (args is ["--sound", var output]) return SoundProbe.Run(output);

if (args is ["--bench", var shot])
{
    var raw = File.ReadAllBytes(shot);
    Protocol.TryParse(raw, out var fi, out int st, out int of);
    var fs = new FrameStore();
    foreach (var mode in Enum.GetValues<StreamMode>())
        foreach (var size in new[] { new Size(450, 800), new Size(608, 1080), new Size(810, 1440), new Size(1920, 1080) })
        {
            using var screen = BufferedGraphicsManager.Current.Allocate(Graphics.FromHwnd(0), new Rectangle(Point.Empty, size));
            var renderer = new FrameRenderer();
            int turn = size.Width > size.Height ? 90 : 0;
            for (int i = 0; i < 20; i++) { fs.Update(raw, fi, st, of); renderer.Draw(screen.Graphics, fs, turn, size, mode); } // warm up
            var c = Stopwatch.StartNew();
            for (int i = 0; i < 60; i++) { fs.Update(raw, fi, st, of); renderer.Draw(screen.Graphics, fs, turn, size, mode); }
            Console.WriteLine($"{mode} {size.Width}x{size.Height}: {c.Elapsed.TotalMilliseconds / 60:F1} ms per frame");
        }
    return 0;
}

// Runs every group at the same time, each with its own simulated phone. Exit code 1 if anything fails.
var results = new List<string>();
int failures = 0;
var temp = Directory.CreateTempSubdirectory("lumiaview-tests").FullName;

void Check(bool ok, string what)
{
    lock (results) { string line = $"{(ok ? "ok  " : "FAIL")} {what}"; results.Add(line); Console.WriteLine(line); if (!ok) failures++; }
}

bool Until(Func<bool> condition, int ms = 5000)
{
    var clock = Stopwatch.StartNew();
    while (clock.ElapsedMilliseconds < ms) { if (condition()) return true; Thread.Sleep(5); }
    return condition();
}

uint U32(byte[] m, int o) => BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(o));
ushort U16(byte[] m, int o) => BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(o));

string Run(string exe, params string[] a)
{
    var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var x in a) info.ArgumentList.Add(x);
    using var p = Process.Start(info)!;
    var s = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return s.Trim();
}

void InputFormat()
{
    var m = Protocol.Touch(1, ContactState.Down, ContactState.Up, 720, 1280);
    Check(m.Length == 192 && U32(m, 0) == 0x44555608 && U32(m, 4) == 3 && U32(m, 8) == 192, "touch header");
    Check(U32(m, 0x18) == 0 && U32(m, 0x1C) == 1 && U16(m, 0x20) == 1 && U32(m, 0x24) == 2 && U32(m, 0x28) == 0 && U16(m, 0x2C) == 720 && U16(m, 0x2E) == 1280, "touch contact layout");
    var b = Protocol.Button(PhoneButton.Search, true);
    Check(U32(b, 0x18) == 1 && U32(b, 0x1C) == 2 && b[0x20] == 1, "button layout");
}

byte[] MakeFrame(int w, int h, int bpp, int pad, byte fill, int header = 512)
{
    int stride = w * bpp / 8 + pad;
    var d = new byte[header + stride * h];
    d.AsSpan(header).Fill(fill);
    void P32(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(o), v);
    void P16(int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(o), (ushort)v);
    P32(0, 0x44555608); P32(4, 2); P32(8, d.Length); P32(0x18, bpp); P32(0x1C, pad == 0 ? 0 : stride);
    P16(0x20, 1440); P16(0x22, 2560); P16(0x24, w); P16(0x26, h); P16(0x28, 2);
    return d;
}

void Framing()
{
    foreach (var (bpp, pad, header) in new[] { (16, 0, 512), (16, 28, 512), (16, 28, 1024), (32, 0, 1024) })
        Check(Protocol.TryParse(MakeFrame(450, 800, bpp, pad, 1, header), out var i, out int s, out int o) && o == header && i.Width == 450 && i.ScreenHeight == 2560 && s == 450 * bpp / 8 + pad, $"parse {bpp} bpp, padding {pad}, header {header}");
    Check(!Protocol.TryParse(MakeFrame(450, 800, 16, 0, 1).AsSpan(0, 5000), out _, out _, out _), "reject cut-off frame");

    byte[][] frames = [MakeFrame(450, 800, 16, 0, 1), MakeFrame(480, 800, 16, 0, 2), MakeFrame(450, 800, 16, 0, 3)];
    var stream = frames.SelectMany(f => f).ToArray();
    foreach (int chunk in new[] { 512, 16384, 65536, 720512, 820736, stream.Length })
    {
        var a = new FrameAssembler();
        var got = new List<byte>();
        for (int o = 0; o < stream.Length; o += chunk)
        {
            a.Add(stream.AsSpan(o, Math.Min(chunk, stream.Length - o)));
            while (a.TryTake(out var m)) got.Add(m[^1]);
        }
        Check(got.SequenceEqual(new byte[] { 1, 2, 3 }), $"frames rebuilt from {chunk}-byte reads");
    }

    var lossy = new FrameAssembler();
    var seen = new List<byte>();
    foreach (var part in new[] { stream[1000..5000], frames[0][..300000], frames[1], frames[2] })
    {
        lossy.Add(part);
        while (lossy.TryTake(out var m)) seen.Add(m[^1]);
    }
    Check(seen.SequenceEqual(new byte[] { 2, 3 }), "recovers after lost data");
}

void Mapping()
{
    var frame = new FrameInfo(450, 800, 1440, 2560, 0);
    foreach (int cw in new[] { 0, 90, 180, 270 })
    {
        // Paint a dot at a known phone position, draw rotated, find it on screen, and map it back.
        using var phone = new Bitmap(450, 800);
        using (var g = Graphics.FromImage(phone)) { g.Clear(Color.Black); g.FillRectangle(Brushes.White, 95, 595, 11, 11); }
        using var window = new Bitmap(1000, 700);
        var map = new ViewMap(frame, cw, new RectangleF(0, 0, 1000, 700));
        using (var g = Graphics.FromImage(window)) { g.Clear(Color.Black); map.Draw(g, phone); }
        long sx = 0, sy = 0, n = 0;
        for (int y = 0; y < 700; y++) for (int x = 0; x < 1000; x++) if (window.GetPixel(x, y).R > 128) { sx += x; sy += y; n++; }
        var back = n == 0 ? Point.Empty : map.ToPhone(new PointF(sx / (float)n + .5f, sy / (float)n + .5f));
        Check(Math.Abs(back.X - 100.5 * 3.2) < 6 && Math.Abs(back.Y - 600.5 * 3.2) < 6, $"click lands where it was drawn at {cw} degrees ({back.X},{back.Y})");
    }
}

void Drawing()
{
    // The fast renderer must agree with GDI+, which the click mapping was checked against above.
    var phone = new FakePhone();
    var frames = new FrameStore();
    using (var link = phone.Open()!)
    {
        link.Control(Request.Start);
        link.BeginRead();
        link.ReadDone.WaitOne(3000);
        var data = link.EndRead();
        Protocol.TryParse(data, out var i, out int stride, out int offset);
        frames.Update(data, i, stride, offset);
    }
    foreach (var mode in Enum.GetValues<StreamMode>())
        foreach (int cw in new[] { 0, 90, 180, 270 })
        {
            var size = cw % 180 == 0 ? new Size(608, 1080) : new Size(1080, 608);
            using Bitmap a = new(size.Width, size.Height), b = new(size.Width, size.Height);
            using (var g = Graphics.FromImage(a)) new FrameRenderer().Draw(g, frames, cw, size, mode);
            Bitmap? raw = null;
            long v = 0;
            frames.CopyTo(ref raw, ref v, out var info, mode);
            using (var g = Graphics.FromImage(b)) new ViewMap(info, cw, new RectangleF(PointF.Empty, size)).Draw(g, raw!, mode);
            long difference = 0;
            int points = 0;
            for (int y = 4; y < size.Height - 4; y += 7) for (int x = 4; x < size.Width - 4; x += 7) { var p = a.GetPixel(x, y); var q = b.GetPixel(x, y); difference += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B); points += 3; }
            Check(difference / (double)points < 3, $"{mode} drawing is right at {cw} degrees (average difference {difference / (double)points:F2} of 255)");
        }
}

void Session()
{
    var phone = new FakePhone { AutoAccept = false };
    using var s = new PhoneSession(phone);
    s.Start();
    Check(Until(() => s.Status.State == LinkState.WaitingForPhone && phone.State == 6), "asks the phone for permission");
    Thread.Sleep(3000); // longer than the repeat interval
    lock (phone.Requests) Check(phone.Prompts == 1 && phone.Requests.Count(r => r == Request.Ready) >= 2, "keeps waiting without asking twice");
    s.Reconnect();
    Check(Until(() => phone.Prompts == 2), "Connect asks again after a No");
    phone.Accept();
    Check(Until(() => s.Status.State == LinkState.Live), "goes live once accepted");
    long v = s.Frames.Version;
    Thread.Sleep(1000);
    Check(s.Frames.Version - v > 15, $"frames keep coming ({s.Frames.Version - v}/s simulated)");

    s.TouchDown(100, 200);
    for (int i = 0; i < 20; i++) { s.TouchMove(100 + i, 200); Thread.Sleep(2); }
    Thread.Sleep(1500); // hold still: must be repeated, or the phone lets go after a second
    s.TouchUp(130, 210);
    s.Press(PhoneButton.Start, true);
    s.Press(PhoneButton.Start, false);
    Until(() => phone.Inputs.Count > 0 && phone.Inputs[^1].Message[0x18] == 1 && phone.Inputs[^1].Message[0x20] == 0);
    var inputs = phone.Inputs.ToArray();
    var touches = inputs.Where(i => i.Message[0x18] == 0).ToArray();
    Check(U32(touches[0].Message, 0x24) == 2 && U32(touches[0].Message, 0x28) == 0 && U16(touches[0].Message, 0x2C) == 100, "touch starts");
    Check(touches.Zip(touches.Skip(1)).Max(p => p.Second.Time - p.First.Time) < 800, "held finger is kept alive");
    Check(U32(touches[^1].Message, 0x24) == 0 && U32(touches[^1].Message, 0x28) == 2 && U16(touches[^1].Message, 0x2C) == 130, "touch ends at the final position");
    Check(inputs[^2].Message[0x20] == 1 && inputs[^2].Message[0x1C] == 1, "Start button is pressed and released");

    phone.StopOnPhone();
    Check(Until(() => s.Status.State == LinkState.Stopped), "notices when the phone stops");
    Thread.Sleep(1500);
    Check(phone.Prompts == 2, "doesn't nag after the phone stopped");
    phone.AutoAccept = true;
    s.Reconnect();
    Check(Until(() => s.Status.State == LinkState.Live), "reconnects on request");
    phone.Plugged = false;
    Check(Until(() => s.Status.State == LinkState.NoPhone), "notices unplugging");
    phone.Plugged = true;
    Check(Until(() => s.Status.State == LinkState.Live), "comes back when plugged in again");
    s.Dispose();
    Check(phone.State == 5, "tells the phone to stop on exit");
}

void PicturePosition()
{
    // The picture must not be shifted or skewed, whatever the header size. Compares against what the phone drew.
    foreach (int header in new[] { 512, 1024 })
    {
        var phone = new FakePhone { HeaderSize = header, Corners = true };
        using var s = new PhoneSession(phone);
        s.Start();
        Until(() => s.Status.State == LinkState.Live);
        Bitmap? b = null;
        long v = 0;
        s.Frames.CopyTo(ref b, ref v, out _);
        Check(b!.GetPixel(0, 0).R > 240 && b.GetPixel(449, 0).G > 240 && b.GetPixel(0, 799).B > 240 && b.GetPixel(449, 799) is { R: > 240, G: > 240, B: > 240 } && b.GetPixel(225, 400).R == 0,
            $"picture isn't shifted with a {header}-byte header");
    }
}

void PhoneList()
{
    Check(Lumia.All.Select(p => p.Model).Distinct().Count() == Lumia.All.Count, $"{Lumia.All.Count} phones, none listed twice");
    foreach (var (name, model) in new[] { ("Lumia 950 (RM-1104)", "950"), ("Lumia 950 XL Dual SIM (RM-1116)", "950 XL"), ("Microsoft Lumia 640 XL LTE", "640 XL"), ("Lumia 640 LTE", "640"), ("NOKIA Lumia 1020", "1020"), ("Nokia Lumia Icon", "929"), ("Lumia 9500", null), ("Windows phone", null) })
        Check(Lumia.Find(name)?.Model == model, $"\"{name}\" is recognised as {model ?? "nothing"}");
}

// One phone of every screen size, on USB 2 and USB 3, through the whole path: USB, picture, clicks, video.
void EveryResolution()
{
    var sizes = Lumia.All.GroupBy(p => p.Screen).Select(g => g.First()).ToArray();
    Check(sizes.Length == 7, $"{sizes.Length} different screen sizes");
    Parallel.ForEach(sizes.SelectMany(p => new[] { (p, 512), (p, 1024) }), new ParallelOptions { MaxDegreeOfParallelism = 4 }, x =>
    {
        var (model, header) = x;
        string name = $"{model.Screen.Width}x{model.Screen.Height} (Lumia {model.Model}), {header}-byte header";
        var phone = new FakePhone(model) { HeaderSize = header, Corners = true };
        using var s = new PhoneSession(phone);
        s.Start();
        Until(() => s.Status.State == LinkState.Live);
        Bitmap? b = null;
        long v = 0;
        s.Frames.CopyTo(ref b, ref v, out var info);
        int r = phone.W - 1, d = phone.H - 1;
        Check(b != null && b.Size == model.UsbPicture && b.GetPixel(0, 0).R > 240 && b.GetPixel(r, 0).G > 240 && b.GetPixel(0, d).B > 240 && b.GetPixel(r, d).R > 240 && b.GetPixel(r / 2, d / 2).R == 0, $"{name}: picture {info.Width}x{info.Height} is in place");
        Check(Math.Abs(info.Width * model.Screen.Height / (double)(info.Height * model.Screen.Width) - 1) < 0.01, $"{name}: not stretched");

        // Click the middle of the bottom right quarter in a window with a different shape, in every rotation.
        foreach (int cw in new[] { 0, 90, 180, 270 })
        {
            var map = new ViewMap(info, cw, new RectangleF(0, 0, 1000, 700));
            var corner = cw switch { 0 => new PointF(.75f, .75f), 90 => new(.25f, .75f), 180 => new(.25f, .25f), _ => new(.75f, .25f) };
            var p = map.ToPhone(new PointF(map.Bounds.X + map.Bounds.Width * corner.X, map.Bounds.Y + map.Bounds.Height * corner.Y));
            s.TouchDown(p.X, p.Y);
            s.TouchUp(p.X, p.Y);
            int want = 2 * (cw / 90 + 1);
            Until(() => phone.Inputs.Count >= want);
            var m = phone.Inputs[want - 1].Message;
            Check(Math.Abs(U16(m, 0x2C) - phone.ScreenW * .75) < 3 && Math.Abs(U16(m, 0x2E) - phone.ScreenH * .75) < 3, $"{name}: click arrives at the right spot at {cw} degrees");
        }
        if (header == 512) return;
        foreach (var mode in Enum.GetValues<StreamMode>())
        {
            string file = Path.Combine(temp, $"{model.Model}-{mode}.mp4");
            var recorder = new PhoneRecorder(Recorder.FindFfmpeg()!, s.Frames, () => 0, file, mode);
            Thread.Sleep(700);
            recorder.StopAsync().Wait();
            int scale = mode == StreamMode.Quality ? 2 : 1;
            string size = Run("ffprobe", "-v", "error", "-show_entries", "stream=width,height", "-of", "csv=p=0", file);
            Check(size == $"{phone.W * scale},{phone.H * scale}", $"{name}: {mode} video is {size}");
        }
    });
    foreach (var model in sizes.DistinctBy(p => p.UsbPicture).Where(p => p.UsbPicture.Width == 480)) // 450-pixel rows are padded, so they always come with sizes
        foreach (int header in new[] { 512, 1024 })
        {
            using var s = new PhoneSession(new FakePhone(model) { HeaderSize = header, NoSizes = true });
            s.Start();
            Until(() => s.Status.State == LinkState.Live);
            Check(new Size(s.Frames.Info.Width, s.Frames.Info.Height) == model.UsbPicture, $"{model.UsbPicture.Width}x{model.UsbPicture.Height} is recognised without sizes in a {header}-byte header");
        }
}

void QualityMode()
{
    // A gentle ramp, rounded to 16-bit colour like on the phone, next to a hard edge.
    const int w = 256, h = 64;
    var raw = new int[w * h];
    var smooth = new int[w * h];
    for (int i = 0; i < raw.Length; i++)
    {
        int v = i % w < 200 ? i % w / 4 : 248;
        raw[i] = unchecked((int)0xFF000000) | v / 8 * 8 << 16 | v / 4 * 4 << 8 | v / 8 * 8;
    }
    Enhancer.Smooth(raw, smooth, w, h);
    int Biggest(int[] p) => Enumerable.Range(32 * w + 1, 195).Max(i => Math.Abs((p[i] & 255) - (p[i - 1] & 255)));
    Check(Biggest(raw) == 8 && Biggest(smooth) <= 3, $"quality mode smooths colour steps ({Biggest(raw)} -> {Biggest(smooth)})");
    Check((smooth[32 * w + 199] & 255) < 60 && (smooth[32 * w + 200] & 255) == 248, "quality mode keeps edges sharp");

    var phone = new FakePhone();
    using var s = new PhoneSession(phone);
    s.Start();
    Until(() => s.Status.State == LinkState.Live);
    string file = Path.Combine(temp, "quality.mp4");
    var r = new PhoneRecorder(Recorder.FindFfmpeg()!, s.Frames, () => 0, file, StreamMode.Quality);
    Thread.Sleep(2500);
    r.StopAsync().Wait();
    var probe = Run("ffprobe", "-v", "error", "-show_entries", "stream=width,height,r_frame_rate,duration", "-of", "csv=p=0", file).Split(',');
    Check(probe is ["900", "1600", "30/1", _] && Math.Abs(double.Parse(probe[3], CultureInfo.InvariantCulture) - r.Elapsed.TotalSeconds) < 0.1, $"quality video is 900x1600 at 30 fps ({string.Join(",", probe)})");
}

void SplitReads()
{
    foreach (int chunk in new[] { 262144, 1000448 })
    {
        var phone = new FakePhone { ReadChunk = chunk };
        using var s = new PhoneSession(phone);
        s.Start();
        Check(Until(() => s.Status.State == LinkState.Live && s.Frames.Version > 5), $"live picture with {chunk}-byte USB reads");
    }
}

void PhoneRecording()
{
    var phone = new FakePhone { Solid = Color.FromArgb(255, 0, 0) };
    using var s = new PhoneSession(phone);
    s.Start();
    Until(() => s.Status.State == LinkState.Live);
    string file = Path.Combine(temp, "phone.mp4");
    var r = new PhoneRecorder(Recorder.FindFfmpeg()!, s.Frames, () => 0, file, StreamMode.Performance);
    var clock = Stopwatch.StartNew();
    Thread.Sleep(2000);
    phone.Orientation = 2;
    phone.Solid = Color.FromArgb(0, 0, 255);
    Thread.Sleep(2000);
    double real = clock.Elapsed.TotalSeconds;
    r.StopAsync().Wait();
    var probe = Run("ffprobe", "-v", "error", "-select_streams", "v", "-show_entries", "stream=codec_name,width,height,duration", "-of", "csv=p=0", file).Split(',');
    Check(probe is ["h264", "450", "800", _], $"phone video is 450x800 H.264 ({string.Join(",", probe)})");
    Check(Math.Abs(double.Parse(probe[^1], CultureInfo.InvariantCulture) - real) < 0.25, $"video length {probe[^1]} s matches real time {real:F2} s");
    var a = Pixel(file, "1", 225, 400);
    var b = Pixel(file, "3.5", 225, 400);
    var edge = Pixel(file, "3.5", 225, 40);
    Check(a.R > 235 && a.G < 20 && a.B < 20, $"colours are right before the turn ({a})");
    Check(b.B > 235 && b.R < 20 && edge.B < 20, $"landscape is fitted inside after the turn ({b}, edge {edge})");
}

Color Pixel(string video, string at, int x, int y)
{
    string png = Path.Combine(temp, Guid.NewGuid() + ".png");
    Run(Recorder.FindFfmpeg()!, "-v", "error", "-ss", at, "-i", video, "-frames:v", "1", png);
    using var bmp = new Bitmap(png);
    return bmp.GetPixel(x, y);
}

void WindowRecording()
{
    // Windows that don't repaint, the worst case for a capture that only reports changes.
    var handles = new IntPtr[2];
    var forms = new Form[2];
    var ui = new Thread(() =>
    {
        for (int i = 0; i < 2; i++)
        {
            forms[i] = new Form { Text = "LumiaView recording test", BackColor = Color.FromArgb(0, 200, 0), FormBorderStyle = FormBorderStyle.None, Size = new Size(401, 301), StartPosition = FormStartPosition.Manual, Location = new Point(40 + i * 420, 40), ShowInTaskbar = false, TopMost = true };
            forms[i].Show();
            handles[i] = forms[i].Handle;
        }
        Application.Run();
    });
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    Until(() => handles[1] != 0);
    Thread.Sleep(300);

    void Record(int seconds, bool change)
    {
        string name = $"still window, {seconds} s{(change ? ", one change" : "")}", file = Path.Combine(temp, $"window{seconds}.mp4");
        var r = new WindowRecorder(Recorder.FindFfmpeg()!, handles[change ? 1 : 0], file, seconds == 3 ? StreamMode.Quality : StreamMode.Performance);
        var clock = Stopwatch.StartNew();
        bool started = Until(() => r.Elapsed > TimeSpan.Zero);
        Check(started, $"{name}: capture starts (after {clock.ElapsedMilliseconds} ms)");
        if (!started) return;
        double changedAt = 0;
        while (r.Elapsed.TotalSeconds < seconds)
        {
            if (change && changedAt == 0 && r.Elapsed.TotalSeconds > 2) { forms[1].Invoke(() => { forms[1].BackColor = Color.FromArgb(0, 0, 200); forms[1].Refresh(); }); changedAt = r.Elapsed.TotalSeconds; }
            Thread.Sleep(5);
        }
        clock.Restart();
        r.StopAsync().Wait();
        Check(clock.ElapsedMilliseconds < 5000, $"{name}: stops promptly ({clock.ElapsedMilliseconds} ms)");
        double real = r.Elapsed.TotalSeconds;
        var probe = Run("ffprobe", "-v", "error", "-show_entries", "stream=width,height,duration", "-of", "csv=p=0", file).Split(',');
        Check(probe is ["400", "300", _] && Math.Abs(double.Parse(probe[2], CultureInfo.InvariantCulture) - real) < 0.1, $"{name}: length {string.Join(",", probe)} matches {real:F2} s");
        var c = Pixel(file, "0.5", 200, 150);
        Check(c.G is > 190 and < 210 && c.R < 12 && c.B < 12, $"{name}: colours ({c})");
        if (!change) return;
        string At(double t) => t.ToString("F2", CultureInfo.InvariantCulture);
        var before = Pixel(file, At(changedAt - 0.15), 200, 150);
        var after = Pixel(file, At(changedAt + 0.25), 200, 150);
        Check(before.G > 150 && after.B > 150 && after.G < 50, $"{name}: the change is at the right time ({before} / {after})");
    }

    Task.WaitAll(Task.Run(() => Record(3, false)), Task.Run(() => Record(4, true)), Task.Run(() => Record(8, false)));

    string cut = Path.Combine(temp, "closed.mp4");
    var last = new WindowRecorder(Recorder.FindFfmpeg()!, handles[1], cut, StreamMode.Performance);
    Until(() => last.Elapsed.TotalSeconds > 1);
    forms[1].Invoke(forms[1].Close);
    Check(Until(() => last.Ended), "notices that the recorded window was closed");
    last.StopAsync().Wait();
    Check(Run("ffprobe", "-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", cut) == "h264", "the video survives closing the window");
    forms[0].Invoke(() => { forms[0].Close(); Application.ExitThread(); });
    ui.Join();
}

void SoundTiming()
{
    const long ms = 10_000;
    short[] Track(int lengthMs, params (double AtMs, int Ms, short Level)[] packets)
    {
        var output = new MemoryStream();
        var track = new SoundTrack(new ScriptedSound(packets.Select(p => (1000 * ms + (long)(p.AtMs * ms), p.Ms * 48, p.Level))), output, 1000 * ms);
        track.Advance(() => TimeSpan.FromMilliseconds(lengthMs), true);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(output.ToArray()).ToArray();
    }
    int First(short[] t, short level) => Array.IndexOf(t, level) / 2;
    int Count(short[] t, short level) => t.Count(x => x == level) / 2;

    var plain = Track(1000, (-50, 100, 1), (500, 100, 2));
    Check(plain.Length == 96000 && First(plain, 1) == 0 && Count(plain, 1) == 50 * 48 && First(plain, 2) == 500 * 48 && Count(plain, 2) == 100 * 48, "sound: early start is trimmed and gaps become silence");
    var drift = Track(1000, Enumerable.Range(0, 100).Select(i => (i * 10.01, 10, (short)5)).ToArray());
    Check(drift.Length == 96000 && drift.Take(95900).All(x => x == 5), "sound: small clock differences cause no gaps");
    var jump = Track(1000, (0, 100, 1), (180, 100, 2));
    Check(First(jump, 2) == 180 * 48, "sound: a real gap is kept");
    var overlap = Track(1000, (0, 200, 1), (100, 200, 2));
    Check(Count(overlap, 1) == 200 * 48 && Count(overlap, 2) == 100 * 48 && overlap.Length == 96000, "sound: overlapping packets aren't played twice");
    var late = Track(300, (200, 200, 1), (450, 100, 2));
    Check(late.Length == 28800 && Count(late, 1) == 100 * 48 && Count(late, 2) == 0, "sound: ends exactly with the video");
    var stopped = new MemoryStream();
    new SoundTrack(new ScriptedSound([(0, 48000, 1)]), stopped, 0).Advance(() => TimeSpan.FromMilliseconds(300), false);
    Check(stopped.Length <= 331 * 192, "sound: what arrives after stopping isn't written");
    Check(Track(200).Length == 19200, "sound: silence when nothing plays");
    Check(SoundSource.FriendlyName("Microphone (Lumia 950 A2DP SNK)") == "Lumia 950 only (Bluetooth)" && SoundSource.FriendlyName("Line In (Realtek(R) Audio)") == "Line In (Realtek(R) Audio)", "sound: inputs have readable names");
}

// The picture turns white and a tone starts at the same moment; both must also be at the same moment in the video.
void SoundInVideo()
{
    Parallel.ForEach(Enum.GetValues<StreamMode>(), mode =>
    {
        var phone = new FakePhone { Solid = Color.Black };
        using var s = new PhoneSession(phone);
        s.Start();
        Until(() => s.Status.State == LinkState.Live);
        string file = Path.Combine(temp, $"sound-{mode}.mp4");
        var sound = new LiveSound();
        var r = new PhoneRecorder(Recorder.FindFfmpeg()!, s.Frames, () => 0, file, mode, () => sound);
        Until(() => r.Elapsed.TotalSeconds > 1.5);
        phone.Solid = Color.White;
        sound.On = true;
        double at = r.Elapsed.TotalSeconds;
        Until(() => r.Elapsed.TotalSeconds > 3);
        r.StopAsync().Wait();
        var (picture, tone, length) = SoundProbe.Onsets(file);
        Check(Math.Abs(tone - at) < 0.04 && Math.Abs(picture - at) < 0.1, $"{mode} video with sound: change at {at:F2} s, tone at {tone:F2} s, picture at {picture:F2} s");
        Check(Math.Abs(length - r.Elapsed.TotalSeconds) < 0.05 && r.SoundHeard && sound.Disposed, $"{mode} video with sound: sound is {length:F2} s of {r.Elapsed.TotalSeconds:F2} s");
    });

    string whole = Path.Combine(temp, "sound-whole.mp4");
    using (var phone = new PhoneSession(new FakePhone()))
    {
        phone.Start();
        Until(() => phone.Status.State == LinkState.Live);
        var r = new PhoneRecorder(Recorder.FindFfmpeg()!, phone.Frames, () => 0, whole, StreamMode.Performance, () => new LiveSound { On = true });
        Until(() => r.Elapsed.TotalSeconds > 1);
        r.StopAsync().Wait();
    }
    var begins = SoundProbe.Onsets(whole).Tone;
    Check(begins is >= 0 and < 0.03, $"sound that is already playing is there from the start (after {begins * 1000:F0} ms)");

    var empty = new PhoneRecorder(Recorder.FindFfmpeg()!, MakeStore(), () => 0, Path.Combine(temp, "never.mp4"), StreamMode.Performance, () => new LiveSound());
    var stop = empty.StopAsync();
    try { Check(stop.Wait(8000), "stopping at once with sound doesn't hang"); } catch (AggregateException) { Check(true, "stopping at once with sound doesn't hang"); }

    using var real = SoundSource.Pc.Open();
    byte[] buffer = [];
    Until(() => real.Read(ref buffer, out _) > 0, 300);
    Check(true, $"Windows sound opens; {SoundSource.Inputs().Count} inputs found");
}

FrameStore MakeStore()
{
    var raw = MakeFrame(450, 800, 16, 28, 0);
    Protocol.TryParse(raw, out var info, out int stride, out int offset);
    var store = new FrameStore();
    store.Update(raw, info, stride, offset);
    return store;
}

void RealUsb()
{
    var finder = new UsbPhoneFinder();
    using var link = finder.IsPresent() ? null : finder.Open();
    Check(link == null, "scans real USB devices without a phone");
    Check(UsbPhoneFinder.Report().Contains("Projection interface found"), "USB report works");
}

// The simulated phones keep the shared worker threads busy.
ThreadPool.SetMinThreads(64, 64);
RunTogether(InputFormat, Framing, Mapping, Drawing, Session, PicturePosition, PhoneList, EveryResolution, QualityMode, SplitReads, PhoneRecording, WindowRecording, SoundTiming, RealUsb);
RunTogether(SoundInVideo); // measures milliseconds, so not next to ten simulated phones

void RunTogether(params Action[] tests)
{
    var groups = tests
        .Where(t => args is not ["--only", .. var wanted] || wanted.Any(w => t.Method.Name.Contains($"g__{w}|")))
        .Select(t => (Name: t.Method.Name.Split("g__")[^1].Split('|')[0], Task: Task.Factory.StartNew(() =>
        {
            try { t(); } catch (Exception e) { Check(false, $"{t.Method.Name}: {e.GetBaseException()}"); }
        }, TaskCreationOptions.LongRunning))).ToArray();
    Task.WaitAll(groups.Select(g => g.Task).ToArray(), 40000);
    foreach (var g in groups.Where(g => !g.Task.IsCompleted)) Check(false, $"{g.Name} is stuck");
}
Console.WriteLine($"{results.Count - failures} passed, {failures} failed");
if (failures == 0) Directory.Delete(temp, true);
Environment.Exit(failures == 0 ? 0 : 1);
return 0;
