using System.Diagnostics;
using System.Drawing.Imaging;

namespace LumiaView;

internal sealed class MainForm : Form
{
    private const int RowHeight = 36;
    private readonly PhoneSession _session;
    private readonly PhoneView _view;
    private readonly TableLayoutPanel _panel;
    private readonly Label _status = Caption("", Theme.Text);
    private readonly Label _message = Caption("", Theme.Dim);
    private readonly FlatKey _connect = new("Connect", Theme.Accent), _record = new("Record"), _shot = new("Screenshot"),
        _recordContinuum = new("Record Continuum"), _onTop = new("Always on top"),
        _performance = new("Performance"), _quality = new("Quality"),
        _soundKey = new("") { AutoEllipsis = true }, _bluetoothKey = new("") { AutoEllipsis = true };
    private readonly BluetoothSound _bluetooth = new();
    private SoundSource? _sound = SoundSource.Pc; // null: recordings are silent
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private string _fps = "";
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly ToolTip _tips = new();
    private Recorder? _phoneRecording, _continuumRecording;
    private Rectangle _windowed;
    private bool _maximised, _closing;
    private Size _untouched; // the window's size as long as only this app has set it

    public MainForm(IPhoneFinder finder)
    {
        _session = new PhoneSession(finder);
        _view = new PhoneView(_session) { Dock = DockStyle.Fill };

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "LumiaView";
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        KeyPreview = true;
        ClientSize = new Size(722, 800);
        MinimumSize = new Size(480, 640);
        StartPosition = FormStartPosition.CenterScreen;

        _panel = new TableLayoutPanel { Dock = DockStyle.Right, Width = 272, BackColor = Theme.Panel, Padding = new Padding(12), ColumnCount = 1, AutoScroll = true };
        _panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Heading("Phone (USB)");
        Add(_status);
        Row(_connect);
        Row(PhoneKey("Back", PhoneButton.Back), PhoneKey("Start", PhoneButton.Start), PhoneKey("Search", PhoneButton.Search));
        Row(_performance, _quality);
        Row(_record, _shot);
        var rotate = new FlatKey("Rotate");
        var full = new FlatKey("Full screen");
        Row(rotate, full);
        Row(_onTop);

        Heading("Continuum (wireless)");
        var open = new FlatKey(Continuum.Installed ? "Open wireless display" : "Set up wireless display");
        Row(open);
        Row(_recordContinuum);
        Add(Caption("On the phone, open Continuum (or Settings > Devices > Connect), then pick this PC.", Theme.Dim));

        Heading("Sound");
        Row(_soundKey);
        Row(_bluetoothKey);

        Heading("Files and help");
        var videos = new FlatKey("Recordings");
        var pictures = new FlatKey("Screenshots");
        Row(videos, pictures);
        var report = new FlatKey("USB report");
        Row(report);
        Add(_message);

        Controls.Add(_view);
        Controls.Add(_panel);
        ResumeLayout(true);

        _tips.SetToolTip(_record, "Ctrl+R");
        _tips.SetToolTip(_shot, "Ctrl+S");
        _tips.SetToolTip(rotate, "Ctrl+T");
        _tips.SetToolTip(full, "F11");
        _tips.SetToolTip(report, "Copies details for troubleshooting to the clipboard");

        _tips.SetToolTip(_performance, "Up to 60 frames per second. Recordings are 60 fps.");
        _tips.SetToolTip(_quality, "Smoother colours and sharper scaling at up to 30 frames per second. Recordings are 30 fps, twice the size.");
        SetMode(StreamMode.Performance);

        _tips.SetToolTip(_soundKey, "What recordings take their sound from. PC sound is everything this PC plays.");
        _tips.SetToolTip(_bluetoothKey, "The USB cable carries no sound, but a paired phone can use this PC as its Bluetooth speaker.");
        ShowSound();
        _soundKey.Click += (_, _) => ChooseSound();
        _bluetoothKey.Click += async (_, _) => await ChooseBluetoothPhone();
        _bluetooth.Changed += () => OnWindowThread(ShowSound);

        _performance.Click += (_, _) => SetMode(StreamMode.Performance);
        _quality.Click += (_, _) => SetMode(StreamMode.Quality);
        _connect.Click += (_, _) => _session.Reconnect();
        _record.Click += async (_, _) => await TogglePhoneRecording();
        _shot.Click += (_, _) => Screenshot();
        rotate.Click += (_, _) => _view.ExtraRotation += 90;
        full.Click += (_, _) => ToggleFullScreen();
        _onTop.Click += (_, _) => { TopMost = !TopMost; _onTop.BackColor = TopMost ? Theme.Accent : Theme.Button; };
        open.Click += (_, _) => Try(Continuum.Open);
        _recordContinuum.Click += async (_, _) => await ToggleContinuumRecording();
        videos.Click += (_, _) => Try(() => OpenFolder(Videos));
        pictures.Click += (_, _) => Try(() => OpenFolder(Pictures));
        report.Click += (_, _) => Try(CopyReport);
        _timer.Tick += async (_, _) => await Tick();
        _session.StatusChanged += () => OnWindowThread(ShowStatus);
    }

    private void OnWindowThread(Action action)
    {
        if (!IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { } // closing
    }

    private static string Videos => Folder(Environment.SpecialFolder.MyVideos);
    private static string Pictures => Folder(Environment.SpecialFolder.MyPictures);

    private static string Folder(Environment.SpecialFolder parent) =>
        Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(parent), "LumiaView")).FullName;

    private static string NewFile(string folder, string kind, string extension)
    {
        string name = Path.Combine(folder, $"{kind} {DateTime.Now:yyyy-MM-dd HH.mm.ss}");
        string path = $"{name}.{extension}";
        for (int i = 2; File.Exists(path); i++) path = $"{name} ({i}).{extension}";
        return path;
    }

    // ---- layout ----

    private static Label Caption(string text, Color colour) =>
        new() { Text = text, ForeColor = colour, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(2, 2, 2, 6), UseMnemonic = false };

    private void Heading(string text)
    {
        var label = Caption(text, Theme.Text);
        label.Font = new Font("Segoe UI Semibold", 10.5f);
        label.Margin = new Padding(2, _panel.RowCount > 1 ? 16 : 0, 2, 4);
        Add(label);
    }

    private void Add(Control control)
    {
        _panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _panel.Controls.Add(control, 0, _panel.RowStyles.Count - 1);
        _panel.RowCount = _panel.RowStyles.Count + 1; // the spare last row takes the leftover height
    }

    private void Row(params FlatKey[] keys)
    {
        var row = new TableLayoutPanel { ColumnCount = keys.Length, RowCount = 1, Height = RowHeight, Dock = DockStyle.Fill, Margin = Padding.Empty };
        foreach (var key in keys)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / keys.Length));
            key.Margin = new Padding(2);
            row.Controls.Add(key);
        }
        Add(row);
    }

    private FlatKey PhoneKey(string text, PhoneButton button)
    {
        var key = new FlatKey(text);
        key.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) _session.Press(button, true); };
        key.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) _session.Press(button, false); };
        return key;
    }

    // ---- state ----

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _untouched = ClientSize;
        ShowStatus();
        _session.Start();
        _timer.Start();
    }

    private void ShowStatus()
    {
        var s = _session.Status;
        bool live = s.State == LinkState.Live;
        ShowState(s);
        _connect.Enabled = s.State is LinkState.WaitingForPhone or LinkState.Stopped or LinkState.Error;
        _connect.BackColor = _connect.Enabled ? Theme.Accent : Theme.Button;
        _shot.Enabled = live;
        if (live) FitWindow();
        ShowRecording();
        if (!live && _phoneRecording != null) _ = TogglePhoneRecording(); // keep what was recorded so far
    }

    /// <summary>Gives the window the phone's shape, unless the user has chosen a size.</summary>
    private void FitWindow()
    {
        if (ClientSize != _untouched || WindowState != FormWindowState.Normal || !_panel.Visible) return;
        var f = _session.Frames.Info;
        var picture = ViewMap.RotatedSize(f, f.UprightRotation + _view.ExtraRotation);
        if (picture.Width > picture.Height) return; // lying on its side; it will be turned back
        ClientSize = new Size(_panel.Width + (int)Math.Round((double)ClientSize.Height * picture.Width / picture.Height), ClientSize.Height);
        _untouched = ClientSize;
    }

    // Always three lines, so that the buttons below don't move.
    private void ShowState(Status s) => _status.Text = (s.Phone.Length > 0 ? s.Phone : "No phone") + "\n" + s.State switch
    {
        LinkState.NoPhone => "Not connected",
        LinkState.WaitingForPhone => "Tap Yes on the phone",
        LinkState.Live => $"Live{_fps}",
        LinkState.Stopped => "Stopped",
        _ => "Not working",
    } + "\n" + Sizes(s);

    private string Sizes(Status s)
    {
        string screen = Lumia.Find(s.Phone) is { } phone ? $"Screen {phone.Screen.Width}x{phone.Screen.Height}" : "";
        if (s.State != LinkState.Live) return screen;
        var f = _session.Frames.Info;
        return $"{(screen.Length > 0 ? screen + ", " : "")}USB {f.Width}x{f.Height}";
    }

    private void ShowRecording()
    {
        static void Show(FlatKey key, Recorder? r, string idle)
        {
            key.Text = r == null ? idle : $"Stop  {r.Elapsed:mm\\:ss}";
            key.BackColor = r == null ? Theme.Button : Theme.Record;
        }
        Show(_record, _phoneRecording, "Record");
        Show(_recordContinuum, _continuumRecording, "Record Continuum");
        _record.Enabled = _phoneRecording != null || _session.Status.State == LinkState.Live;
        _recordContinuum.Enabled = _continuumRecording != null || Continuum.FindWindow() != 0;
    }

    private void SetMode(StreamMode mode)
    {
        _view.Mode = mode;
        _performance.BackColor = mode == StreamMode.Performance ? Theme.Accent : Theme.Button;
        _quality.BackColor = mode == StreamMode.Quality ? Theme.Accent : Theme.Button;
    }

    private void ShowFps()
    {
        double fps = _view.TakeShownCount() / _fpsClock.Elapsed.TotalSeconds;
        _fpsClock.Restart();
        // The phone sends nothing while its screen doesn't change, so a low number there isn't a problem.
        _fps = fps < 3 ? ", screen still" : $", {fps:F0} fps";
        if (_session.Status is { State: LinkState.Live } s) ShowState(s);
    }

    private async Task Tick()
    {
        ShowFps();
        ShowRecording();
        if (_phoneRecording?.Ended == true) await TogglePhoneRecording();
        if (_continuumRecording?.Ended == true) await ToggleContinuumRecording();
    }

    // ---- sound ----

    private void ShowSound()
    {
        _soundKey.Text = $"Record: {_sound?.Name ?? "no sound"}";
        _bluetoothKey.Text = _bluetooth.Phone is not { } phone ? "Play phone sound here" : _bluetooth.Playing ? $"Playing {phone}" : $"Waiting for {phone}";
        _bluetoothKey.BackColor = _bluetooth.Playing ? Theme.Accent : Theme.Button;
    }

    /// <summary>What to hand to a recorder. Throws if the chosen input was unplugged, before anything is recorded.</summary>
    private Func<ISoundReader>? OpenSound()
    {
        if (_sound is { Playback: false } input && !SoundSource.Inputs().Exists(i => i.Id == input.Id))
            throw new IOException($"{input.Name} isn't connected. Choose another sound to record.");
        return _sound == null ? null : _sound.Open;
    }

    private void ChooseSound() => Try(() =>
    {
        var menu = new ContextMenuStrip();
        void Choice(string text, SoundSource? source) =>
            menu.Items.Add(new ToolStripMenuItem(text, null, (_, _) => { _sound = source; ShowSound(); }) { Checked = _sound?.Id == source?.Id && _sound == null == (source == null) });
        Choice("No sound", null);
        Choice("PC sound (everything this PC plays)", SoundSource.Pc);
        menu.Items.Add(new ToolStripSeparator());
        foreach (var input in SoundSource.Inputs()) Choice(input.Name, input);
        ShowMenu(menu, _soundKey);
    });

    private async Task ChooseBluetoothPhone()
    {
        List<(string Id, string Name)> phones;
        try { phones = await BluetoothSound.FindPhones(); }
        catch (Exception e) { _message.Text = $"Bluetooth sound isn't available: {e.Message}"; return; }
        if (_closing) return;

        var menu = new ContextMenuStrip();
        foreach (var (id, name) in phones)
            menu.Items.Add(new ToolStripMenuItem(name, null, async (_, _) => await PlayPhone(id, name)) { Checked = id == _bluetooth.PhoneId });
        if (_bluetooth.Phone != null) menu.Items.Add("Stop playing phone sound", null, (_, _) => _bluetooth.Disconnect());
        if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Pair a phone...", null, (_, _) => Try(() =>
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true })?.Dispose();
            _message.Text = "Turn on Bluetooth on the phone, pair it in Windows' settings, then press Play phone sound here again.";
        }));
        ShowMenu(menu, _bluetoothKey);
    }

    private async Task PlayPhone(string id, string name)
    {
        _message.Text = $"Connecting to {name}...";
        try
        {
            await _bluetooth.Connect(id, name);
            _message.Text = $"{name} now plays through this PC.";
        }
        catch (Exception e) { _message.Text = e.Message; }
    }

    private void ShowMenu(ContextMenuStrip menu, Control below)
    {
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose); // after the click has been handled
        menu.Show(below, new Point(0, below.Height));
    }

    // ---- actions ----

    private async Task TogglePhoneRecording()
    {
        if (_phoneRecording is { } running) { _phoneRecording = null; await Finish(running); }
        else if (_session.Status.State == LinkState.Live)
            Try(() => _phoneRecording = new PhoneRecorder(Ffmpeg(), _session.Frames, () => _view.ExtraRotation, NewFile(Videos, "Phone", "mp4"), _view.Mode, OpenSound()));
        ShowRecording();
    }

    private async Task ToggleContinuumRecording()
    {
        if (_continuumRecording is { } running) { _continuumRecording = null; await Finish(running); }
        else if (Continuum.FindWindow() is not 0 and var window)
            Try(() => _continuumRecording = new WindowRecorder(Ffmpeg(), window, NewFile(Videos, "Continuum", "mp4"), _view.Mode, OpenSound()));
        ShowRecording();
    }

    private async Task Finish(Recorder recorder)
    {
        _message.Text = "Saving video...";
        try
        {
            await recorder.StopAsync();
            _message.Text = $"Saved {Path.GetFileName(recorder.FilePath)}{(recorder.SoundHeard ? "" : ". There was nothing to hear.")}";
        }
        catch (Exception e) { _message.Text = $"The recording failed: {e.Message}"; }
    }

    private static string Ffmpeg() => Recorder.FindFfmpeg()
        ?? throw new IOException("Recording needs ffmpeg. Install it (winget install Gyan.FFmpeg), then restart LumiaView.");

    private void Screenshot() => Try(() =>
    {
        using var shot = _view.Snapshot();
        if (shot == null) return;
        string path = NewFile(Pictures, "Phone", "png");
        shot.Save(path, ImageFormat.Png);
        _message.Text = $"Saved {Path.GetFileName(path)}";
    });

    private void CopyReport()
    {
        Clipboard.SetText($"{UsbPhoneFinder.Report()}\r\nState: {_session.Status}\r\nSizes: {_session.Frames.Info}\r\n{_session.Traffic}");
        _message.Text = "USB report copied to the clipboard.";
    }

    private static void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception e) { _message.Text = e.Message; }
    }

    private void ToggleFullScreen()
    {
        if (_panel.Visible)
        {
            _maximised = WindowState == FormWindowState.Maximized;
            WindowState = FormWindowState.Normal;
            _windowed = Bounds;
            _panel.Visible = false;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromControl(this).Bounds;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _windowed;
            _panel.Visible = true;
            if (_maximised) WindowState = FormWindowState.Maximized;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        switch (keys)
        {
            case Keys.F11: ToggleFullScreen(); return true;
            case Keys.Escape when !_panel.Visible: ToggleFullScreen(); return true;
            case Keys.Control | Keys.R: _ = TogglePhoneRecording(); return true;
            case Keys.Control | Keys.S: if (_shot.Enabled) Screenshot(); return true;
            case Keys.Control | Keys.T: _view.ExtraRotation += 90; return true;
            case Keys.Back: Tap(PhoneButton.Back); return true;
            case Keys.Home: Tap(PhoneButton.Start); return true;
            case Keys.F3: Tap(PhoneButton.Search); return true;
            default: return base.ProcessCmdKey(ref msg, keys);
        }

        void Tap(PhoneButton b) { _session.Press(b, true); _session.Press(b, false); }
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _timer.Stop();
        // Finish recordings first: an MP4 that isn't closed properly can't be played.
        if (_phoneRecording is { } p) { _phoneRecording = null; await Finish(p); }
        if (_continuumRecording is { } c) { _continuumRecording = null; await Finish(c); }
        _bluetooth.Dispose();
        await Task.Run(_session.Dispose); // tells the phone to stop projecting
        BeginInvoke(Close);
    }
}
