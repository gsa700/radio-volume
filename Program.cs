// Radio Volume - tray volume control for radios with USB audio
// Copyright (C) 2026 David Erickson
// SPDX-License-Identifier: GPL-3.0-or-later
//
// This program is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. It is distributed WITHOUT ANY WARRANTY; see the
// LICENSE file for details.

using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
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

        // Developer aid: "--audiotest file.txt" runs the audio chain on synthetic input, with no devices, and
        // writes what came out (levels, dropouts) to the file.
        if (args.Length == 2 && args[0] == "--audiotest") { File.WriteAllText(args[1], AudioSelfTest.Run()); return; }

        using var mutex = new Mutex(true, "RadioVolume.SingleInstance", out bool first);
        if (!first) return;

        Log.Write("Started, version " + Application.ProductVersion.Split('+')[0]);
        Application.ThreadException += (_, e) => Log.Write("Error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Fatal error: " + e.ExceptionObject);
        Application.Run(new TrayContext());
        Log.Write("Exited");
    }
}

/// <summary>
/// A small log in %AppData%\RadioVolume\log.txt: starts, each radio connecting or dropping out, and the
/// reason. Audio errors are otherwise invisible, since the app just shows the radio as not connected.
/// </summary>
static class Log
{
    static readonly object Gate = new();
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioVolume", "log.txt");

    static readonly List<string> Pending = new();

    public static void Write(string message)
    {
        lock (Gate)
        {
            Pending.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}");
            if (Pending.Count > 500) Pending.RemoveAt(0);
        }
        Flush();
    }

    /// <summary>
    /// Writes out any lines still waiting. A line that cannot be written (the file is briefly held by
    /// something else, as can happen while Windows is starting) is kept and written with the next one.
    /// </summary>
    public static void Flush()
    {
        lock (Gate)
        {
            if (Pending.Count == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 256 * 1024) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllLines(FilePath, Pending);
                Pending.Clear();
            }
            catch { /* logging must never break the app */ }
        }
    }
}

/// <summary>One radio: a Windows recording device and the name shown on its strip.</summary>
sealed class RadioConfig
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The device's Windows name when last seen, for the tooltip while the radio is off.</summary>
    public string DeviceName { get; set; } = "";
    /// <summary>The output device the app plays this radio through; empty when the app does not carry its audio.</summary>
    public string OutputId { get; set; } = "";
    public string OutputName { get; set; } = "";
}

/// <summary>The radios, in strip order. Saved in %AppData%\RadioVolume\settings.json.</summary>
sealed class Settings
{
    public List<RadioConfig> Radios { get; set; } = new();

    /// <summary>True once the list has been set up (by default or by the user), so an emptied list stays empty.</summary>
    public bool Initialized { get; set; }

    /// <summary>Version 1.0 stored a single device here; read once and converted to a radio.</summary>
    public string? DeviceId { get; set; }

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioVolume", "settings.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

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
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { /* settings are a convenience; never crash over them */ }
    }
}

/// <summary>A configured radio at run time: its settings, its strip in the panel, and its device when present.</summary>
sealed class Channel
{
    public required RadioConfig Config { get; init; }
    public required Strip Strip { get; init; }
    public MMDevice? Device;
    public bool Connected, Muted;
    public int Percent;
    /// <summary>Last status written to the log, so each change is logged once.</summary>
    public string Status = "";
    /// <summary>The running audio path from this radio to its output, when there is one.</summary>
    public Passthrough? Audio;
    public string AudioStatus = "";
    public DateTime AudioStatsAt;
}

sealed class TrayContext : ApplicationContext
{
    // The Kenwood TM-D750 shows up in Windows as "Microphone (ADC1.0)"; it is set up automatically on first run.
    const string DefaultDeviceHint = "ADC1.0";
    const string DefaultDeviceName = "TM-D750";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "RadioVolume";
    const int WheelStepPercent = 2;

    readonly Settings _settings = Settings.Load();
    MMDeviceEnumerator? _enumerator;
    string _scanError = "";
    bool _startingAudio;
    readonly NotifyIcon _tray = new();
    readonly VolumePanel _panel = new();
    readonly TrayWheelHook _wheelHook = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 50 };
    readonly ToolStripMenuItem _addMenu = new("Add radio");
    readonly ToolStripMenuItem _startupItem = new("Start with Windows");

    List<Channel> _channels = new();
    ContextMenuStrip? _stripMenu;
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
        menu.Items.Add(_addMenu);
        menu.Items.Add(_startupItem);
        menu.Items.Add("Recording devices (Listen setting)...", null, (_, _) => OpenRecordingDevices());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => RefreshMenu();
        _startupItem.Click += (_, _) => ToggleStartup();

        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) TogglePanel(); };
        // While the pointer rests on the tray icon, the mouse wheel changes the first radio's level.
        _tray.MouseMove += (_, _) => _wheelHook.Arm(Cursor.Position);
        _wheelHook.Wheel += notches => { if (_channels.Count > 0) StepVolume(_channels[0], notches); };
        _tray.Visible = true;

        _panel.Deactivate += (_, _) => { _panel.Hide(); _panelHiddenAt = DateTime.UtcNow; };

        _lightTaskbar = ReadLightTaskbar();
        SetUpFirstRun();
        BuildChannels();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    // ---- Radios ------------------------------------------------------------------------------------------

    /// <summary>
    /// The active recording devices. <paramref name="fresh"/> asks Windows through a new enumerator, used when
    /// looking for a missing radio, so one made before the audio service was ready cannot keep failing.
    /// </summary>
    List<MMDevice> CaptureDevices(bool fresh = false) => Devices(DataFlow.Capture, fresh);

    List<MMDevice> Devices(DataFlow flow, bool fresh = false)
    {
        try
        {
            if (fresh || _enumerator == null)
            {
                var old = _enumerator;
                _enumerator = new MMDeviceEnumerator();
                try { old?.Dispose(); } catch { }
            }
            var list = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList();
            _scanError = "";
            return list;
        }
        catch (Exception ex)
        {
            string text = ex.GetType().Name + ": " + ex.Message;
            if (text != _scanError) { _scanError = text; Log.Write("Listing inputs failed: " + text); }
            return new List<MMDevice>();
        }
    }

    static string SafeName(MMDevice device)
    {
        try { return device.FriendlyName; } catch { return "(unnamed)"; }
    }

    static void SetStatus(Channel channel, string status)
    {
        if (channel.Status == status) return;
        channel.Status = status;
        Log.Write($"{channel.Config.Name}: {status}");
    }

    /// <summary>Lets go of a radio's device after an error, so the next scan looks for it again.</summary>
    static void Drop(Channel channel, string reason)
    {
        StopAudio(channel, "stopped: input lost");
        var device = channel.Device;
        channel.Device = null;
        SetStatus(channel, "lost: " + reason);
        // Released here, on this thread, and not left for the garbage collector to do later.
        try { device?.Dispose(); } catch { }
    }

    // ---- Audio ---------------------------------------------------------------------------------------

    static void SetAudioStatus(Channel channel, string status)
    {
        if (channel.AudioStatus == status) return;
        channel.AudioStatus = status;
        Log.Write($"{channel.Config.Name}: audio {status}");
    }

    static void StopAudio(Channel channel, string status)
    {
        var audio = channel.Audio;
        if (audio == null) return;
        channel.Audio = null;
        string stats = audio.Stats();
        try { audio.Dispose(); } catch { }
        SetAudioStatus(channel, $"{status} ({stats})");
    }

    /// <summary>
    /// Starts the audio path for every connected radio that has an output chosen and is not playing yet.
    /// Called on each rescan, so audio comes back by itself after a radio or an output returns.
    /// </summary>
    void StartAudioWhereNeeded()
    {
        if (_startingAudio) return;
        _startingAudio = true;
        try { StartAudio(); }
        finally { _startingAudio = false; }
    }

    void StartAudio()
    {
        foreach (var c in _channels)
        {
            if (c.Audio != null || c.Device == null || c.Config.OutputId.Length == 0) continue;
            try
            {
                if (Devices(DataFlow.Render).All(d => d.ID != c.Config.OutputId))
                {
                    SetAudioStatus(c, $"not playing: output {c.Config.OutputName} is not available");
                    continue;
                }
                var audio = new Passthrough(c.Config.DeviceId, c.Config.OutputId);
                audio.Stopped += reason => { if (c.Audio == audio) StopAudio(c, "stopped: " + reason); };
                c.Audio = audio;
                c.AudioStatsAt = DateTime.UtcNow.AddSeconds(15);
                SetAudioStatus(c, $"playing through {c.Config.OutputName} ({audio.Description})");
            }
            catch (Exception ex)
            {
                SetAudioStatus(c, $"not playing: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    void SetOutput(Channel channel, string outputId, string outputName)
    {
        channel.Config.OutputId = outputId;
        channel.Config.OutputName = outputName;
        SaveSettings();
        StopAudio(channel, "stopped: output changed");
        if (outputId.Length == 0) SetAudioStatus(channel, "off");
        StartAudioWhereNeeded();
    }

    /// <summary>"Microphone (2- USB Audio CODEC)" becomes "USB Audio CODEC": the hardware's own name.</summary>
    static string HardwareName(string friendlyName)
    {
        var m = Regex.Match(friendlyName, @"\((?:\d+-\s*)?(.+)\)\s*$");
        return m.Success ? m.Groups[1].Value.Trim() : friendlyName.Trim();
    }

    /// <summary>Converts a version 1.0 setting, or adds the TM-D750 if it is plugged in and nothing is set up yet.</summary>
    void SetUpFirstRun()
    {
        if (_settings.Initialized) return;
        var devices = CaptureDevices();

        if (_settings.DeviceId != null)
        {
            var d = devices.FirstOrDefault(x => x.ID == _settings.DeviceId);
            _settings.Radios.Add(new RadioConfig
            {
                DeviceId = _settings.DeviceId,
                Name = d != null ? HardwareName(d.FriendlyName) : "Radio",
                DeviceName = d?.FriendlyName ?? "",
            });
        }
        else
        {
            var d = devices.FirstOrDefault(x => x.FriendlyName.Contains(DefaultDeviceHint, StringComparison.OrdinalIgnoreCase));
            if (d == null) return; // radio not plugged in: look again next start
            _settings.Radios.Add(new RadioConfig { DeviceId = d.ID, Name = DefaultDeviceName, DeviceName = d.FriendlyName });
        }
        _settings.DeviceId = null;
        SaveSettings();
    }

    void SaveSettings()
    {
        _settings.Initialized = true;
        _settings.Save();
    }

    /// <summary>Recreates the strips from the settings. Called at start and after add, remove or reorder.</summary>
    void BuildChannels()
    {
        var old = _channels;
        foreach (var c in old) StopAudio(c, "stopped: radios changed");
        _channels = new List<Channel>();
        foreach (var config in _settings.Radios)
        {
            var channel = new Channel { Config = config, Strip = new Strip() };
            channel.Strip.VolumeChanged += v => Try(channel, d => d.AudioEndpointVolume.MasterVolumeLevelScalar = v);
            channel.Strip.MuteChanged += m => Try(channel, d => d.AudioEndpointVolume.Mute = m);
            channel.Strip.MenuRequested += () => ShowStripMenu(channel);
            _channels.Add(channel);
        }
        AssignDevices();
        StartAudioWhereNeeded();
        _panel.SetStrips(_channels.Select(c => c.Strip).ToList());
        foreach (var c in old)
        {
            c.Strip.Dispose();
            try { c.Device?.Dispose(); } catch { }
        }
        Tick();
    }

    /// <summary>Gives each radio without a device its device, if it is present now.</summary>
    void AssignDevices()
    {
        if (_channels.All(c => c.Device != null)) return;
        var devices = CaptureDevices(fresh: true);
        foreach (var c in _channels.Where(c => c.Device == null))
        {
            c.Device = devices.FirstOrDefault(d => d.ID == c.Config.DeviceId);
            if (c.Device == null)
                SetStatus(c, $"not found among {devices.Count} active inputs: " + string.Join("; ", devices.Select(SafeName)));
        }
    }

    static void Try(Channel channel, Action<MMDevice> action)
    {
        if (channel.Device == null) return;
        try { action(channel.Device); }
        catch (Exception ex) { Drop(channel, ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>Mouse wheel over the tray icon: one notch is two percent.</summary>
    void StepVolume(Channel channel, int notches)
    {
        Try(channel, d =>
        {
            var ev = d.AudioEndpointVolume;
            int percent = (int)Math.Round(ev.MasterVolumeLevelScalar * 100) + notches * WheelStepPercent;
            ev.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        });
        Tick();
    }

    void Tick()
    {
        // Radios that are off or unplugged: look for them again every two seconds.
        if (++_retryTicks >= 40) { _retryTicks = 0; AssignDevices(); StartAudioWhereNeeded(); Log.Flush(); }
        if (++_themeTicks >= 40) { _themeTicks = 0; _lightTaskbar = ReadLightTaskbar(); }

        foreach (var c in _channels)
        {
            float volume = 0, peak = 0;
            bool muted = false;
            if (c.Device != null)
            {
                try
                {
                    var state = c.Device.State;
                    if (state != DeviceState.Active) throw new InvalidOperationException("Windows reports the input as " + state);
                    volume = c.Device.AudioEndpointVolume.MasterVolumeLevelScalar;
                    muted = c.Device.AudioEndpointVolume.Mute;
                    peak = c.Device.AudioMeterInformation.MasterPeakValue;
                    // Only on connecting: reading the name walks the device's whole property list, which
                    // is far too slow to do twenty times a second.
                    if (!c.Connected) c.Config.DeviceName = c.Device.FriendlyName;
                    SetStatus(c, "connected to " + c.Config.DeviceName);
                }
                catch (Exception ex) { Drop(c, ex.GetType().Name + ": " + ex.Message); }
            }
            c.Connected = c.Device != null;
            c.Muted = muted;
            c.Percent = (int)Math.Round(volume * 100);
            string device = c.Config.DeviceName.Length > 0 ? c.Config.DeviceName : "Input not found";
            string tip = c.Connected ? device : device + " (not connected)";
            if (c.Audio != null) tip += "\nPlaying through " + c.Config.OutputName;
            else if (c.Config.OutputId.Length > 0) tip += "\nNot playing through " + c.Config.OutputName;
            c.Strip.ShowState(c.Connected, c.Config.Name, tip, volume, muted, peak);

            // A line of audio health shortly after starting, then every six hours.
            if (c.Audio != null && DateTime.UtcNow >= c.AudioStatsAt)
            {
                Log.Write($"{c.Config.Name}: audio {c.Audio.Stats()}");
                // RADIOVOLUME_STATS_SECONDS shortens the interval when tuning or diagnosing.
                c.AudioStatsAt = DateTime.UtcNow + (int.TryParse(Environment.GetEnvironmentVariable("RADIOVOLUME_STATS_SECONDS"), out int s) && s > 0
                    ? TimeSpan.FromSeconds(s) : TimeSpan.FromHours(6));
            }
        }
        UpdateIcon();
    }

    // ---- Tray icon ---------------------------------------------------------------------------------------

    /// <summary>The icon shows the first radio; the tooltip lists them all.</summary>
    void UpdateIcon()
    {
        var first = _channels.Count > 0 ? _channels[0] : null;
        bool connected = first?.Connected ?? false, muted = first?.Muted ?? false;
        int percent = first?.Percent ?? 0;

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

        string text = _channels.Count == 0
            ? "Radio Volume: no radios set up"
            : string.Join("\n", _channels.Select(c =>
                $"{c.Config.Name}: {(!c.Connected ? "not connected" : c.Muted ? "muted" : c.Percent + "%")}"));
        if (text.Length > 127) text = text[..124] + "..."; // Windows' limit for tray tooltips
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

    // ---- Menus -------------------------------------------------------------------------------------------

    void RefreshMenu()
    {
        _addMenu.DropDownItems.Clear();
        var used = _settings.Radios.Select(r => r.DeviceId).ToHashSet();
        foreach (var d in CaptureDevices().Where(d => !used.Contains(d.ID)))
        {
            string id = d.ID, friendly = d.FriendlyName;
            _addMenu.DropDownItems.Add(friendly, null, (_, _) => AddRadio(id, friendly));
        }
        if (_addMenu.DropDownItems.Count == 0)
            _addMenu.DropDownItems.Add(new ToolStripMenuItem("(no other inputs found)") { Enabled = false });

        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        _startupItem.Checked = key?.GetValue(RunValue) != null;
    }

    void AddRadio(string deviceId, string friendlyName)
    {
        string? name = PromptDialog.Ask("Name for this radio", HardwareName(friendlyName));
        if (name == null) return;
        _settings.Radios.Add(new RadioConfig { DeviceId = deviceId, Name = name, DeviceName = friendlyName });
        SaveSettings();
        BuildChannels();
    }

    /// <summary>The gear on a strip: that radio's own settings.</summary>
    void ShowStripMenu(Channel channel)
    {
        _stripMenu?.Dispose();
        var menu = _stripMenu = new ContextMenuStrip();
        var config = channel.Config;
        int index = _settings.Radios.IndexOf(config);

        menu.Items.Add("Rename...", null, (_, _) =>
        {
            string? name = PromptDialog.Ask("Name for this radio", config.Name);
            if (name == null) return;
            config.Name = name;
            SaveSettings();
        });

        var inputs = new ToolStripMenuItem("Input device");
        foreach (var d in CaptureDevices())
        {
            string id = d.ID, friendly = d.FriendlyName;
            var item = new ToolStripMenuItem(friendly) { Checked = id == config.DeviceId };
            item.Click += (_, _) =>
            {
                config.DeviceId = id;
                config.DeviceName = friendly;
                Drop(channel, "input changed to " + friendly);
                AssignDevices();
                SaveSettings();
            };
            inputs.DropDownItems.Add(item);
        }
        if (inputs.DropDownItems.Count == 0)
            inputs.DropDownItems.Add(new ToolStripMenuItem("(no inputs found)") { Enabled = false });
        menu.Items.Add(inputs);

        // Where the app plays this radio. Off leaves the audio to Windows' Listen feature, or unheard.
        var outputs = new ToolStripMenuItem("Play through");
        var off = new ToolStripMenuItem("Off") { Checked = config.OutputId.Length == 0 };
        off.Click += (_, _) => SetOutput(channel, "", "");
        outputs.DropDownItems.Add(off);
        outputs.DropDownItems.Add(new ToolStripSeparator());
        var renderers = Devices(DataFlow.Render);
        foreach (var d in renderers)
        {
            string id = d.ID, friendly = SafeName(d);
            var item = new ToolStripMenuItem(friendly) { Checked = id == config.OutputId };
            item.Click += (_, _) => SetOutput(channel, id, friendly);
            outputs.DropDownItems.Add(item);
        }
        if (config.OutputId.Length > 0 && renderers.All(d => d.ID != config.OutputId))
            outputs.DropDownItems.Add(new ToolStripMenuItem(config.OutputName + " (not available)") { Checked = true, Enabled = false });
        menu.Items.Add(outputs);

        menu.Items.Add(new ToolStripMenuItem("Move left", null, (_, _) => MoveRadio(index, -1)) { Enabled = index > 0 });
        menu.Items.Add(new ToolStripMenuItem("Move right", null, (_, _) => MoveRadio(index, +1)) { Enabled = index >= 0 && index < _settings.Radios.Count - 1 });
        menu.Items.Add("Remove", null, (_, _) =>
        {
            _settings.Radios.Remove(config);
            SaveSettings();
            BuildChannels();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Recording devices (Listen setting)...", null, (_, _) => OpenRecordingDevices());

        menu.Show(Cursor.Position);
    }

    void MoveRadio(int index, int by)
    {
        int target = index + by;
        if (index < 0 || target < 0 || target >= _settings.Radios.Count) return;
        (_settings.Radios[index], _settings.Radios[target]) = (_settings.Radios[target], _settings.Radios[index]);
        SaveSettings();
        BuildChannels();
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
        foreach (var c in _channels) StopAudio(c, "stopped: exiting");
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
        var a = new Strip();
        var b = new Strip();
        panel.SetStrips(new List<Strip> { a, b });
        a.ShowState(true, "TM-D750", "Microphone (ADC1.0)", 0.45f, false, 0.25f);
        b.ShowState(true, "FT-991A", "Microphone (USB Audio CODEC)", 0.70f, true, 0f);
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
