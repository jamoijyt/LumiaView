using System.Diagnostics;
using System.Runtime.InteropServices;
using LumiaView;

/// <summary>Packets with made-up times.</summary>
internal sealed class ScriptedSound(IEnumerable<(long Time, int Samples, short Level)> packets) : ISoundReader
{
    private readonly Queue<(long Time, int Samples, short Level)> _packets = new(packets);

    public int Read(ref byte[] buffer, out long time)
    {
        time = 0;
        if (!_packets.TryDequeue(out var p)) return 0;
        buffer = new byte[p.Samples * SoundTrack.FrameBytes];
        MemoryMarshal.Cast<byte, short>(buffer).Fill(p.Level);
        time = p.Time;
        return buffer.Length;
    }

    public void Dispose() { }
}

/// <summary>Like a Windows output: delivers nothing at all until something plays.</summary>
internal sealed class LiveSound : ISoundReader
{
    private long _next;
    public volatile bool On, Disposed;

    public int Read(ref byte[] buffer, out long time)
    {
        const int samples = 480;
        time = _next;
        if (!On) return 0;
        if (_next == 0) _next = time = SoundTrack.Now;
        if (SoundTrack.Now < _next + 100_000) return 0;
        buffer = new byte[samples * SoundTrack.FrameBytes];
        var s = MemoryMarshal.Cast<byte, short>(buffer);
        for (int i = 0; i < s.Length; i++) s[i] = (short)(i / 2 % 48 < 24 ? 8000 : -8000);
        _next += 100_000;
        return buffer.Length;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Records real Windows sound together with a simulated phone. Plays into a virtual device, so nobody hears it.</summary>
internal static class SoundProbe
{
    /// <summary>When the picture turns bright, when the tone starts and how long the sound is, in seconds.</summary>
    public static (double Picture, double Tone, double Length) Onsets(string file)
    {
        var picture = Decode(file, "-an", "-vf", "scale=1:1,fps=60", "-pix_fmt", "gray", "-f", "rawvideo", "-");
        var sound = MemoryMarshal.Cast<byte, short>(Decode(file, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "-")).ToArray();
        return (Array.FindIndex(picture, v => v > 128) / 60.0, Array.FindIndex(sound, v => Math.Abs((int)v) > 1500) / 48000.0, sound.Length / 48000.0);
    }

    private static byte[] Decode(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(Recorder.FindFfmpeg()!) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-i", file }.Concat(arguments)) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var output = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(output);
        p.WaitForExit();
        return output.ToArray();
    }

    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var d in CoreAudio.Devices(CoreAudio.Output)) Console.WriteLine($"output {d.Name}{(d.Id == CoreAudio.DefaultOutput() ? "  (default)" : "")}");
        foreach (var i in SoundSource.Inputs()) Console.WriteLine($"input  {i.Name}");
        try { foreach (var p in BluetoothSound.FindPhones().Result) Console.WriteLine($"phone  {p.Name}"); }
        catch (Exception e) { Console.WriteLine($"no Bluetooth phones: {e.GetBaseException().Message}"); }

        var (id, name) = CoreAudio.Devices(CoreAudio.Output).FirstOrDefault(d => d.Name.Contains("Steam Streaming Speakers"));
        if (id == null) { Console.WriteLine("No virtual output to test with."); return 0; }
        if (id == CoreAudio.DefaultOutput()) { Console.WriteLine("The virtual output is in use."); return 1; }

        var phone = new FakePhone { Solid = Color.Black };
        using var s = new PhoneSession(phone);
        s.Start();
        while (s.Status.State != LumiaView.LinkState.Live) Thread.Sleep(5);
        string file = Path.Combine(folder, "tone.mp4");
        var r = new PhoneRecorder(Recorder.FindFfmpeg()!, s.Frames, () => 0, file, StreamMode.Performance, new SoundSource(name, id, true).Open);
        while (r.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
        phone.Solid = Color.White;
        double at = r.Elapsed.TotalSeconds;
        using (var tone = new Tone(id)) tone.Play(8);
        while (r.Elapsed.TotalSeconds < 11.5) Thread.Sleep(5);
        r.StopAsync().Wait();
        var (picture, start, length) = Onsets(file);
        var all = MemoryMarshal.Cast<byte, short>(Decode(file, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "-")).ToArray();
        int first = Array.FindIndex(all, v => Math.Abs((int)v) > 1500), last = Array.FindLastIndex(all, v => Math.Abs((int)v) > 1500);
        int holes = 0;
        for (int i = first; i + 96 < last; i += 48) if (all.Skip(i).Take(96).All(v => Math.Abs((int)v) < 500)) holes++;
        Console.WriteLine($"asked at {at:F3} s, picture {picture:F3} s, tone {start:F3} s, tone lasts {(last - first) / 48000.0:F3} s of 8, holes {holes}, sound {length:F3} s, video {r.Elapsed.TotalSeconds:F3} s, heard {r.SoundHeard}");
        return 0;
    }

    /// <summary>Plays a 1 kHz tone on one output.</summary>
    private sealed class Tone : IDisposable
    {
        private readonly CoreAudio.IAudioClient _client;
        private readonly IAudioRenderClient _render;

        public Tone(string id)
        {
            _client = CoreAudio.OpenClient(id);
            _client.Initialize(0, 0x88000000, 2_000_000, 0, CoreAudio.WaveFormat.Stereo16, 0);
            _client.GetService(typeof(IAudioRenderClient).GUID, out var render);
            _render = (IAudioRenderClient)render;
        }

        public void Play(int seconds)
        {
            int size = _client.GetBufferSize(), done = 0, total = seconds * SoundTrack.Rate;
            bool started = false;
            while (done < total)
            {
                int n = Math.Min(size - _client.GetCurrentPadding(), total - done);
                if (n > 0)
                {
                    var wave = new short[n * 2];
                    for (int i = 0; i < wave.Length; i++) wave[i] = (short)(8000 * Math.Sin((done + i / 2) * Math.Tau / 48));
                    Marshal.Copy(wave, 0, _render.GetBuffer(n), wave.Length);
                    _render.ReleaseBuffer(n, 0);
                    done += n;
                }
                if (!started) { _client.Start(); started = true; }
                Thread.Sleep(10);
            }
            while (_client.GetCurrentPadding() > 0) Thread.Sleep(5);
            _client.Stop();
        }

        public void Dispose() => Marshal.ReleaseComObject(_client);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        IntPtr GetBuffer(int frames);
        void ReleaseBuffer(int frames, int flags);
    }
}
