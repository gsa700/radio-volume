// Radio Volume - tray volume control for radios with USB audio
// Copyright (C) 2026 David Erickson
// SPDX-License-Identifier: GPL-3.0-or-later
//
// This program is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. It is distributed WITHOUT ANY WARRANTY; see the
// LICENSE file for details.

using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace RadioVolume;

/// <summary>Colours and glyphs shared by the panel and the tray icon (Windows 11 dark flyout look).</summary>
static class Theme
{
    public static readonly Color Back = Color.FromArgb(36, 36, 36);
    public static readonly Color Border = Color.FromArgb(66, 66, 66);
    public static readonly Color Text = Color.White;
    public static readonly Color SubText = Color.FromArgb(176, 176, 176);
    public static readonly Color Track = Color.FromArgb(140, 140, 140);
    public static readonly Color Accent = Color.FromArgb(76, 194, 255);
    public static readonly Color Thumb = Color.FromArgb(69, 69, 69);
    public static readonly Color Hover = Color.FromArgb(58, 58, 58);
    public static readonly Color MeterBack = Color.FromArgb(60, 60, 60);
    public static readonly Color Field = Color.FromArgb(48, 48, 48);

    /// <summary>Windows 11's icon font, or Windows 10's (same glyph codes) when it is missing.</summary>
    public static readonly string GlyphFont = FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    public const string SettingsGlyph = "";

    public static string VolumeGlyph(bool connected, bool muted, int percent) =>
        !connected || muted ? ""
        : percent <= 0 ? ""
        : percent < 34 ? ""
        : percent < 67 ? ""
        : "";

    public static GraphicsPath RoundedRect(float x, float y, float w, float h, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>
    /// The app's mark: a little radio (body with an antenna) whose face shows the level as a bar, or an X when
    /// muted or disconnected. Laid out on a 16 x 16 grid and scaled to fit <paramref name="box"/>.
    /// </summary>
    public static void DrawRadio(Graphics g, RectangleF box, Color color, Color barColor, int percent, bool crossed)
    {
        float s = Math.Min(box.Width, box.Height) / 16f;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TranslateTransform(box.X + (box.Width - 16 * s) / 2, box.Y + (box.Height - 16 * s) / 2);
        g.ScaleTransform(s, s);

        // Coordinates sit on half-units so that at the real tray size (16 px) the strokes land on whole pixels.
        using var pen = new Pen(color, 1.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLine(pen, 4.5f, 1.5f, 4.5f, 5.5f);                   // antenna
        using (var body = RoundedRect(1.5f, 5.5f, 13f, 9f, 2f))    // body
            g.DrawPath(pen, body);

        if (crossed)
        {
            g.DrawLine(pen, 6f, 8f, 10f, 12f);
            g.DrawLine(pen, 10f, 8f, 6f, 12f);
        }
        else
        {
            const float x0 = 4.5f, x1 = 11.5f, y = 10f, thick = 2f;
            using var track = new Pen(Color.FromArgb(color.A * 32 / 100, color), thick) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(track, x0, y, x1, y);
            if (percent > 0)
            {
                using var fill = new Pen(barColor, thick) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(fill, x0, y, x0 + (x1 - x0) * Math.Min(percent, 100) / 100f, y);
            }
        }
        g.Restore(state);
    }

    /// <summary>Dark title bar, rounded corners and a subtle border on Windows 11. Ignored on older Windows.</summary>
    public static void StyleWindow(IntPtr handle, bool darkTitleBar = false)
    {
        int value = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(handle, 33, ref value, sizeof(int));
        value = Border.R | Border.G << 8 | Border.B << 16;
        DwmSetWindowAttribute(handle, 34, ref value, sizeof(int));
        if (darkTitleBar) { value = 1; DwmSetWindowAttribute(handle, 20, ref value, sizeof(int)); }
    }

    static bool FontExists(string name)
    {
        using var font = new Font(name, 10f);
        return string.Equals(font.Name, name, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>The flyout above the tray: one vertical strip per radio, side by side.</summary>
sealed class VolumePanel : Form, IMessageFilter
{
    const int WheelStepPercent = 2;

    readonly Label _empty = new();
    List<Strip> _strips = new();
    Point _anchor;
    bool _layingOut;

    public VolumePanel()
    {
        // Sizes are computed from the window's DPI in Relayout, so strips added later come out right too.
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        Text = "Radio volume";

        _empty.Text = "No radios set up.\n\nRight-click the tray icon and choose Add radio.";
        _empty.ForeColor = Theme.SubText;
        _empty.TextAlign = ContentAlignment.MiddleCenter;
        _empty.Dock = DockStyle.Fill;
        Controls.Add(_empty);

        Relayout();
        Application.AddMessageFilter(this);
    }

    float Scale96 => DeviceDpi / 96f;

    // Keep the flyout out of Alt+Tab.
    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x80; return p; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.StyleWindow(Handle);
        Relayout();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Relayout();
    }

    /// <summary>Replaces the strips shown. The caller owns the strips and disposes the old ones.</summary>
    public void SetStrips(List<Strip> strips)
    {
        SuspendLayout();
        foreach (var old in _strips) Controls.Remove(old);
        _strips = strips;
        foreach (var s in _strips) Controls.Add(s);
        ResumeLayout();
        Relayout();
        if (Visible && _strips.Count > 0) _strips[0].Slider.Focus();
    }

    void Relayout()
    {
        if (_layingOut) return;
        _layingOut = true;
        float scale = Scale96;
        if (_strips.Count == 0)
        {
            _empty.Visible = true;
            _empty.Font = new Font("Segoe UI", 12f * scale, GraphicsUnit.Pixel);
            Size = new Size((int)(210 * scale), (int)(120 * scale)); // borderless: window size is client size
        }
        else
        {
            _empty.Visible = false;
            int x = 0;
            for (int i = 0; i < _strips.Count; i++)
            {
                var s = _strips[i];
                s.ApplyScale(scale);
                s.ShowDivider = i > 0;
                s.Location = new Point(x, 0);
                x += s.Width;
            }
            Size = new Size(x, _strips[0].Height);
        }
        _layingOut = false;
        if (Visible) Reposition();
    }

    /// <summary>Opens the panel just above the taskbar, centred on the pointer (which is on the tray icon).</summary>
    public void ShowAbove(Point pointer)
    {
        _anchor = pointer;
        Reposition();
        Show();
        Activate();
        if (_strips.Count > 0) _strips[0].Slider.Focus();
    }

    void Reposition()
    {
        var area = Screen.FromPoint(_anchor).WorkingArea;
        int x = Math.Clamp(_anchor.X - Width / 2, area.Left + 8, Math.Max(area.Left + 8, area.Right - Width - 8));
        Location = new Point(x, area.Bottom - Height - 8);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; }
        else if (e.KeyCode == Keys.M)
        {
            (_strips.FirstOrDefault(s => s.Slider.Focused) ?? _strips.FirstOrDefault())?.ToggleMute();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    /// <summary>The mouse wheel changes the level of whichever strip the pointer is over, with no click needed.</summary>
    public bool PreFilterMessage(ref Message m)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        if (m.Msg != WM_MOUSEWHEEL || !Visible) return false;
        var pointer = Cursor.Position;
        if (!Bounds.Contains(pointer)) return false;
        var local = PointToClient(pointer);
        var strip = _strips.FirstOrDefault(s => s.Bounds.Contains(local));
        int delta = (short)((long)m.WParam >> 16);
        if (strip != null && delta != 0) strip.Slider.Step(Math.Sign(delta) * WheelStepPercent);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Application.RemoveMessageFilter(this);
        base.Dispose(disposing);
    }
}

/// <summary>
/// One radio's channel strip: radio mark, name, slider with level meter, percent, mute, and a gear that
/// opens this radio's own menu.
/// </summary>
sealed class Strip : Control
{
    // Layout at 100% scaling; ApplyScale multiplies it up.
    const int DesignWidth = 112, DesignHeight = 302;

    readonly RadioLogo _logo = new();
    readonly Label _name = new();
    readonly Slider _slider = new();
    readonly MeterBar _meter = new();
    readonly Label _percent = new();
    readonly GlyphButton _mute = new();
    readonly GlyphButton _gear = new();
    readonly ToolTip _tips = new();
    bool _connected, _muted, _divider;
    float _scale;

    public event Action<float>? VolumeChanged;
    public event Action<bool>? MuteChanged;
    public event Action? MenuRequested;

    public Strip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.ContainerControl, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Back;
        ForeColor = Theme.Text;

        _name.ForeColor = Theme.SubText;
        _name.TextAlign = ContentAlignment.MiddleCenter;
        _name.AutoEllipsis = true;
        _name.UseMnemonic = false;

        _slider.UserChanged += v =>
        {
            _percent.Text = v + "%";
            VolumeChanged?.Invoke(v / 100f);
        };

        _percent.TextAlign = ContentAlignment.MiddleCenter;

        _mute.Click += (_, _) => ToggleMute();
        _gear.Glyph = Theme.SettingsGlyph;
        _gear.Click += (_, _) => MenuRequested?.Invoke();
        _tips.SetToolTip(_gear, "Settings for this radio");

        Controls.AddRange(new Control[] { _logo, _name, _slider, _meter, _percent, _mute, _gear });
        ApplyScale(1f);
    }

    public Slider Slider => _slider;

    /// <summary>Draws a thin line down the left edge, separating this strip from the one before it.</summary>
    public bool ShowDivider
    {
        get => _divider;
        set { if (value != _divider) { _divider = value; Invalidate(); } }
    }

    public void ApplyScale(float scale)
    {
        if (scale == _scale) return;
        _scale = scale;
        int S(float v) => (int)Math.Round(v * scale);

        Size = new Size(S(DesignWidth), S(DesignHeight));
        _logo.SetBounds(S(41), S(8), S(30), S(30));
        _name.SetBounds(S(4), S(39), S(104), S(18));
        _slider.SetBounds(S(29), S(60), S(40), S(158));
        _meter.SetBounds(S(75), S(71), S(5), S(136));
        _percent.SetBounds(S(4), S(220), S(104), S(28));
        _mute.SetBounds(S(14), S(254), S(40), S(40));
        _gear.SetBounds(S(58), S(254), S(40), S(40));

        // Pixel-sized fonts so the text follows the same scale as everything else.
        _name.Font = new Font("Segoe UI", 12f * scale, GraphicsUnit.Pixel);
        _percent.Font = new Font("Segoe UI Semibold", 16f * scale, GraphicsUnit.Pixel);
    }

    public void ShowState(bool connected, string name, string deviceName, float volume, bool muted, float peak)
    {
        _connected = connected;
        _muted = muted;
        if (_name.Text != name) _name.Text = name;
        // The device's Windows name is long; it lives in the tooltip of the mark and the name.
        if (_tips.GetToolTip(_logo) != deviceName) { _tips.SetToolTip(_logo, deviceName); _tips.SetToolTip(_name, deviceName); }

        _slider.Enabled = connected;
        _slider.Dimmed = muted;
        int v = Math.Clamp((int)Math.Round(volume * 100), 0, 100);
        // Leave the slider alone while the user is dragging it.
        if (!_slider.Dragging)
        {
            _slider.Value = v;
            string text = connected ? v + "%" : "--";
            if (_percent.Text != text) _percent.Text = text;
        }
        _percent.ForeColor = connected && !muted ? Theme.Text : Theme.SubText;
        _name.ForeColor = connected ? Theme.SubText : Theme.Track;
        _mute.Glyph = Theme.VolumeGlyph(connected, muted, v);
        _mute.Enabled = connected;
        string tip = muted ? "Unmute" : "Mute";
        if (_tips.GetToolTip(_mute) != tip) _tips.SetToolTip(_mute, tip);
        _meter.SetPeak(connected && !muted ? peak : 0);
        _logo.SetState(connected, muted, v);
    }

    public void ToggleMute()
    {
        if (_connected) MuteChanged?.Invoke(!_muted);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        if (!_divider) return;
        using var pen = new Pen(Theme.Border);
        int inset = (int)(14 * _scale);
        e.Graphics.DrawLine(pen, 0, inset, 0, Height - inset);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tips.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>A small dark dialog asking for one line of text. Returns null when cancelled or left empty.</summary>
static class PromptDialog
{
    public static string? Ask(string title, string initial)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ShowIcon = false,
            TopMost = true,
            StartPosition = FormStartPosition.Manual,
            AutoScaleDimensions = new SizeF(96F, 96F),
            AutoScaleMode = AutoScaleMode.Dpi,
            Font = new Font("Segoe UI", 9F),
            BackColor = Theme.Back,
            ForeColor = Theme.Text,
            ClientSize = new Size(284, 88),
        };
        var box = new TextBox
        {
            Text = initial,
            MaxLength = 24,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.Field,
            ForeColor = Theme.Text,
        };
        box.SetBounds(14, 14, 256, 23);
        var ok = MakeButton("OK", DialogResult.OK);
        ok.SetBounds(112, 50, 76, 26);
        var cancel = MakeButton("Cancel", DialogResult.Cancel);
        cancel.SetBounds(194, 50, 76, 26);
        form.Controls.AddRange(new Control[] { box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.HandleCreated += (_, _) => Theme.StyleWindow(form.Handle, darkTitleBar: true);
        form.Shown += (_, _) => { form.Activate(); box.Focus(); box.SelectAll(); };

        // Near the pointer, kept on screen.
        var pointer = Cursor.Position;
        var area = Screen.FromPoint(pointer).WorkingArea;
        form.Location = new Point(
            Math.Clamp(pointer.X - form.Width / 2, area.Left + 8, Math.Max(area.Left + 8, area.Right - form.Width - 8)),
            Math.Clamp(pointer.Y - form.Height - 24, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - form.Height - 8)));

        if (form.ShowDialog() != DialogResult.OK) return null;
        string text = box.Text.Trim();
        return text.Length > 0 ? text : null;
    }

    static Button MakeButton(string text, DialogResult result)
    {
        var b = new Button
        {
            Text = text,
            DialogResult = result,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Hover,
            ForeColor = Theme.Text,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderColor = Theme.Border;
        b.FlatAppearance.MouseOverBackColor = Theme.Thumb;
        return b;
    }
}

/// <summary>The radio mark at the top of a strip, mirroring that radio's level and mute state.</summary>
sealed class RadioLogo : Control
{
    bool _connected, _muted;
    int _percent;

    public RadioLogo()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Back;
    }

    public void SetState(bool connected, bool muted, int percent)
    {
        if (connected == _connected && muted == _muted && percent == _percent) return;
        _connected = connected; _muted = muted; _percent = percent;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var color = _connected ? Theme.Text : Theme.Track;
        Theme.DrawRadio(e.Graphics, ClientRectangle, color, Theme.Accent, _percent, !_connected || _muted);
    }
}

/// <summary>Vertical slider, 0 at the bottom and 100 at the top, drawn in the Windows 11 style.</summary>
sealed class Slider : Control
{
    int _value;
    bool _dragging, _hover, _dimmed;

    /// <summary>Raised only when the user moves the slider (mouse, wheel or keys), never for programmatic updates.</summary>
    public event Action<int>? UserChanged;

    public Slider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        BackColor = Theme.Back;
    }

    public bool Dragging => _dragging;

    public int Value
    {
        get => _value;
        set { value = Math.Clamp(value, 0, 100); if (value != _value) { _value = value; Invalidate(); } }
    }

    /// <summary>Greys the filled part, used while muted.</summary>
    public bool Dimmed
    {
        get => _dimmed;
        set { if (value != _dimmed) { _dimmed = value; Invalidate(); } }
    }

    public void Step(int percent)
    {
        if (!Enabled) return;
        int before = _value;
        Value = _value + percent;
        if (_value != before) UserChanged?.Invoke(_value);
    }

    float ThumbRadius => Width * 0.25f;
    float Top0 => ThumbRadius + 1;                 // y of 100%
    float Bottom0 => Height - ThumbRadius - 1;     // y of 0%

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        float cx = Width / 2f, r = ThumbRadius;
        float y = Bottom0 - (Bottom0 - Top0) * _value / 100f;
        float thickness = Math.Max(4f, Width / 10f);
        bool live = Enabled && !_dimmed;

        using (var track = new Pen(Enabled ? Theme.Track : Theme.MeterBack, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(track, cx, Top0, cx, Bottom0);
        if (Enabled && _value > 0)
            using (var fill = new Pen(live ? Theme.Accent : Theme.Track, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(fill, cx, y, cx, Bottom0);

        if (!Enabled) return;
        using var outer = new SolidBrush(Theme.Thumb);
        g.FillEllipse(outer, cx - r, y - r, 2 * r, 2 * r);
        float inner = r * (_dragging ? 0.48f : _hover ? 0.68f : 0.56f);
        using var dot = new SolidBrush(live ? Theme.Accent : Theme.Track);
        g.FillEllipse(dot, cx - inner, y - inner, 2 * inner, 2 * inner);

        if (Focused && ShowFocusCues)
        {
            using var ring = new Pen(Theme.Text, 1f);
            g.DrawEllipse(ring, cx - r - 1.5f, y - r - 1.5f, 2 * r + 3, 2 * r + 3);
        }
    }

    void SetFromY(int y)
    {
        int v = (int)Math.Round((Bottom0 - y) / (Bottom0 - Top0) * 100f);
        int before = _value;
        Value = v;
        if (_value != before) UserChanged?.Invoke(_value);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        _dragging = true;
        SetFromY(e.Y);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) SetFromY(e.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging) { _dragging = false; Invalidate(); }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Up: case Keys.Right: Step(1); break;
            case Keys.Down: case Keys.Left: Step(-1); break;
            case Keys.PageUp: Step(10); break;
            case Keys.PageDown: Step(-10); break;
            case Keys.Home: Step(100); break;
            case Keys.End: Step(-100); break;
        }
    }
}

/// <summary>Flat square button showing one icon-font glyph, with a rounded hover background.</summary>
sealed class GlyphButton : Control
{
    string _glyph = "";
    bool _hover, _pressed;

    public GlyphButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false); // keyboard focus stays on the slider
        BackColor = Theme.Back;
    }

    public string Glyph
    {
        get => _glyph;
        set { if (value != _glyph) { _glyph = value; Invalidate(); } }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(BackColor);

        if (Enabled && (_hover || _pressed))
        {
            using var path = Theme.RoundedRect(0.5f, 0.5f, Width - 1, Height - 1, Width * 0.15f);
            using var back = new SolidBrush(_pressed ? Theme.Thumb : Theme.Hover);
            g.FillPath(back, path);
        }

        using var font = new Font(Theme.GlyphFont, Height * 0.45f, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Enabled ? Theme.Text : Theme.Track);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(_glyph, font, brush, new RectangleF(0, 0, Width, Height), format);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
}

/// <summary>Vertical peak level bar on a dB scale (-60 dB at the bottom, 0 dB at the top) with a slow fall-back.</summary>
sealed class MeterBar : Control
{
    float _shown;

    public MeterBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
    }

    public void SetPeak(float peak)
    {
        float db = peak <= 0.001f ? -60f : 20f * MathF.Log10(peak);
        float target = Math.Clamp((db + 60f) / 60f, 0f, 1f);
        float next = target > _shown ? target : Math.Max(target, _shown - 0.04f);
        if (Math.Abs(next - _shown) < 0.001f) return;
        _shown = next;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.MeterBack);
        int h = (int)(Height * _shown);
        if (h <= 0) return;
        var color = _shown > 0.95f ? Color.FromArgb(232, 80, 80)
            : _shown > 0.8f ? Color.FromArgb(236, 180, 50)
            : Color.FromArgb(80, 190, 110);
        using var brush = new SolidBrush(color);
        e.Graphics.FillRectangle(brush, 0, Height - h, Width, h);
    }
}
