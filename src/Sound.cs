using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LumiaView;

/// <summary>Delivers sound as 16-bit stereo at 48 kHz.</summary>
internal interface ISoundReader : IDisposable
{
    /// <summary>
    /// Copies the next packet and returns its length in bytes, or 0 if there is none yet. <paramref name="time"/> says
    /// when its first sample was heard, on the <see cref="SoundTrack.Now"/> clock.
    /// </summary>
    int Read(ref byte[] buffer, out long time);
}

/// <summary>Something recordings can take their sound from.</summary>
/// <param name="Id">Windows' name for the device; null follows the PC's default output.</param>
/// <param name="Playback">True to record what the device plays, false to record an input.</param>
internal sealed record SoundSource(string Name, string? Id, bool Playback)
{
    public static readonly SoundSource Pc = new("PC sound", null, true);

    public ISoundReader Open() => new WindowsSoundReader(this);

    /// <summary>Everything connected that can be recorded: microphones, line inputs and Bluetooth phones.</summary>
    public static List<SoundSource> Inputs() => CoreAudio.Devices(CoreAudio.Input).ConvertAll(d => new SoundSource(FriendlyName(d.Name), d.Id, false));

    /// <summary>Windows calls a phone that plays through this PC "Microphone (Lumia 950 A2DP SNK)".</summary>
    internal static string FriendlyName(string name)
    {
        int end = name.IndexOf(" A2DP SNK", StringComparison.Ordinal);
        return end < 0 ? name : $"{name[(name.IndexOf('(') + 1)..end]} only (Bluetooth)";
    }
}

/// <summary>Turns timed packets into one unbroken track that keeps step with the video.</summary>
/// <remarks>Windows delivers nothing while nothing plays, so gaps are filled with silence.</remarks>
internal sealed class SoundTrack(ISoundReader reader, Stream output, long start)
{
    public const int Rate = 48000, FrameBytes = 4;
    private const int Late = Rate / 5;    // how long to wait for a late packet before writing silence
    private const int Slack = Rate / 33;  // a sound card's clock may drift this far (30 ms) before it is corrected
    private const int Audible = 32;       // quieter than -60 dB is just noise
    private static readonly byte[] Silence = new byte[Rate / 10 * FrameBytes];

    private byte[] _packet = [];
    private long _written; // in samples per channel
    private bool _flowing;

    /// <summary>True once anything but silence was recorded.</summary>
    public bool Heard { get; private set; }

    /// <summary>The time in units of 100 ns, on the clock that Windows stamps sound with.</summary>
    public static long Now => (long)(Stopwatch.GetTimestamp() * (1e7 / Stopwatch.Frequency));

    /// <summary>Writes what has arrived.</summary>
    /// <param name="elapsed">Length of the video so far. Asked for every packet, because recording can stop at any moment.</param>
    /// <param name="last">True to end the track at exactly that length.</param>
    public void Advance(Func<TimeSpan> elapsed, bool last)
    {
        long Length() => (long)(elapsed().TotalSeconds * Rate);
        while (reader.Read(ref _packet, out long time) is > 0 and var bytes)
        {
            long samples = bytes / FrameBytes;
            long gap = (long)Math.Round((time - start) * (Rate / 1e7)) - _written;
            if (_flowing && Math.Abs(gap) <= Slack) gap = 0;
            long limit = Length() + (last ? 0 : Slack);
            if (gap > 0) WriteSilence(Math.Min(gap, limit - _written));
            long skip = Math.Max(0, -gap);
            long end = Math.Min(samples, skip + limit - _written);
            if (end <= skip) continue;
            var sound = _packet.AsSpan((int)skip * FrameBytes, (int)(end - skip) * FrameBytes);
            if (!Heard) foreach (short s in MemoryMarshal.Cast<byte, short>(sound)) if (s is > Audible or < -Audible) { Heard = true; break; }
            output.Write(sound);
            _written += end - skip;
            _flowing = true;
        }
        long missing = Length() - _written - (last ? 0 : Late);
        if (missing > 0) WriteSilence(missing);
    }

    private void WriteSilence(long samples)
    {
        if (samples <= 0) return;
        _written += samples;
        _flowing = false;
        for (long left = samples * FrameBytes; left > 0; left -= Silence.Length) output.Write(Silence, 0, (int)Math.Min(left, Silence.Length));
    }
}

/// <summary>Reads a Windows sound device. If the device goes away it waits for it, or follows the new default output.</summary>
internal sealed class WindowsSoundReader(SoundSource source) : ISoundReader
{
    private CoreAudio.IAudioClient? _client;
    private CoreAudio.IAudioCaptureClient? _capture;
    private string? _id;
    private long _nextCheck;

    public int Read(ref byte[] buffer, out long time)
    {
        time = 0;
        try
        {
            if (Environment.TickCount64 >= _nextCheck)
            {
                _nextCheck = Environment.TickCount64 + 500;
                if (_capture == null || (source.Id == null && CoreAudio.DefaultOutput() != _id)) Open();
            }
            if (_capture == null || _capture.GetNextPacketSize() == 0) return 0;
            _capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out ulong stamp);
            int bytes = (int)frames * SoundTrack.FrameBytes;
            if (buffer.Length < bytes) buffer = new byte[bytes];
            if ((flags & 2) != 0) Array.Clear(buffer, 0, bytes); // marked silent; the data is not valid
            else Marshal.Copy(data, buffer, 0, bytes);
            _capture.ReleaseBuffer(frames);
            time = (flags & 4) != 0 ? SoundTrack.Now - frames * 10_000_000L / SoundTrack.Rate : (long)stamp; // 4: bad time stamp
            return bytes;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException or UnauthorizedAccessException or FileNotFoundException)
        {
            Close(); // unplugged, switched off or in exclusive use; tried again at the next check
            return 0;
        }
    }

    private void Open()
    {
        Close();
        _id = source.Id ?? CoreAudio.DefaultOutput();
        if (_id == null) return;
        _client = CoreAudio.OpenClient(_id);
        _capture = CoreAudio.StartCapture(_client, source.Playback);
    }

    private void Close()
    {
        if (_capture != null) Marshal.ReleaseComObject(_capture);
        if (_client != null) Marshal.ReleaseComObject(_client);
        _capture = null;
        _client = null;
    }

    public void Dispose() => Close();
}

/// <summary>The parts of Windows' sound interface that are needed here.</summary>
internal static class CoreAudio
{
    public const int Output = 0, Input = 1;
    private const int NotFound = unchecked((int)0x80070490);

    public static List<(string Id, string Name)> Devices(int flow)
    {
        var list = new List<(string, string)>();
        Enumerator().EnumAudioEndpoints(flow, 1 /* active */, out var devices);
        for (int i = 0; i < devices.GetCount(); i++)
        {
            devices.Item(i, out var device);
            list.Add((device.GetId(), Name(device)));
        }
        return list;
    }

    /// <summary>Null if the PC has no sound output.</summary>
    public static string? DefaultOutput()
    {
        int result = Enumerator().GetDefaultAudioEndpoint(Output, 0, out var device);
        if (result == NotFound) return null;
        Marshal.ThrowExceptionForHR(result);
        return device!.GetId();
    }

    public static IAudioClient OpenClient(string id)
    {
        Enumerator().GetDevice(id, out var device);
        device.Activate(typeof(IAudioClient).GUID, 23 /* any server */, 0, out var client);
        return (IAudioClient)client;
    }

    public static IAudioCaptureClient StartCapture(IAudioClient client, bool playback)
    {
        const uint loopback = 0x20000, convert = 0x80000000, goodConversion = 0x08000000;
        // A second of buffer, so that a busy PC doesn't lose sound.
        client.Initialize(0 /* shared */, convert | goodConversion | (playback ? loopback : 0), 10_000_000, 0, WaveFormat.Stereo16, 0);
        client.GetService(typeof(IAudioCaptureClient).GUID, out var capture);
        client.Start();
        return (IAudioCaptureClient)capture;
    }

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    private static string Name(IMMDevice device)
    {
        device.OpenPropertyStore(0 /* read */, out var store);
        store.GetValue(new PropertyKey { Set = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 /* friendly name */ }, out var value);
        try { return value.Type == 31 /* string */ ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
        finally { PropVariantClear(ref value); }
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey { public Guid Set; public int Id; }

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    public struct PropVariant { public ushort Type, A, B, C; public IntPtr Pointer; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WaveFormat
    {
        public ushort Tag, Channels;
        public int Rate, BytesPerSecond;
        public ushort FrameBytes, Bits, ExtraBytes;

        public static readonly WaveFormat Stereo16 = new()
        {
            Tag = 1, Channels = 2, Rate = SoundTrack.Rate, BytesPerSecond = SoundTrack.Rate * SoundTrack.FrameBytes, FrameBytes = SoundTrack.FrameBytes, Bits = 16,
        };
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceCollection
    {
        int GetCount();
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        void Activate(in Guid type, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object value);
        void OpenPropertyStore(int access, out IPropertyStore store);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetId();
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        int GetCount();
        void GetAt(int index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioClient
    {
        void Initialize(int shareMode, uint flags, long buffer, long period, in WaveFormat format, IntPtr session);
        int GetBufferSize();
        long GetStreamLatency();
        int GetCurrentPadding();
        [PreserveSig] int IsFormatSupported(int shareMode, in WaveFormat format, IntPtr closest);
        IntPtr GetMixFormat();
        void GetDevicePeriod(out long normal, out long minimum);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(in Guid type, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong time);
        void ReleaseBuffer(uint frames);
        uint GetNextPacketSize();
    }
}
