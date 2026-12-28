using System.Diagnostics;

namespace LumiaView;

/// <summary>The USB connection to a phone. Implemented by WinUSB and by the simulated phone.</summary>
internal interface IPhoneLink : IDisposable
{
    string Name { get; }
    bool Control(byte request);
    /// <summary>Signalled when the oldest queued read has finished. Changes with every EndRead.</summary>
    WaitHandle ReadDone { get; }
    /// <summary>Queues reads, so that the phone never has to wait for the PC between frames.</summary>
    void BeginRead();
    /// <summary>Data of the oldest read, valid until the next BeginRead. Throws IOException if the phone went away.</summary>
    ReadOnlySpan<byte> EndRead();
    bool Write(byte[] message);
}

internal interface IPhoneFinder
{
    bool IsPresent();
    /// <summary>Null when no phone is connected. Throws IOException when one is there but can't be opened.</summary>
    IPhoneLink? Open();
    /// <summary>Extra advice when no phone can be opened, or an empty string.</summary>
    string Hint();
}

internal enum LinkState { NoPhone, WaitingForPhone, Live, Stopped, Error }

internal readonly record struct Status(LinkState State, string Phone = "", string Detail = "");

/// <summary>Runs the projection protocol on its own thread: find phone, ask permission, pull frames, push input.</summary>
internal sealed class PhoneSession : IDisposable
{
    private const int ReadyTimeout = 2500;  // the official viewer repeats Ready after 2.5 s without a frame
    private const int HoldInterval = 300;   // the phone drops a held finger after 1 s of silence

    private readonly IPhoneFinder _finder;
    private readonly Thread _thread;
    private readonly ManualResetEvent _quit = new(false);
    private readonly AutoResetEvent _connect = new(false);
    private readonly AutoResetEvent _inputReady = new(false);
    private readonly object _inputLock = new();
    private readonly LinkedList<(byte[] Message, bool IsMove)> _input = new();
    private byte[]? _held;
    private bool _down;
    private long _lastInput;
    private int _reads, _framesSeen, _bestSecond;
    private readonly Queue<double> _arrivals = new();
    private readonly int[] _gaps = new int[7];
    private double _lastArrival;
    private volatile string _lastRead = "none";
    private volatile bool _live;

    public FrameStore Frames { get; } = new();
    public Status Status { get; private set; } = new(LinkState.NoPhone);
    public event Action? StatusChanged;
    public event Action? FrameArrived;

    public PhoneSession(IPhoneFinder finder)
    {
        _finder = finder;
        _thread = new Thread(Run) { IsBackground = true, Name = "Phone USB", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    /// <summary>Asks the phone again, after the user declined or stopped projecting.</summary>
    public void Reconnect() => _connect.Set();

    public void Dispose()
    {
        _quit.Set();
        if (_thread.IsAlive) _thread.Join(8000);
    }

    // ---- input, called from the window ----

    public void TouchDown(int x, int y) => Touch(ContactState.Down, x, y, begin: true);
    public void TouchMove(int x, int y) => Touch(ContactState.Down, x, y, begin: false);
    public void TouchUp(int x, int y) => Touch(ContactState.Up, x, y, begin: false);

    public void Press(PhoneButton button, bool pressed)
    {
        if (_live) Enqueue(Protocol.Button(button, pressed), false);
    }

    private void Touch(ContactState now, int x, int y, bool begin)
    {
        lock (_inputLock)
        {
            if (!_live || _down == begin) return;
            var before = begin ? ContactState.Up : ContactState.Down;
            _down = now == ContactState.Down;
            _held = _down ? Protocol.Touch(1, ContactState.Down, ContactState.Down, x, y) : null;
            Enqueue(Protocol.Touch(1, now, before, x, y), isMove: !begin && _down);
        }
    }

    private void Enqueue(byte[] message, bool isMove)
    {
        lock (_inputLock)
        {
            if (isMove && _input.Last?.Value.IsMove == true) _input.RemoveLast(); // only the newest position matters
            _input.AddLast((message, isMove));
        }
        _inputReady.Set();
    }

    // ---- USB thread ----

    private void Run()
    {
        bool retried = false;
        while (!_quit.WaitOne(0))
        {
            Status end;
            try
            {
                using var link = _finder.Open();
                if (link == null)
                {
                    Report(new(LinkState.NoPhone, Detail: _finder.Hint()));
                    _quit.WaitOne(700);
                    continue;
                }
                end = Project(link);
                // The first read sometimes fails right after connecting; that deserves one more try.
                if (_live) retried = false;
                else if (end.Detail.Length > 0 && !retried)
                {
                    retried = true;
                    _quit.WaitOne(500);
                    continue;
                }
            }
            catch (Exception e)
            {
                end = new(LinkState.Error, Status.Phone, e.Message);
            }
            finally
            {
                SetLive(false);
            }

            // Never re-ask by ourselves while the phone stays plugged in: that would keep popping up its dialog.
            while (!_quit.WaitOne(0) && _finder.IsPresent())
            {
                Report(end);
                if (WaitHandle.WaitAny([_quit, _connect], 700) != WaitHandle.WaitTimeout) break;
            }
        }
    }

    private Status Project(IPhoneLink link)
    {
        _connect.Reset();
        Report(new(LinkState.WaitingForPhone, link.Name));

        // Stop first, so that a session left over from a crash still counts as a new request on the phone.
        link.Control(Request.Stop);
        if (!link.Control(Request.Start)) return new(LinkState.Error, link.Name, "The phone refused the projection request.");
        try
        {
            var assembler = new FrameAssembler();
            _reads = _framesSeen = _bestSecond = 0;
            _arrivals.Clear();
            Array.Clear(_gaps);
            bool reading = false;
            while (true)
            {
                if (!link.Control(Request.Ready)) return new(LinkState.Stopped, link.Name);
                if (!reading) { link.BeginRead(); reading = true; }
                WaitHandle[] waits = [_quit, _connect, link.ReadDone, _inputReady];

                long readyAt = Environment.TickCount64;
                while (reading)
                {
                    int left = (int)(readyAt + ReadyTimeout - Environment.TickCount64);
                    if (left <= 0) break;
                    switch (WaitHandle.WaitAny(waits, Math.Min(left, HoldInterval)))
                    {
                        case 0: return new(LinkState.Stopped, link.Name);
                        case 1:
                            if (_live) break;
                            // The user declined earlier and pressed Connect: ask again.
                            link.Control(Request.Stop);
                            link.Control(Request.Start);
                            break;
                        case 2:
                            reading = false;
                            Receive(link, assembler);
                            SendInput(link);
                            break;
                        default: SendInput(link); break; // new input, or time to repeat a held finger
                    }
                }
            }
        }
        catch (IOException e)
        {
            return new(LinkState.Stopped, link.Name, $"The USB connection was interrupted. ({e.Message})");
        }
        finally
        {
            link.Control(Request.Stop);
        }
    }

    private void Receive(IPhoneLink link, FrameAssembler assembler)
    {
        var data = link.EndRead();
        _reads++;
        _lastRead = $"{data.Length} bytes: {Convert.ToHexString(data[..Math.Min(data.Length, 48)])}";
        assembler.Add(data);
        while (assembler.TryTake(out var message))
        {
            if (!Protocol.TryParse(message, out var info, out int stride, out int offset)) continue;
            _framesSeen++;
            CountArrival();
            Frames.Update(message, info, stride, offset);
            if (!_live) { SetLive(true); Report(new(LinkState.Live, link.Name)); }
            FrameArrived?.Invoke();
        }
        if (_framesSeen == 0 && _reads == 300)
            Report(new(LinkState.WaitingForPhone, link.Name, "The phone is sending data, but not in a format this app knows. Please use \"USB report\"."));
    }

    private void CountArrival()
    {
        double now = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        if (_arrivals.Count > 0 && now - _lastArrival < 100) _gaps[(int)Math.Round((now - _lastArrival) * 60 / 1000)]++;
        _lastArrival = now;
        _arrivals.Enqueue(now);
        while (now - _arrivals.Peek() > 1000) _arrivals.Dequeue();
        _bestSecond = Math.Max(_bestSecond, _arrivals.Count);
    }

    /// <summary>What came over USB in this session, for the troubleshooting report.</summary>
    public string Traffic => $"Reads: {_reads}, frames: {_framesSeen}, last read {_lastRead}\r\n" +
        $"Fastest second: {_bestSecond} frames. Time between frames while moving, in 60ths of a second: " +
        string.Join(", ", _gaps.Select((n, i) => $"{i}: {n}x"));

    private void SendInput(IPhoneLink link)
    {
        while (true)
        {
            byte[]? message = null;
            lock (_inputLock)
            {
                if (_input.First is { } first) { message = first.Value.Message; _input.RemoveFirst(); }
                else if (_held != null && Environment.TickCount64 - _lastInput >= HoldInterval) message = _held;
            }
            if (message == null) return;
            link.Write(message);
            _lastInput = Environment.TickCount64;
        }
    }

    private void SetLive(bool live)
    {
        lock (_inputLock)
        {
            _live = live;
            _down = false;
            _held = null;
            _input.Clear();
        }
    }

    private void Report(Status status)
    {
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke();
    }
}
