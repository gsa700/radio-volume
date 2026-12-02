using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace RadioVolume;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // Developer aid: "--snapshot file.png" renders the panel and tray icons to images and exits.
        if (args.Length == 2 && args[0] == "--snapshot") { Snapshot.Save(args[1]); return; }

        using var mutex = new Mutex(true, "RadioVolume.SingleInstance", out bool first);
        if (!first) return;
        Application.Run(new TrayContext());
    }
}

/// <summary>Which input the app controls. Saved in %AppData%\RadioVolume\settings.json.</summary>
sealed class Settings
{
    public string? DeviceId { get; set; }

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioVolume", "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings(); }
        catch { return new Settings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { /* settings are a convenience; never crash over them */ }
    }
}

sealed class TrayContext : ApplicationContext
{
    // The TM-D750 shows up in Windows as "Microphone (ADC1.0)".
    const string DefaultDeviceHint = "ADC1.0";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "RadioVolume";
    const int WheelStepPercent = 2;

    readonly Settings _settings = Settings.Load();
    readonly MMDeviceEnumerator _enumerator = new();
    readonly NotifyIcon _tray = new();
    readonly VolumePanel _panel = new();
    readonly TrayWheelHook _wheelHook = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 50 };
    readonly ToolStripMenuItem _deviceMenu = new("Input device");
    readonly ToolStripMenuItem _startupItem = new("Start with Windows");

    MMDevice? _device;
    int _retryTicks, _themeTicks;
    string _iconKey = "";
    bool _lightTaskbar;
    IntPtr _iconHandle;
    DateTime _panelHiddenAt;

    public TrayContext()
    {
        var menu = new ContextMenuStrip();
        // Version from the project file; anything after '+' is the git commit the build adds.
        menu.Items.Add(new ToolStripMenuItem("Radio Volume " + Application.ProductVersion.Split('+')[0]) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_deviceMenu);
        menu.Items.Add(_startupItem);
        menu.Items.Add("Recording devices (Listen setting)...", null, (_, _) => OpenRecordingDevices());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => RefreshMenu();
        _startupItem.Click += (_, _) => ToggleStartup();

        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) TogglePanel(); };
        // While the pointer rests on the tray icon, the mouse wheel changes the level.
        _tray.MouseMove += (_, _) => _wheelHook.Arm(Cursor.Position);
        _wheelHook.Wheel += StepVolume;
        _tray.Visible = true;

        _panel.VolumeChanged += v => Try(() => _device!.AudioEndpointVolume.MasterVolumeLevelScalar = v);
        _panel.MuteChanged += m => Try(() => _device!.AudioEndpointVolume.Mute = m);
        _panel.SettingsRequested += OpenRecordingDevices;
        _panel.Deactivate += (_, _) => { _panel.Hide(); _panelHiddenAt = DateTime.UtcNow; };

        _lightTaskbar = ReadLightTaskbar();
        _device = FindDevice();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    MMDevice? FindDevice()
    {
        try
        {
            var devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            MMDevice? byHint = null;
            foreach (var d in devices)
            {
                if (_settings.DeviceId != null && d.ID == _settings.DeviceId) return d;
                if (byHint == null && d.FriendlyName.Contains(DefaultDeviceHint, StringComparison.OrdinalIgnoreCase)) byHint = d;
            }
            // Only fall back to the default radio when the user has not picked something else.
            return _settings.DeviceId == null ? byHint : null;
        }
        catch { return null; }
    }

    void Try(Action action)
    {
        if (_device == null) return;
        try { action(); }
        catch { _device = null; }
    }

    /// <summary>Mouse wheel over the tray icon: one notch is two percent.</summary>
    void StepVolume(int notches)
    {
        Try(() =>
        {
            var ev = _device!.AudioEndpointVolume;
            int percent = (int)Math.Round(ev.MasterVolumeLevelScalar * 100) + notches * WheelStepPercent;
            ev.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        });
        Tick();
    }

    void Tick()
    {
        if (_device == null)
        {
            // Radio off or unplugged: look for it again every two seconds.
            if (++_retryTicks >= 40) { _retryTicks = 0; _device = FindDevice(); }
        }
        if (++_themeTicks >= 40) { _themeTicks = 0; _lightTaskbar = ReadLightTaskbar(); }

        float volume = 0, peak = 0;
        bool muted = false;
        string name = "Radio not connected";
        if (_device != null)
        {
            try
            {
                if (_device.State != DeviceState.Active) throw new InvalidOperationException();
                volume = _device.AudioEndpointVolume.MasterVolumeLevelScalar;
                muted = _device.AudioEndpointVolume.Mute;
                peak = _device.AudioMeterInformation.MasterPeakValue;
                name = _device.FriendlyName;
            }
            catch { _device = null; }
        }

        bool connected = _device != null;
        _panel.ShowState(connected, name, volume, muted, peak);
        UpdateIcon(connected, (int)Math.Round(volume * 100), muted);
    }

    void UpdateIcon(bool connected, int percent, bool muted)
    {
        int size = SystemInformation.SmallIconSize.Width;
        string key = $"{percent}|{muted}|{connected}|{_lightTaskbar}|{size}";
        if (key != _iconKey)
        {
            _iconKey = key;
            using var bmp = RenderTrayBitmap(size, connected, muted, percent, _lightTaskbar);
            var old = _iconHandle;
            _iconHandle = bmp.GetHicon();
            _tray.Icon = Icon.FromHandle(_iconHandle);
            if (old != IntPtr.Zero) DestroyIcon(old);
        }

        string text = !connected ? "Radio volume: not connected"
            : muted ? "Radio volume: muted"
            : $"Radio volume: {percent}%";
        if (_tray.Text != text) _tray.Text = text;
    }

    /// <summary>
    /// The tray icon is a little radio in the taskbar's text colour, so it is not mistaken for the system
    /// volume. Its face shows the level as a bar, or an X when muted; it is dimmed when the radio is absent.
    /// </summary>
    public static Bitmap RenderTrayBitmap(int size, bool connected, bool muted, int percent, bool lightTaskbar)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        var color = lightTaskbar ? Color.Black : Color.White;
        if (!connected) color = Color.FromArgb(120, color);
        Theme.DrawRadio(g, new RectangleF(0, 0, size, size), color, color, percent, !connected || muted);
        return bmp;
    }

    static bool ReadLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    void TogglePanel()
    {
        if (_panel.Visible) { _panel.Hide(); return; }
        // Clicking the tray icon while the panel is open deactivates it first; don't reopen it.
        if ((DateTime.UtcNow - _panelHiddenAt).TotalMilliseconds < 250) return;
        _panel.ShowAbove(Cursor.Position);
    }

    void RefreshMenu()
    {
        _deviceMenu.DropDownItems.Clear();
        try
        {
            foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                var id = d.ID;
                var item = new ToolStripMenuItem(d.FriendlyName) { Checked = _device != null && _device.ID == id };
                item.Click += (_, _) =>
                {
                    _settings.DeviceId = id;
                    _settings.Save();
                    _device = FindDevice();
                };
                _deviceMenu.DropDownItems.Add(item);
            }
        }
        catch { }
        if (_deviceMenu.DropDownItems.Count == 0)
            _deviceMenu.DropDownItems.Add(new ToolStripMenuItem("(no inputs found)") { Enabled = false });

        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        _startupItem.Checked = key?.GetValue(RunValue) != null;
    }

    /// <summary>Opens the classic Sound dialog on its Recording tab, where each input's Listen tab lives.</summary>
    static void OpenRecordingDevices()
    {
        try { System.Diagnostics.Process.Start("control.exe", "mmsys.cpl,,1"); }
        catch { }
    }

    void ToggleStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key.GetValue(RunValue) != null) key.DeleteValue(RunValue, false);
        else key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _wheelHook.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        base.ExitThreadCore();
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);
}

/// <summary>
/// Catches the mouse wheel while the pointer rests on the tray icon. Windows gives tray icons no wheel
/// events, so a mouse hook is installed only while the pointer is on the icon and removed when it leaves.
/// </summary>
sealed class TrayWheelHook : IDisposable
{
    const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x0200, WM_MOUSEWHEEL = 0x020A;
    const int Radius = 3; // pixels the pointer may sit from the last point reported over the icon

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MouseHookData { public int X, Y; public uint MouseData, Flags, Time; public IntPtr Extra; }

    readonly HookProc _proc; // kept in a field so the delegate is not collected while hooked
    IntPtr _hook;
    Point _anchor;

    /// <summary>Raised with +1 or -1 for each wheel notch over the icon.</summary>
    public event Action<int>? Wheel;

    public TrayWheelHook() { _proc = Callback; }

    /// <summary>Call on every mouse move over the tray icon.</summary>
    public void Arm(Point pointer)
    {
        _anchor = pointer;
        if (_hook == IntPtr.Zero) _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
    }

    void Disarm()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<MouseHookData>(lParam);
            bool onIcon = Math.Abs(data.X - _anchor.X) <= Radius && Math.Abs(data.Y - _anchor.Y) <= Radius;
            int message = (int)wParam;
            if (message == WM_MOUSEWHEEL && onIcon)
            {
                int delta = (short)(data.MouseData >> 16);
                if (delta != 0) Wheel?.Invoke(Math.Sign(delta));
                return (IntPtr)1; // handled: don't scroll whatever is behind the taskbar
            }
            if (message == WM_MOUSEMOVE && !onIcon)
            {
                var hook = _hook;
                Disarm(); // the icon's own mouse-move re-arms it if the pointer is still on the icon
                return CallNextHookEx(hook, code, wParam, lParam);
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose() => Disarm();

    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}

/// <summary>Renders the panel and the tray icon states to PNG files so the look can be checked without clicking.</summary>
static class Snapshot
{
    public static void Save(string path)
    {
        using var panel = new VolumePanel();
        panel.ShowState(true, "Microphone (ADC1.0)", 0.45f, false, 0.25f);
        panel.Location = new Point(200, 200);
        panel.Show();
        Application.DoEvents();
        using (var bmp = new Bitmap(panel.Width, panel.Height))
        {
            panel.DrawToBitmap(bmp, new Rectangle(Point.Empty, panel.Size));
            bmp.Save(path, ImageFormat.Png);
        }
        panel.Hide();

        // Tray icon states, enlarged, on dark and light taskbar colours.
        const int size = 32, pad = 8;
        var states = new (bool Connected, bool Muted, int Percent)[]
            { (true, false, 0), (true, false, 20), (true, false, 50), (true, false, 90), (true, true, 50), (false, false, 0) };
        using var strip = new Bitmap(pad + states.Length * (size + pad), 2 * (size + 2 * pad));
        using (var g = Graphics.FromImage(strip))
        {
            for (int row = 0; row < 2; row++)
            {
                bool light = row == 1;
                using var back = new SolidBrush(light ? Color.FromArgb(238, 238, 238) : Color.FromArgb(28, 28, 28));
                g.FillRectangle(back, 0, row * (size + 2 * pad), strip.Width, size + 2 * pad);
                for (int i = 0; i < states.Length; i++)
                {
                    // Rendered at the real tray size (16) and enlarged without smoothing, to judge the actual pixels.
                    using var icon = TrayContext.RenderTrayBitmap(16, states[i].Connected, states[i].Muted, states[i].Percent, light);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    g.DrawImage(icon, new Rectangle(pad + i * (size + pad), row * (size + 2 * pad) + pad, size, size));
                }
            }
        }
        strip.Save(Path.ChangeExtension(path, null) + "-tray.png", ImageFormat.Png);
    }
}
