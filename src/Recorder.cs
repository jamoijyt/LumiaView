using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LumiaView;

/// <summary>Writes an MP4 at a constant frame rate by piping raw pictures to ffmpeg.</summary>
/// <remarks>
/// Both sources only deliver a picture when something changes, so the last one is repeated to keep real time.
/// </remarks>
internal abstract class Recorder
{
    protected int Fps { get; }
    private readonly StreamMode _mode;
    private readonly StringBuilder _log = new();
    private readonly Stopwatch _clock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Process _encoder = null!;
    private Thread _thread = null!;

    public string FilePath { get; }
    /// <summary>Recorded time. Starts with the first picture.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;
    /// <summary>True once recording can't go on, e.g. because the disk is full or the window was closed.</summary>
    public virtual bool Ended => !_stop.IsSet && _encoder.HasExited;

    protected Recorder(string filePath, StreamMode mode)
    {
        FilePath = filePath;
        _mode = mode;
        Fps = mode == StreamMode.Quality ? 30 : 60;
    }

    protected void Start(string ffmpeg, Size size, string pixelFormat, int frameBytes, string filter)
    {
        _encoder = Launch(ffmpeg,
        [
            "-y", "-f", "rawvideo", "-pix_fmt", pixelFormat, "-s", $"{size.Width}x{size.Height}", "-r", $"{Fps}", "-i", "-",
            "-vf", filter, "-c:v", "libx264", "-preset", _mode == StreamMode.Quality ? "medium" : "veryfast", "-crf", _mode == StreamMode.Quality ? "14" : "18", "-pix_fmt", "yuv420p",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
            "-movflags", "+faststart", FilePath,
        ], input: true);
        _thread = new Thread(() => Run(new byte[frameBytes])) { IsBackground = true, Name = "Recorder" };
        _thread.Start();
    }

    protected Process Launch(string ffmpeg, IEnumerable<string> arguments, bool input)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardInput = true, RedirectStandardOutput = !input,
        };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostats" }.Concat(arguments)) start.ArgumentList.Add(a);
        var process = Process.Start(start) ?? throw new IOException("ffmpeg didn't start.");
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_log) _log.AppendLine(e.Data); };
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Puts the newest picture into <paramref name="picture"/>. False if nothing changed since the last call.</summary>
    protected abstract bool Update(byte[] picture);

    /// <summary>Called on the recorder thread after the last picture.</summary>
    protected virtual void Finished() { }

    /// <summary>Finishes the file. Throws IOException with ffmpeg's message if it failed.</summary>
    public async Task StopAsync()
    {
        _clock.Stop();
        _stop.Set();
        await Task.Run(() =>
        {
            _thread.Join();
            if (!_encoder.WaitForExit(60000)) { _encoder.Kill(); throw new IOException("ffmpeg didn't finish the file."); }
            _encoder.WaitForExit(); // also drains stderr
        });
        int code = _encoder.ExitCode;
        _encoder.Dispose();
        lock (_log) if (code != 0) throw new IOException(_log.Length > 0 ? _log.ToString().Trim() : $"ffmpeg failed ({code}).");
    }

    private void Run(byte[] picture)
    {
        long written = 0;
        bool started = false;
        try
        {
            using var pipe = _encoder.StandardInput.BaseStream; // closing it tells ffmpeg to finish
            while (true)
            {
                bool stopping = _stop.IsSet;
                if (!started && Update(picture))
                {
                    started = true;
                    if (!stopping) _clock.Start();
                }
                if (started)
                {
                    long due = Math.Max(1, (long)(_clock.Elapsed.TotalSeconds * Fps));
                    if (written < due) Update(picture);
                    for (; written < due; written++) pipe.Write(picture);
                }
                if (stopping) return;
                _stop.Wait(4);
            }
        }
        catch (IOException) { } // ffmpeg quit; StopAsync reports why
        finally { Finished(); }
    }

    /// <summary>Looks next to the app, then on PATH.</summary>
    public static string? FindFfmpeg() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Prepend(AppContext.BaseDirectory)
        .Select(d => Path.Combine(d.Trim('"', ' '), "ffmpeg.exe"))
        .FirstOrDefault(File.Exists);
}

/// <summary>Records the phone's screen.</summary>
internal sealed class PhoneRecorder : Recorder
{
    private readonly FrameStore _frames;
    private readonly Func<int> _extraRotation;
    private readonly StreamMode _mode;
    private readonly Bitmap _canvas;
    private Bitmap? _frame;
    private long _version;
    private int _drawn;

    /// <param name="extraRotation">Rotation chosen by the user, on top of the phone's own orientation.</param>
    /// <param name="mode">Quality records at twice the size, so careful scaling isn't left to the video player.</param>
    public PhoneRecorder(string ffmpeg, FrameStore frames, Func<int> extraRotation, string path, StreamMode mode) : base(path, mode)
    {
        _mode = mode;
        _frames = frames;
        _extraRotation = extraRotation;
        // The first frame's shape fixes the video size; if the phone turns later, the picture is fitted inside.
        var info = frames.Info;
        var s = ViewMap.RotatedSize(info, info.UprightRotation + extraRotation());
        if (mode == StreamMode.Quality) s *= 2;
        var size = new Size(s.Width & ~1, s.Height & ~1); // H.264 needs even sizes
        _canvas = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        Start(ffmpeg, size, "bgr0", size.Width * size.Height * 4, "scale=out_color_matrix=bt709:out_range=tv");
    }

    protected override bool Update(byte[] picture)
    {
        bool fresh = _frames.CopyTo(ref _frame, ref _version, out var info, _mode);
        int cw = info.UprightRotation + _extraRotation();
        if (_frame == null || (!fresh && cw == _drawn)) return false;
        _drawn = cw;
        var area = new Rectangle(Point.Empty, _canvas.Size);
        using (var g = Graphics.FromImage(_canvas))
        {
            g.Clear(Color.Black);
            new ViewMap(info, cw, area).Draw(g, _frame, _mode);
        }
        var bits = _canvas.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try { Marshal.Copy(bits.Scan0, picture, 0, picture.Length); }
        finally { _canvas.UnlockBits(bits); }
        return true;
    }

    protected override void Finished()
    {
        _frame?.Dispose();
        _canvas.Dispose();
    }
}

/// <summary>Records one window, used for the wireless display that shows Continuum.</summary>
/// <remarks>
/// A second ffmpeg only grabs the pictures. It can't write the file itself: while the window is still, its capture
/// blocks, which loses time and keeps it from stopping.
/// </remarks>
internal sealed class WindowRecorder : Recorder
{
    private readonly Process _grabber;
    private readonly object _lock = new();
    private byte[] _newest, _spare;
    private bool _fresh;
    private volatile bool _closed;

    public override bool Ended => _closed || base.Ended;

    public WindowRecorder(string ffmpeg, IntPtr window, string path, StreamMode mode) : base(path, mode)
    {
        if (DwmGetWindowAttribute(window, 9 /* visible bounds */, out var r, Marshal.SizeOf<Rect>()) != 0) throw new IOException("The window is gone.");
        var size = new Size((r.Right - r.Left) & ~1, (r.Bottom - r.Top) & ~1);
        if (size.Width < 16 || size.Height < 16) throw new IOException("The window is minimised. Restore it first.");
        int bytes = size.Width * size.Height * 3 / 2;
        _newest = new byte[bytes];
        _spare = new byte[bytes];
        _grabber = Launch(ffmpeg,
        [
            // One thread and no buffering: otherwise ffmpeg holds each picture back until the next one arrives.
            "-threads", "1", "-f", "lavfi", "-i", $"gfxcapture=hwnd={window}:max_framerate={Fps}:width={size.Width}:height={size.Height}:resize_mode=scale_aspect",
            "-vf", "hwdownload,format=bgra,scale=out_color_matrix=bt709:out_range=tv,format=nv12",
            "-filter_threads", "1", "-threads", "1", "-fps_mode", "passthrough", "-flush_packets", "1", "-f", "rawvideo", "-",
        ], input: false);
        new Thread(Grab) { IsBackground = true, Name = "Window grabber" }.Start();
        try { Start(ffmpeg, size, "nv12", bytes, "setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709"); }
        catch { Finished(); throw; }
    }

    private void Grab()
    {
        try
        {
            var pipe = _grabber.StandardOutput.BaseStream;
            while (true)
            {
                pipe.ReadExactly(_spare);
                lock (_lock) { (_newest, _spare) = (_spare, _newest); _fresh = true; }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        _closed = true;
    }

    protected override bool Update(byte[] picture)
    {
        lock (_lock)
        {
            if (!_fresh) return false;
            _newest.CopyTo(picture, 0);
            _fresh = false;
            return true;
        }
    }

    protected override void Finished()
    {
        try { _grabber.Kill(); } catch (InvalidOperationException) { } // already gone
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
}
