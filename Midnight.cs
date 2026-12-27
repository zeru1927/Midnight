// Midnight: press a hotkey to dim the side monitors, press it again to undo.
// It draws a black, click-through, see-through window over each chosen monitor.
// Rebuild with build.cmd (uses the C# compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Midnight")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Native
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    // Needed so overlays cover the full monitor when displays use different scaling.
    public static void UseRealPixels()
    {
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
        catch (EntryPointNotFoundException) { }
        SetProcessDPIAware();
    }
}

class Overlay : Form
{
    readonly Rectangle area;
    readonly Stopwatch sinceCursor = new Stopwatch();

    public Overlay(Rectangle area, int brightness)
    {
        this.area = area;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        Bounds = area;
        SetBrightness(brightness);
    }

    // Screens are gamma encoded: letting 10% of the *signal* through would look almost black.
    // This lets through 10% of the *light*.
    public void SetBrightness(int percent)
    {
        Opacity = 1.0 - Math.Pow(percent / 100.0, 1 / 2.2);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            // TOPMOST | TRANSPARENT (clicks pass through) | TOOLWINDOW (not in Alt+Tab) | LAYERED | NOACTIVATE
            p.ExStyle |= 0x8 | 0x20 | 0x80 | 0x80000 | 0x8000000;
            return p;
        }
    }

    // Moving the cursor on this monitor wakes it; it dims again once the cursor
    // has not moved here for the given time.
    public void Track(Point cursor, bool moved, int seconds)
    {
        if (moved && area.Contains(cursor))
        {
            sinceCursor.Restart();
            if (Visible) Hide();
        }
        else if (!Visible && sinceCursor.Elapsed.TotalSeconds >= seconds)
        {
            Show();
            KeepOnTop();
        }
    }

    public void KeepOnTop()
    {
        if (!Visible) return;
        const uint noActivate = 0x10;
        Native.SetWindowPos(Handle, new IntPtr(-1), area.X, area.Y, area.Width, area.Height, noActivate);
    }
}

class Settings
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Midnight");
    static readonly string FilePath = Path.Combine(Folder, "settings.txt");
    public bool FirstRun;
    public string Hotkey = "Ctrl+Alt+D";
    public int Brightness = 10;
    public bool WakeOnCursor = true;
    public int WakeSeconds = 30;
    public readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static Settings Load()
    {
        Settings s = new Settings();
        if (!File.Exists(FilePath)) { s.FirstRun = true; return s; }
        foreach (string line in File.ReadAllLines(FilePath))
        {
            int eq = line.IndexOf('=');
            if (eq < 0 || line.StartsWith("#")) continue;
            string name = line.Substring(0, eq).Trim().ToLowerInvariant();
            string value = line.Substring(eq + 1).Trim();
            int n;
            if (name == "hotkey") s.Hotkey = value;
            else if (name == "brightness" && int.TryParse(value, out n)) s.Brightness = Math.Max(1, Math.Min(100, n));
            else if (name == "wakeoncursor") s.WakeOnCursor = value != "0";
            else if (name == "wakeseconds" && int.TryParse(value, out n)) s.WakeSeconds = Math.Max(1, Math.Min(3600, n));
            else if (name == "skip")
                foreach (string d in value.Split(new[] { ',' }))
                    if (d.Trim() != "") s.Skip.Add(d.Trim());
        }
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllLines(FilePath, new[] {
            "hotkey=" + Hotkey,
            "brightness=" + Brightness,
            "wakeoncursor=" + (WakeOnCursor ? "1" : "0"),
            "wakeseconds=" + WakeSeconds,
            "skip=" + string.Join(",", Skip)
        });
    }
}

class HotkeyWindow : NativeWindow, IDisposable
{
    public static readonly int ShowSettings = Native.RegisterWindowMessage("Midnight.ShowSettings");
    public event Action Pressed;
    public event Action SettingsRequested;
    public HotkeyWindow() { CreateParams p = new CreateParams(); p.Caption = "Midnight hotkey"; CreateHandle(p); }

    public void Unregister() { Native.UnregisterHotKey(Handle, 1); }

    public bool Register(string text)
    {
        Unregister();
        uint modifiers = 0x4000; // do not repeat while held down
        Keys key = Keys.None;
        foreach (string raw in text.Split(new[] { '+' }))
        {
            string part = raw.Trim().ToLowerInvariant();
            if (part == "ctrl") modifiers |= 2;
            else if (part == "alt") modifiers |= 1;
            else if (part == "shift") modifiers |= 4;
            else if (part == "win") modifiers |= 8;
            else if (part.Length == 1 && char.IsDigit(part[0])) key = (Keys)part[0];
            else if (!Enum.TryParse(part, true, out key)) return false;
        }
        return key != Keys.None && Native.RegisterHotKey(Handle, 1, modifiers, (uint)key);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312 && Pressed != null) Pressed();
        if (m.Msg == ShowSettings && SettingsRequested != null) SettingsRequested();
        base.WndProc(ref m);
    }

    public void Dispose() { Unregister(); DestroyHandle(); }
}

class SettingsWindow : Form
{
    static readonly Color Purple = Color.FromArgb(0x9b, 0x3d, 0xff), Violet = Color.FromArgb(0x7b, 0x5c, 0xff), Blue = Color.FromArgb(0x00, 0xb4, 0xff);
    static readonly Color TextColor = Color.FromArgb(0xf3, 0xf4, 0xfb), Muted = Color.FromArgb(0xa9, 0xae, 0xc8);
    const int W = 420, Pad = 28;
    static readonly PrivateFontCollection fonts = LoadFont();

    readonly MidnightApp app;
    readonly List<KeyValuePair<RectangleF, Action>> buttons = new List<KeyValuePair<RectangleF, Action>>();
    readonly Font title = new Font(fonts.Families[0], 46, FontStyle.Bold | FontStyle.Italic, GraphicsUnit.Pixel);
    readonly Font heading = new Font(fonts.Families[0], 17, FontStyle.Bold | FontStyle.Italic, GraphicsUnit.Pixel);
    readonly Font body = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
    readonly Font small = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
    RectangleF slider;
    PointF mouse;
    float scale = 1;
    bool dragging, capturing;
    string hotkeyError = "";

    public SettingsWindow(MidnightApp app)
    {
        this.app = app;
        Text = "Midnight";
        Icon = app.AppIcon;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        MaximizeBox = false;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(6, 7, 13);
        try { scale = Native.GetDpiForWindow(Handle) / 96f; } catch (EntryPointNotFoundException) { }
        Fit();
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        int round = 2; // rounded corners on Windows 11, ignored elsewhere
        try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (DllNotFoundException) { }
    }

    static PrivateFontCollection LoadFont()
    {
        PrivateFontCollection c = new PrivateFontCollection();
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("font"))
        {
            byte[] data = new byte[s.Length];
            s.Read(data, 0, data.Length);
            IntPtr memory = Marshal.AllocCoTaskMem(data.Length); // must live as long as the font
            Marshal.Copy(data, 0, memory, data.Length);
            c.AddMemoryFont(memory, data.Length);
        }
        return c;
    }

    void Fit()
    {
        int height = 504 + 38 * Screen.AllScreens.Length;
        ClientSize = new Size((int)(W * scale), (int)(height * scale));
    }

    public void Sync() { Fit(); Invalidate(); }

    // ---- drawing (all in unscaled units) ----

    static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = radius * 2;
        GraphicsPath p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static LinearGradientBrush Ombre(RectangleF r)
    {
        r.Inflate(1, 1);
        LinearGradientBrush b = new LinearGradientBrush(r, Purple, Blue, LinearGradientMode.Horizontal);
        ColorBlend blend = new ColorBlend(3);
        blend.Colors = new[] { Purple, Violet, Blue };
        blend.Positions = new[] { 0f, .5f, 1f };
        b.InterpolationColors = blend;
        return b;
    }

    static void Fill(Graphics g, RectangleF r, float radius, Brush brush)
    {
        using (GraphicsPath p = Round(r, radius)) g.FillPath(brush, p);
    }

    void Panel(Graphics g, RectangleF r, Action click)
    {
        bool hot = click != null && r.Contains(mouse);
        using (Brush b = new SolidBrush(Color.FromArgb(hot ? 34 : 18, 255, 255, 255))) Fill(g, r, 11, b);
        using (GraphicsPath p = Round(r, 11)) using (Pen pen = new Pen(Color.FromArgb(34, 255, 255, 255))) g.DrawPath(pen, p);
        if (click != null) buttons.Add(new KeyValuePair<RectangleF, Action>(r, click));
    }

    static void Text_(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment align)
    {
        using (Brush b = new SolidBrush(c))
        using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
        {
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(s, f, b, r, sf);
        }
    }

    static void Switch(Graphics g, float right, float middle, bool on)
    {
        RectangleF r = new RectangleF(right - 38, middle - 10, 38, 20);
        if (on) using (Brush b = Ombre(r)) Fill(g, r, 10, b);
        else using (Brush b = new SolidBrush(Color.FromArgb(50, 255, 255, 255))) Fill(g, r, 10, b);
        g.FillEllipse(Brushes.White, on ? r.Right - 17 : r.X + 3, r.Y + 3, 14, 14);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        g.ScaleTransform(scale, scale);
        buttons.Clear();
        float h = ClientSize.Height / scale, inner = W - 2 * Pad;

        RectangleF all = new RectangleF(0, 0, W, h);
        using (LinearGradientBrush b = new LinearGradientBrush(all, Color.FromArgb(0x35, 0x12, 0x68), Color.FromArgb(0x06, 0x2c, 0x5e), 60f)) g.FillRectangle(b, all);
        using (Brush b = Ombre(all)) g.FillRectangle(b, 0, 0, W, 3);

        RectangleF close = new RectangleF(W - 42, 14, 28, 28);
        if (close.Contains(mouse)) using (Brush b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) Fill(g, close, 8, b);
        using (Pen p = new Pen(Muted, 1.6f))
        {
            g.DrawLine(p, close.X + 9, close.Y + 9, close.Right - 9, close.Bottom - 9);
            g.DrawLine(p, close.Right - 9, close.Y + 9, close.X + 9, close.Bottom - 9);
        }
        buttons.Add(new KeyValuePair<RectangleF, Action>(close, Close));

        using (GraphicsPath p = new GraphicsPath())
        {
            p.AddString("Midnight", title.FontFamily, (int)title.Style, title.Size, new PointF(0, 0), StringFormat.GenericTypographic);
            RectangleF size = p.GetBounds();
            using (Matrix m = new Matrix()) { m.Translate(Pad - size.X, 34 - size.Y); p.Transform(m); }
            for (int glow = 14; glow > 0; glow -= 3)
                using (Pen pen = new Pen(Color.FromArgb(14, Violet), glow)) { pen.LineJoin = LineJoin.Round; g.DrawPath(pen, p); }
            using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(Pad - 1, 0, size.Width + 2, 100), Color.FromArgb(0xd0, 0x8c, 0xff), Color.FromArgb(0x4d, 0xd2, 0xff), LinearGradientMode.Horizontal)) g.FillPath(b, p);
        }

        float y = 100;
        RectangleF main = new RectangleF(Pad, y, inner, 46);
        using (Brush b = Ombre(main)) Fill(g, main, 13, b);
        if (main.Contains(mouse)) using (Brush b = new SolidBrush(Color.FromArgb(28, 255, 255, 255))) Fill(g, main, 13, b);
        Text_(g, app.Dimmed ? "Undim monitors" : "Dim monitors", heading, Color.White, main, StringAlignment.Center);
        buttons.Add(new KeyValuePair<RectangleF, Action>(main, app.Toggle));

        y = 166;
        Text_(g, "Brightness", heading, TextColor, new RectangleF(Pad, y, 200, 24), StringAlignment.Near);
        Text_(g, app.Settings.Brightness + "%", heading, TextColor, new RectangleF(W - Pad - 100, y, 100, 24), StringAlignment.Far);
        slider = new RectangleF(Pad + 9, y + 40, inner - 18, 6);
        using (Brush b = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) Fill(g, slider, 3, b);
        float x = slider.X + slider.Width * (app.Settings.Brightness - 1) / 99f;
        using (Brush b = Ombre(slider)) Fill(g, new RectangleF(slider.X, slider.Y, Math.Max(6, x - slider.X), 6), 3, b);
        using (Brush b = new SolidBrush(Color.FromArgb(70, Violet))) g.FillEllipse(b, x - 14, slider.Y - 11, 28, 28);
        g.FillEllipse(Brushes.White, x - 9, slider.Y - 6, 18, 18);

        y = 236;
        Text_(g, "Hotkey", heading, TextColor, new RectangleF(Pad, y, 120, 24), StringAlignment.Near);
        Text_(g, hotkeyError, small, Color.FromArgb(0xff, 0xb5, 0x47), new RectangleF(Pad + 80, y, inner - 80, 24), StringAlignment.Far);
        RectangleF box = new RectangleF(Pad, y + 30, inner, 38);
        Panel(g, box, StartCapture);
        if (capturing) using (GraphicsPath p = Round(box, 11)) using (Brush b = Ombre(box)) using (Pen pen = new Pen(b, 2)) g.DrawPath(pen, p);
        RectangleF label = RectangleF.Inflate(box, -14, 0);
        Text_(g, capturing ? "Press the new keys (Esc cancels)" : app.Settings.Hotkey.Replace("+", " + "), body, TextColor, label, StringAlignment.Near);
        if (!capturing) Text_(g, "Change", small, Muted, label, StringAlignment.Far);

        y = 322;
        Text_(g, "Monitors to dim", heading, TextColor, new RectangleF(Pad, y, inner, 24), StringAlignment.Near);
        y += 30;
        foreach (Screen s in MidnightApp.OrderedScreens())
        {
            string id = s.DeviceName;
            RectangleF row = new RectangleF(Pad, y, inner, 33);
            Panel(g, row, s.Primary ? (Action)null : delegate { app.ToggleMonitor(id); });
            RectangleF t = RectangleF.Inflate(row, -14, 0);
            Text_(g, MidnightApp.Describe(s), body, s.Primary ? Muted : TextColor, t, StringAlignment.Near);
            if (s.Primary) Text_(g, "always bright", small, Muted, t, StringAlignment.Far);
            else Switch(g, t.Right, y + 16.5f, !app.Settings.Skip.Contains(id));
            y += 38;
        }

        y += 14;
        RectangleF wake = new RectangleF(Pad, y, inner, 38);
        Panel(g, wake, delegate { app.Settings.WakeOnCursor = !app.Settings.WakeOnCursor; app.Changed(); });
        RectangleF k = RectangleF.Inflate(wake, -14, 0);
        Text_(g, "Wake on cursor for " + app.Settings.WakeSeconds + " seconds", body, TextColor, k, StringAlignment.Near);
        Switch(g, k.Right, y + 19, app.Settings.WakeOnCursor);

        y += 44;
        RectangleF auto = new RectangleF(Pad, y, inner, 38);
        Panel(g, auto, delegate { app.AutoStart = !app.AutoStart; Invalidate(); });
        RectangleF a = RectangleF.Inflate(auto, -14, 0);
        Text_(g, "Start with Windows", body, TextColor, a, StringAlignment.Near);
        Switch(g, a.Right, y + 19, app.AutoStart);
        Text_(g, "Closing this window keeps Midnight in the tray.", small, Muted, new RectangleF(Pad, y + 44, inner, 22), StringAlignment.Center);
    }

    // ---- input ----

    PointF Unscaled(MouseEventArgs e) { return new PointF(e.X / scale, e.Y / scale); }

    void Slide(float x)
    {
        float t = Math.Max(0, Math.Min(1, (x - slider.X) / slider.Width));
        app.PreviewBrightness(1 + (int)Math.Round(t * 99));
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        PointF p = Unscaled(e);
        if (capturing) EndCapture();
        if (RectangleF.Inflate(slider, 12, 14).Contains(p)) { dragging = true; Slide(p.X); return; }
        foreach (KeyValuePair<RectangleF, Action> b in buttons)
            if (b.Key.Contains(p)) { b.Value(); return; }
        if (p.Y < 95) { Native.ReleaseCapture(); Native.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero); } // drag the window
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = Unscaled(e);
        if (dragging) { Slide(mouse.X); return; }
        bool hand = RectangleF.Inflate(slider, 12, 14).Contains(mouse);
        foreach (KeyValuePair<RectangleF, Action> b in buttons) hand |= b.Key.Contains(mouse);
        Cursor = hand ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); EndDrag(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); EndDrag(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); mouse = new PointF(-1, -1); Invalidate(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (capturing) EndCapture(); }
    protected override void OnFormClosed(FormClosedEventArgs e) { EndDrag(); if (capturing) EndCapture(); base.OnFormClosed(e); }

    void EndDrag()
    {
        if (!dragging) return;
        dragging = false;
        app.Changed();
    }

    void StartCapture() { capturing = true; hotkeyError = ""; app.SuspendHotkey(); Invalidate(); }
    void EndCapture() { capturing = false; app.ResumeHotkey(); Invalidate(); }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (!capturing)
        {
            if (key == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
        if (keyData == Keys.Escape) { EndCapture(); return true; }
        if (key == Keys.ControlKey || key == Keys.Menu || key == Keys.ShiftKey || key == Keys.LWin || key == Keys.RWin) return true;

        bool safeAlone = (key >= Keys.F1 && key <= Keys.F24) || key == Keys.Pause || key == Keys.Scroll;
        if ((keyData & (Keys.Control | Keys.Alt)) == 0 && !safeAlone)
        {
            hotkeyError = "Include Ctrl or Alt, or use an F key";
            Invalidate();
            return true;
        }
        string text = ((keyData & Keys.Control) != 0 ? "Ctrl+" : "") + ((keyData & Keys.Alt) != 0 ? "Alt+" : "") + ((keyData & Keys.Shift) != 0 ? "Shift+" : "")
            + (key >= Keys.D0 && key <= Keys.D9 ? ((char)key).ToString() : key.ToString());
        hotkeyError = app.TryHotkey(text) ? "" : "Already used by another app";
        EndCapture();
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x2E0) // moved to a monitor with different scaling
        {
            scale = (m.WParam.ToInt64() & 0xffff) / 96f;
            Sync();
        }
    }
}

class MidnightApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public readonly Settings Settings = Settings.Load();
    public readonly Icon AppIcon;
    public bool Dimmed;
    readonly List<Overlay> overlays = new List<Overlay>();
    readonly HotkeyWindow hotkey = new HotkeyWindow();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    SettingsWindow window;
    bool previewing;
    string layout = "";
    Point cursor;
    int ticks;

    public MidnightApp()
    {
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon")) AppIcon = new Icon(s);
        tray.Icon = new Icon(AppIcon, SystemInformation.SmallIconSize);
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) { BuildMenu(); e.Cancel = false; };
        tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowSettings(); };
        tray.Visible = true;
        hotkey.Pressed += Toggle;
        hotkey.SettingsRequested += ShowSettings;
        if (!ResumeHotkey())
            tray.ShowBalloonTip(8000, "Hotkey unavailable", Settings.Hotkey + " is used by another app. Click the Midnight icon to choose another.", ToolTipIcon.Warning);
        else if (Settings.FirstRun)
            tray.ShowBalloonTip(5000, "Midnight is running", "Press " + Settings.Hotkey + " to dim your side monitors. Click the tray icon for settings.", ToolTipIcon.Info);
        if (Settings.FirstRun) Save();

        timer.Interval = 100;
        timer.Tick += delegate
        {
            Point now = Cursor.Position;
            if (Settings.WakeOnCursor && !previewing)
                foreach (Overlay o in overlays) o.Track(now, now != cursor, Settings.WakeSeconds);
            cursor = now;
            if (++ticks % 10 != 0) return;
            // Once a second: rebuild when monitors change (for example, a game switches resolution).
            if (Layout() != layout) Refresh();
            else foreach (Overlay o in overlays) o.KeepOnTop();
        };
    }

    // ---- monitors ----

    public static List<Screen> OrderedScreens()
    {
        List<Screen> list = new List<Screen>(Screen.AllScreens);
        list.Sort(delegate(Screen a, Screen b) { return a.Bounds.X != b.Bounds.X ? a.Bounds.X.CompareTo(b.Bounds.X) : a.Bounds.Y.CompareTo(b.Bounds.Y); });
        return list;
    }

    public static string Describe(Screen s)
    {
        Rectangle b = s.Bounds, main = Screen.PrimaryScreen.Bounds;
        string where = s.Primary ? "Main" : b.Right <= main.Left ? "Left" : b.Left >= main.Right ? "Right" : b.Bottom <= main.Top ? "Above" : "Below";
        return where + "  \u00b7  " + b.Width + " x " + b.Height;
    }

    static string Layout()
    {
        string s = "";
        foreach (Screen screen in Screen.AllScreens) s += screen.DeviceName + screen.Bounds + screen.Primary;
        return s;
    }

    // ---- dimming ----

    public void Toggle() { Dimmed = !Dimmed; Refresh(); }

    void Refresh()
    {
        foreach (Overlay o in overlays) o.Dispose();
        overlays.Clear();
        layout = Layout();
        cursor = Cursor.Position;
        timer.Enabled = Dimmed;
        if (Dimmed || previewing)
            foreach (Screen screen in Screen.AllScreens)
            {
                if (screen.Primary || Settings.Skip.Contains(screen.DeviceName)) continue;
                Overlay o = new Overlay(screen.Bounds, Settings.Brightness);
                overlays.Add(o);
                o.Show();
                o.KeepOnTop();
            }
        if (window != null) window.Sync();
    }

    // Shows the dimming on the side monitors while the slider is being dragged.
    public void PreviewBrightness(int percent)
    {
        Settings.Brightness = percent;
        if (!previewing) { previewing = true; Refresh(); }
        foreach (Overlay o in overlays) o.SetBrightness(percent);
    }

    public void ToggleMonitor(string id)
    {
        if (!Settings.Skip.Remove(id)) Settings.Skip.Add(id);
        Changed();
    }

    public void Changed() { previewing = false; Save(); Refresh(); }

    void Save()
    {
        try { Settings.Save(); }
        catch (Exception e) { tray.ShowBalloonTip(5000, "Could not save settings", e.Message, ToolTipIcon.Warning); }
    }

    // ---- hotkey ----

    public void SuspendHotkey() { hotkey.Unregister(); }

    public bool ResumeHotkey()
    {
        bool ok = hotkey.Register(Settings.Hotkey);
        tray.Text = "Midnight (" + (ok ? Settings.Hotkey : "hotkey unavailable") + ")";
        return ok;
    }

    public bool TryHotkey(string text)
    {
        if (!hotkey.Register(text)) return false;
        Settings.Hotkey = text;
        Save();
        return true;
    }

    // ---- tray, settings, startup ----

    void ShowSettings()
    {
        if (window == null)
        {
            window = new SettingsWindow(this);
            window.FormClosed += delegate { window = null; };
            window.Show();
        }
        window.Activate();
    }

    void BuildMenu()
    {
        ToolStripItemCollection items = tray.ContextMenuStrip.Items;
        items.Clear();
        items.Add((Dimmed ? "Undim" : "Dim") + "  (" + Settings.Hotkey + ")", null, delegate { Toggle(); });
        items.Add("Settings", null, delegate { ShowSettings(); });
        items.Add("Exit", null, delegate { ExitThread(); });
    }

    public bool AutoStart
    {
        get
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue("Midnight") != null;
        }
        set
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) key.SetValue("Midnight", "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue("Midnight", false);
        }
    }

    protected override void ExitThreadCore()
    {
        if (window != null) window.Close();
        Dimmed = false;
        Refresh();
        tray.Visible = false;
        hotkey.Dispose();
        base.ExitThreadCore();
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first;
        using (Mutex m = new Mutex(true, "Midnight.SingleInstance", out first))
        {
            if (!first)
            {
                // Already in the tray: ask that copy to open its settings.
                Native.PostMessage(new IntPtr(0xffff), HotkeyWindow.ShowSettings, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            Native.UseRealPixels();
            Application.EnableVisualStyles();
            Application.Run(new MidnightApp());
        }
    }
}
