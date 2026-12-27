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
    [DllImport("user32.dll")]
    static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(Point point, uint flags);

    // When the keyboard or mouse was last used. Says nothing about which key it was.
    public static uint LastInputTime()
    {
        LastInput info = new LastInput();
        info.Size = 8;
        return GetLastInputInfo(ref info) ? info.Time : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RawDevice { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RawDevice[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr input, uint command, byte[] data, ref uint size, uint headerSize);
    static readonly byte[] raw = new byte[256];

    // Sends WM_INPUT to the window for every mouse event, whichever app has focus. Mouse only, never the keyboard.
    public static void WatchMouse(IntPtr window, bool on)
    {
        RawDevice mouse = new RawDevice();
        mouse.Page = 1;
        mouse.Usage = 2;
        mouse.Flags = on ? 0x100u : 1u; // INPUTSINK or REMOVE
        mouse.Target = on ? window : IntPtr.Zero;
        RegisterRawInputDevices(new[] { mouse }, 1, (uint)Marshal.SizeOf(typeof(RawDevice)));
    }

    // True for a click or wheel turn, false for plain movement. Offsets are for x64.
    public static bool IsClickOrWheel(IntPtr input)
    {
        uint size = (uint)raw.Length;
        uint read = GetRawInputData(input, 0x10000003, raw, ref size, 24);
        return read != uint.MaxValue && read >= 32 && BitConverter.ToUInt32(raw, 0) == 0 && BitConverter.ToUInt16(raw, 28) != 0;
    }

    // The "Animation effects" switch in Windows settings.
    public static bool AnimationsEnabled()
    {
        int on = 1;
        return !SystemParametersInfo(0x1042, 0, ref on, 0) || on != 0;
    }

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
    public readonly IntPtr Monitor;
    byte alpha;
    readonly Stopwatch sinceCursor = new Stopwatch();

    public Overlay(Rectangle area, int brightness)
    {
        this.area = area;
        Monitor = Native.MonitorFromPoint(new Point(area.X + area.Width / 2, area.Y + area.Height / 2), 0);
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
        alpha = (byte)Math.Round(255 * (1.0 - Math.Pow(percent / 100.0, 1 / 2.2)));
        if (IsHandleCreated) ApplyAlpha();
    }

    // Not Form.Opacity: WinForms stops updating the window at exactly 1.0, which is the full black setting.
    void ApplyAlpha() { Native.SetLayeredWindowAttributes(Handle, 0, alpha, 2); }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyAlpha(); }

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

    // Using this monitor wakes it; it dims again once it has not been used for the given time.
    public void Track(Point cursor, bool mouseUsed, IntPtr typedOn, int seconds)
    {
        if (mouseUsed && Contains(cursor) || typedOn == Monitor)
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

    public bool Contains(Point p) { return area.Contains(p); }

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
    public int Brightness = 1;
    public bool FullBlack = true;
    public int Level { get { return FullBlack ? 0 : Brightness; } }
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
            else if (name == "brightness" && int.TryParse(value, out n))
            {
                s.Brightness = Math.Max(1, Math.Min(100, n));
                if (n == 0) s.FullBlack = true;
            }
            else if (name == "fullblack") s.FullBlack = value != "0";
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
            "fullblack=" + (FullBlack ? "1" : "0"),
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
    public event Action DisplayChanged;
    public bool Clicked; // a click or wheel turn since the timer last looked
    bool watching;

    public void WatchMouse(bool on)
    {
        if (on == watching) return;
        watching = on;
        Clicked = false;
        Native.WatchMouse(Handle, on);
    }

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
        if (m.Msg == 0x7E && DisplayChanged != null) DisplayChanged();
        if (m.Msg == 0xFF && Native.IsClickOrWheel(m.LParam)) Clicked = true;
        if (m.Msg == 0x312 && Pressed != null) Pressed();
        if (m.Msg == ShowSettings && SettingsRequested != null) SettingsRequested();
        base.WndProc(ref m);
    }

    public void Dispose() { WatchMouse(false); Unregister(); DestroyHandle(); }
}

class SettingsWindow : Form
{
    static readonly Color Purple = Color.FromArgb(0x9b, 0x3d, 0xff), Violet = Color.FromArgb(0x7b, 0x5c, 0xff), Blue = Color.FromArgb(0x00, 0xb4, 0xff);
    static readonly Color TextColor = Color.FromArgb(0xf3, 0xf4, 0xfb), Muted = Color.FromArgb(0xa9, 0xae, 0xc8);
    const int W = 420, Pad = 28, TitleRight = W - 46, TitleBottom = 96, MinWake = 5, MaxWake = 300;
    static readonly PrivateFontCollection fonts = LoadFont();

    readonly MidnightApp app;
    readonly List<KeyValuePair<RectangleF, Action>> buttons = new List<KeyValuePair<RectangleF, Action>>();
    readonly GraphicsPath title = TitlePath();
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly System.Windows.Forms.Timer animation = new System.Windows.Forms.Timer();
    readonly bool animated = Native.AnimationsEnabled();
    Font heading, body, small; // in real pixels, so text stays sharp at any display scaling
    RectangleF slider, wakeSlider;
    PointF mouse;
    int hovered = -1;
    Bitmap titleBack; // background and glow behind the moving colors, drawn once
    float scale = 1;
    bool dragging, draggingWake, capturing;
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
        MakeFonts();
        Fit();
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        int round = 2; // rounded corners on Windows 11, ignored elsewhere
        try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (DllNotFoundException) { }
        animation.Interval = 45;
        animation.Tick += delegate { Invalidate(new Rectangle(0, 0, (int)(TitleRight * scale), (int)(TitleBottom * scale))); };
    }

    void MakeFonts()
    {
        DisposeFonts();
        heading = new Font(fonts.Families[0], (float)Math.Round(18 * scale), FontStyle.Bold | FontStyle.Italic, GraphicsUnit.Pixel);
        body = new Font("Segoe UI", (float)Math.Round(14 * scale), GraphicsUnit.Pixel);
        small = new Font("Segoe UI", (float)Math.Round(12 * scale), GraphicsUnit.Pixel);
    }

    void DisposeFonts()
    {
        if (heading == null) return;
        heading.Dispose(); body.Dispose(); small.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { animation.Dispose(); title.Dispose(); DisposeFonts(); DropTitleBack(); BufferedGraphicsManager.Current.Invalidate(); }
        base.Dispose(disposing);
    }

    void DropTitleBack() { if (titleBack != null) titleBack.Dispose(); titleBack = null; }

    // Animate only while there is something to see.
    void UpdateAnimation() { animation.Enabled = animated && Visible && WindowState != FormWindowState.Minimized; }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); UpdateAnimation(); }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); UpdateAnimation(); }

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
        int height = 570 + 38 * Screen.AllScreens.Length + (app.Settings.WakeOnCursor ? 34 : 0);
        Size size = new Size((int)(W * scale), (int)(height * scale));
        if (size == ClientSize) return;
        DropTitleBack();
        ClientSize = size;
        // Reuse one paint buffer instead of allocating a new one for every frame.
        BufferedGraphicsManager.Current.MaximumBuffer = new Size(size.Width + 1, size.Height + 1);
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

    // Draws at whole device pixels, without the scale transform, so letters are not blurred.
    void Text_(Graphics g, string s, Font f, Color c, RectangleF u, StringAlignment align)
    {
        Rectangle r = Rectangle.Round(new RectangleF(u.X * scale, u.Y * scale, u.Width * scale, u.Height * scale));
        if (f != heading)
        {
            TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            if (align == StringAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
            if (align == StringAlignment.Far) flags |= TextFormatFlags.Right;
            TextRenderer.DrawText(g, s, f, r, c, flags);
            return;
        }
        // The embedded font is only known to GDI+.
        GraphicsState state = g.Save();
        g.ResetTransform();
        using (Brush b = new SolidBrush(c))
        using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
        {
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(s, f, b, r, sf);
        }
        g.Restore(state);
    }

    static void Slider(Graphics g, RectangleF r, float position, bool enabled)
    {
        float x = r.X + r.Width * Math.Max(0, Math.Min(1, position));
        using (Brush b = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) Fill(g, r, 3, b);
        if (!enabled)
        {
            using (Brush b = new SolidBrush(Color.FromArgb(0x6c, 0x6e, 0x8c))) g.FillEllipse(b, x - 9, r.Y - 6, 18, 18);
            return;
        }
        using (Brush b = Ombre(r)) Fill(g, new RectangleF(r.X, r.Y, Math.Max(6, x - r.X), 6), 3, b);
        using (Brush b = new SolidBrush(Color.FromArgb(70, Violet))) g.FillEllipse(b, x - 14, r.Y - 11, 28, 28);
        g.FillEllipse(Brushes.White, x - 9, r.Y - 6, 18, 18);
    }

    static string Duration(int seconds)
    {
        if (seconds < 60) return seconds + " s";
        return seconds / 60 + " min" + (seconds % 60 == 0 ? "" : " " + seconds % 60 + " s");
    }

    static GraphicsPath TitlePath()
    {
        GraphicsPath p = new GraphicsPath();
        p.AddString("Midnight", fonts.Families[0], (int)(FontStyle.Bold | FontStyle.Italic), 46, new PointF(0, 0), StringFormat.GenericTypographic);
        RectangleF size = p.GetBounds();
        using (Matrix m = new Matrix()) { m.Translate(Pad - size.X, 34 - size.Y); p.Transform(m); }
        return p;
    }

    // Colors and a light sweep move through the letters from left to right.
    void DrawTitle(Graphics g)
    {
        float t = animated ? (float)clock.Elapsed.TotalSeconds : 2;
        RectangleF r = title.GetBounds();

        using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0, 0, r.Width, 100), Purple, Blue, LinearGradientMode.Horizontal))
        {
            ColorBlend blend = new ColorBlend(3);
            blend.Colors = new[] { Color.FromArgb(0xd0, 0x7c, 0xff), Color.FromArgb(0x8a, 0x74, 0xff), Color.FromArgb(0x35, 0xd6, 0xff) };
            blend.Positions = new[] { 0f, .5f, 1f };
            b.InterpolationColors = blend;
            b.WrapMode = WrapMode.TileFlipX;
            b.TranslateTransform(r.X + t * 90 % (2 * r.Width), 0);
            g.FillPath(b, title);
        }

        float x = r.X - 80 + t % 3.2f / 1.2f * (r.Width + 80);
        if (animated && x < r.Right)
        {
            RectangleF band = new RectangleF(x, r.Y - 4, 70, r.Height + 8);
            using (LinearGradientBrush b = new LinearGradientBrush(RectangleF.Inflate(band, 1, 1), Color.White, Color.White, LinearGradientMode.Horizontal))
            {
                ColorBlend blend = new ColorBlend(3);
                blend.Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(235, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) };
                blend.Positions = new[] { 0f, .5f, 1f };
                b.InterpolationColors = blend;
                GraphicsState state = g.Save();
                g.SetClip(band, CombineMode.Intersect);
                g.FillPath(b, title);
                g.Restore(state);
            }
        }
    }

    static void Switch(Graphics g, float right, float middle, bool on)
    {
        RectangleF r = new RectangleF(right - 38, middle - 10, 38, 20);
        if (on) using (Brush b = Ombre(r)) Fill(g, r, 10, b);
        else using (Brush b = new SolidBrush(Color.FromArgb(50, 255, 255, 255))) Fill(g, r, 10, b);
        g.FillEllipse(Brushes.White, on ? r.Right - 17 : r.X + 3, r.Y + 3, 14, 14);
    }

    static void Background(Graphics g, float height)
    {
        RectangleF all = new RectangleF(0, 0, W, height);
        using (LinearGradientBrush b = new LinearGradientBrush(all, Color.FromArgb(0x35, 0x12, 0x68), Color.FromArgb(0x06, 0x2c, 0x5e), 60f)) g.FillRectangle(b, all);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        float h = ClientSize.Height / scale, inner = W - 2 * Pad;

        if (titleBack == null)
        {
            titleBack = new Bitmap((int)(TitleRight * scale), (int)(TitleBottom * scale), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics b = Graphics.FromImage(titleBack))
            {
                b.SmoothingMode = SmoothingMode.AntiAlias;
                b.ScaleTransform(scale, scale);
                Background(b, h);
                for (int glow = 17; glow > 0; glow -= 3)
                    using (Pen pen = new Pen(Color.FromArgb(17, Violet), glow)) { pen.LineJoin = LineJoin.Round; b.DrawPath(pen, title); }
            }
        }
        bool frame = e.ClipRectangle.Bottom <= titleBack.Height && e.ClipRectangle.Right <= titleBack.Width; // only an animation frame
        if (!frame) { g.ScaleTransform(scale, scale); Background(g, h); g.ResetTransform(); }
        g.DrawImage(titleBack, new Rectangle(0, 0, titleBack.Width, titleBack.Height), 0, 0, titleBack.Width, titleBack.Height, GraphicsUnit.Pixel);
        g.ScaleTransform(scale, scale);
        DrawTitle(g);
        if (frame) return;

        buttons.Clear();
        RectangleF close = new RectangleF(W - 42, 14, 28, 28);
        if (close.Contains(mouse)) using (Brush b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) Fill(g, close, 8, b);
        using (Pen p = new Pen(Muted, 1.6f))
        {
            g.DrawLine(p, close.X + 9, close.Y + 9, close.Right - 9, close.Bottom - 9);
            g.DrawLine(p, close.Right - 9, close.Y + 9, close.X + 9, close.Bottom - 9);
        }
        buttons.Add(new KeyValuePair<RectangleF, Action>(close, Close));

        float y = 100;
        RectangleF main = new RectangleF(Pad, y, inner, 46);
        using (Brush b = Ombre(main)) Fill(g, main, 13, b);
        if (main.Contains(mouse)) using (Brush b = new SolidBrush(Color.FromArgb(28, 255, 255, 255))) Fill(g, main, 13, b);
        Text_(g, app.Dimmed ? "Undim monitors" : "Dim monitors", heading, Color.White, main, StringAlignment.Center);
        buttons.Add(new KeyValuePair<RectangleF, Action>(main, app.Toggle));

        y = 166;
        Text_(g, "Brightness", heading, app.Settings.FullBlack ? Muted : TextColor, new RectangleF(Pad, y, 200, 24), StringAlignment.Near);
        Text_(g, app.Settings.Brightness + "%", heading, app.Settings.FullBlack ? Muted : TextColor, new RectangleF(W - Pad - 100, y, 100, 24), StringAlignment.Far);
        slider = new RectangleF(Pad + 9, y + 40, inner - 18, 6);
        Slider(g, slider, (app.Settings.Brightness - 1) / 99f, !app.Settings.FullBlack);
        RectangleF black = new RectangleF(Pad, 230, inner, 38);
        Panel(g, black, app.ToggleFullBlack);
        RectangleF bl = RectangleF.Inflate(black, -14, 0);
        Text_(g, "Full black screen", body, TextColor, bl, StringAlignment.Near);
        Switch(g, bl.Right, black.Y + 19, app.Settings.FullBlack);

        y = 286;
        Text_(g, "Hotkey", heading, TextColor, new RectangleF(Pad, y, 120, 24), StringAlignment.Near);
        Text_(g, hotkeyError, small, Color.FromArgb(0xff, 0xb5, 0x47), new RectangleF(Pad + 80, y, inner - 80, 24), StringAlignment.Far);
        RectangleF box = new RectangleF(Pad, y + 30, inner, 38);
        Panel(g, box, StartCapture);
        if (capturing) using (GraphicsPath p = Round(box, 11)) using (Brush b = Ombre(box)) using (Pen pen = new Pen(b, 2)) g.DrawPath(pen, p);
        RectangleF label = RectangleF.Inflate(box, -14, 0);
        Text_(g, capturing ? "Press the new keys (Esc cancels)" : app.Settings.Hotkey.Replace("+", " + "), body, TextColor, label, StringAlignment.Near);
        if (!capturing) Text_(g, "Change", small, Muted, label, StringAlignment.Far);

        y = 372;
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
        Text_(g, "Wake on activity", body, TextColor, k, StringAlignment.Near);
        Switch(g, k.Right, y + 19, app.Settings.WakeOnCursor);
        wakeSlider = RectangleF.Empty;
        if (app.Settings.WakeOnCursor)
        {
            Text_(g, Duration(app.Settings.WakeSeconds), body, TextColor, new RectangleF(k.X, k.Y, k.Width - 50, k.Height), StringAlignment.Far);
            wakeSlider = new RectangleF(Pad + 9, y + 55, inner - 18, 6);
            Slider(g, wakeSlider, (app.Settings.WakeSeconds - MinWake) / (float)(MaxWake - MinWake), true);
            y += 34;
        }

        y += 44;
        RectangleF auto = new RectangleF(Pad, y, inner, 38);
        Panel(g, auto, delegate { app.AutoStart = !app.AutoStart; Invalidate(); });
        RectangleF a = RectangleF.Inflate(auto, -14, 0);
        Text_(g, "Start with Windows", body, TextColor, a, StringAlignment.Near);
        Switch(g, a.Right, y + 19, app.AutoStart);
        Text_(g, "Closing this window keeps Midnight in the tray.", small, Muted, new RectangleF(Pad, y + 44, inner, 22), StringAlignment.Center);
        Text_(g, "Version " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3), small, Muted, new RectangleF(Pad, y + 64, inner, 20), StringAlignment.Center);
    }

    // ---- input ----

    PointF Unscaled(MouseEventArgs e) { return new PointF(e.X / scale, e.Y / scale); }

    void Slide(float x)
    {
        float t = Math.Max(0, Math.Min(1, (x - slider.X) / slider.Width));
        app.PreviewBrightness(1 + (int)Math.Round(t * 99));
        Invalidate();
    }

    void SlideWake(float x)
    {
        float t = Math.Max(0, Math.Min(1, (x - wakeSlider.X) / wakeSlider.Width));
        app.Settings.WakeSeconds = 5 * (int)Math.Round((MinWake + t * (MaxWake - MinWake)) / 5);
        Invalidate();
    }

    bool OnBrightness(PointF p) { return !app.Settings.FullBlack && RectangleF.Inflate(slider, 12, 14).Contains(p); }
    bool OnWakeSlider(PointF p) { return !wakeSlider.IsEmpty && RectangleF.Inflate(wakeSlider, 12, 14).Contains(p); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        PointF p = Unscaled(e);
        if (capturing) EndCapture();
        if (OnBrightness(p)) { dragging = true; Slide(p.X); return; }
        if (OnWakeSlider(p)) { draggingWake = true; SlideWake(p.X); return; }
        foreach (KeyValuePair<RectangleF, Action> b in buttons)
            if (b.Key.Contains(p)) { b.Value(); return; }
        if (p.Y < 95) { Native.ReleaseCapture(); Native.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero); } // drag the window
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = Unscaled(e);
        if (dragging) { Slide(mouse.X); return; }
        if (draggingWake) { SlideWake(mouse.X); return; }
        bool hand = OnBrightness(mouse) || OnWakeSlider(mouse);
        int over = -1;
        for (int i = 0; i < buttons.Count; i++) if (buttons[i].Key.Contains(mouse)) over = i;
        Cursor = hand || over >= 0 ? Cursors.Hand : Cursors.Default;
        if (over != hovered) { hovered = over; Invalidate(); } // repaint only when the highlight changes
    }

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); EndDrag(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); EndDrag(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); mouse = new PointF(-1, -1); hovered = -1; Invalidate(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (capturing) EndCapture(); }
    protected override void OnFormClosed(FormClosedEventArgs e) { EndDrag(); if (capturing) EndCapture(); base.OnFormClosed(e); }

    void EndDrag()
    {
        if (draggingWake) { draggingWake = false; app.Save(); }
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
            MakeFonts();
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
    readonly System.Windows.Forms.Timer displayTimer = new System.Windows.Forms.Timer();
    string layout = "";
    IntPtr foreground;
    Point cursor;
    int ticks, still;
    uint lastInput;
    readonly Stopwatch sinceRefresh = new Stopwatch();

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

        timer.Interval = 200;
        timer.Tick += delegate { Watch(); };

        // Rebuild when monitors change (for example, a game switches resolution), once Windows has settled.
        displayTimer.Interval = 700;
        displayTimer.Tick += delegate { displayTimer.Stop(); if (Layout() != layout) Refresh(); };
        hotkey.DisplayChanged += delegate { displayTimer.Stop(); displayTimer.Start(); };
        layout = Layout();
    }

    // Runs five times a second while dimmed, and not at all otherwise.
    void Watch()
    {
        Point now = Cursor.Position;
        IntPtr active = Native.GetForegroundWindow();
        if (Settings.WakeOnCursor && !previewing)
        {
            // The first second is ignored: it holds the release of the key or button that just dimmed the monitors.
            bool settled = sinceRefresh.ElapsedMilliseconds >= 1000;
            bool mouse = now != cursor || hotkey.Clicked;
            bool mouseUsed = now != cursor || hotkey.Clicked && settled;
            IntPtr focus = Native.MonitorFromWindow(active, 0);
            IntPtr typedOn = TypedOn(focus, mouse, settled);
            hotkey.Clicked = false;
            bool near = false;
            foreach (Overlay o in overlays)
            {
                o.Track(now, mouseUsed, typedOn, Settings.WakeSeconds);
                near |= o.Contains(now) || o.Monitor == focus;
            }
            // Clicks only matter while a side monitor is in use, so a game on the main display costs nothing.
            hotkey.WatchMouse(near);
        }
        cursor = now;
        // Another always-on-top window may have covered the overlays.
        if (active != foreground || ++ticks % 25 == 0)
            foreach (Overlay o in overlays) o.KeepOnTop();
        foreground = active;
    }

    // Input that did not come from the mouse is typing: it belongs to the monitor with the active window.
    IntPtr TypedOn(IntPtr focus, bool mouse, bool settled)
    {
        uint input = Native.LastInputTime();
        bool changed = input != lastInput;
        lastInput = input;
        still = mouse ? 0 : still + 1;
        // Two ticks without the mouse, so the tail of a mouse movement is not taken for typing.
        return changed && still >= 2 && settled ? focus : IntPtr.Zero;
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
        lastInput = Native.LastInputTime();
        sinceRefresh.Restart();
        timer.Enabled = Dimmed;
        if (!Dimmed || !Settings.WakeOnCursor) hotkey.WatchMouse(false);
        if (Dimmed || previewing)
            foreach (Screen screen in Screen.AllScreens)
            {
                if (screen.Primary || Settings.Skip.Contains(screen.DeviceName)) continue;
                Overlay o = new Overlay(screen.Bounds, Settings.Level);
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

    public void ToggleFullBlack()
    {
        Settings.FullBlack = !Settings.FullBlack;
        Save();
        foreach (Overlay o in overlays) o.SetBrightness(Settings.Level);
        if (window != null) window.Invalidate();
    }

    public void ToggleMonitor(string id)
    {
        if (!Settings.Skip.Remove(id)) Settings.Skip.Add(id);
        Changed();
    }

    public void Changed() { previewing = false; Save(); Refresh(); }

    public void Save()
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
