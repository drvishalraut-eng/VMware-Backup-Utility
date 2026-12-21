using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WhiteCoatFoundry.VmBackup;

public interface IThemed { void ApplyTheme(); }
public enum ThemeMode { Day, Night }
public enum Role { Text, Muted, Accent, Good, Warn, Bad }

/// <summary>Day / night palettes. Every custom control reads from here when it paints.</summary>
public static class Theme
{
    public static ThemeMode Mode = ThemeMode.Night;
    public static bool Forced;                 // set by --theme on the command line
    public static event Action? Changed;
    public static bool Night => Mode == ThemeMode.Night;
    static Color C(int day, int night) => Color.FromArgb(unchecked((int)0xFF000000) | (Night ? night : day));

    public static Color Bg => C(0xE6ECF3, 0x111418);
    public static Color Card => C(0xF1F5FA, 0x1A1E24);
    public static Color Inset => C(0xE1E7EF, 0x13161B);     // sunken areas: tiles, graph, inputs
    public static Color Border => C(0xD2DAE5, 0x252B33);
    public static Color Text => C(0x1B2430, 0xE7EAED);
    public static Color Muted => C(0x69758A, 0x8B949E);
    public static Color Accent => C(0x14908F, 0x2CC0BE);
    public static Color Good => C(0x0E7C5B, 0x35C58F);
    public static Color Warn => C(0xB26A00, 0xE5A63D);
    public static Color Bad => C(0xB3261E, 0xF2736B);
    public static Color InputBg => C(0xE7ECF3, 0x14181D);
    public static Color ShadowDark => Night ? Color.FromArgb(0, 0, 0) : Color.FromArgb(0x7C, 0x8E, 0xA8);
    public static Color ShadowLight => Night ? Color.FromArgb(0x3A, 0x44, 0x50) : Color.FromArgb(255, 255, 255);

    public static Color For(Role r) => r switch
    {
        Role.Muted => Muted, Role.Accent => Accent, Role.Good => Good, Role.Warn => Warn, Role.Bad => Bad, _ => Text
    };

    public static ThemeMode FromWindows()
    {
        try
        {
            var v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            return v is int i && i == 0 ? ThemeMode.Night : ThemeMode.Day;
        }
        catch { return ThemeMode.Day; }
    }

    public static void Set(ThemeMode m)
    {
        if (m == Mode) return;
        Mode = m; Changed?.Invoke();
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    public static void TitleBar(Form f)
    {
        if (!f.IsHandleCreated) return;
        int v = Night ? 1 : 0;
        try { if (DwmSetWindowAttribute(f.Handle, 20, ref v, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref v, 4); } catch { }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string? list);
    /// <summary>Dark scrollbars and drop-downs for a native control while in night mode.</summary>
    public static void NativeTheme(Control c)
    {
        void Do() { try { SetWindowTheme(c.Handle, Night ? "DarkMode_Explorer" : "Explorer", null); } catch { } }
        if (c.IsHandleCreated) Do(); else c.HandleCreated += (_, _) => Do();
    }

    public static void Apply(Control c)
    {
        if (c is ListBox or TextBoxBase or DataGridView or ComboBox) NativeTheme(c);
        if (c is Form f) { f.BackColor = Bg; f.ForeColor = Text; TitleBar(f); }
        else if (c is IThemed t) t.ApplyTheme();
        else if (c is Panel) c.BackColor = Color.Transparent;
        foreach (Control ch in c.Controls) Apply(ch);
        c.Invalidate();
    }
}

public static class Gfx
{
    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    public static void Fill(Graphics g, RectangleF r, float rad, Color fill, Color? border = null)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rr = new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1);
        using var path = Round(rr, rad);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (border is Color bc) using (var p = new Pen(bc)) g.DrawPath(p, path);
    }

    /// <summary>Soft drop shadow (dark, bottom-right) plus a faint highlight (top-left) around a rounded rect.</summary>
    public static void SoftShadow(Graphics g, RectangleF r, float rad, double depthD = 1, Color? tint = null)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float depth = (float)depthD;
        int layers = (int)(6 * depth) + 2;
        var dark = tint ?? Theme.ShadowDark;
        for (int i = layers; i >= 1; i--)
        {
            float e = i * 1.25f;
            int a = Theme.Night ? 15 : 9;
            using (var path = Round(new RectangleF(r.X - e + 2.2f * depth, r.Y - e + 3f * depth, r.Width + 2 * e, r.Height + 2 * e), rad + e))
            using (var b = new SolidBrush(Color.FromArgb(a, dark))) g.FillPath(b, path);
        }
        for (int i = 3; i >= 1; i--)
        {
            float e = i * 1.1f;
            using (var path = Round(new RectangleF(r.X - e - 1.6f * depth, r.Y - e - 1.6f * depth, r.Width + 2 * e, r.Height + 2 * e), rad + e))
            using (var b = new SolidBrush(Color.FromArgb(Theme.Night ? 6 : 26, Theme.ShadowLight))) g.FillPath(b, path);
        }
    }

    /// <summary>A surface that stands out from the background.</summary>
    public static void Raised(Graphics g, RectangleF r, float rad, Color fill, double depth = 1, Color? tint = null)
    {
        SoftShadow(g, r, rad, depth, tint);
        using var path = Round(r, rad); using var b = new SolidBrush(fill); g.FillPath(b, path);
    }

    /// <summary>A surface pressed into the background (inputs, tiles, tracks).</summary>
    public static void Inset(Graphics g, RectangleF r, float rad, Color fill)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Round(r, rad);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        var st = g.Save(); g.SetClip(path, CombineMode.Intersect);
        for (int k = 1; k <= 3; k++)
        {
            using var m = new Matrix(); m.Translate(k * .9f, k * .9f);
            using var p2 = (GraphicsPath)path.Clone(); p2.Transform(m);
            using var pen = new Pen(Color.FromArgb((Theme.Night ? 70 : 34) / k, Theme.ShadowDark), 2f); g.DrawPath(pen, p2);
        }
        g.Restore(st);
        using (var pen = new Pen(Color.FromArgb(Theme.Night ? 14 : 70, Theme.ShadowLight), 1f)) g.DrawPath(pen, path);
    }

    public static Color Blend(Color a, Color b, double t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static Color Alpha(Color c, int a) => Color.FromArgb(a, c);

    public static void Styles(Control c, bool selectable = false)
    {
        var m = typeof(Control).GetMethod("SetStyle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var s = ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
              | ControlStyles.SupportsTransparentBackColor | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick;
        if (selectable) s |= ControlStyles.Selectable;
        m.Invoke(c, new object[] { s, true });
    }
}

// ---------------------------------------------------------------- containers & text

public class CardPanel : Panel, IThemed
{
    public CardPanel()
    {
        DoubleBuffered = true; Padding = new Padding(18, 14, 18, 16);
        ResizeRedraw = true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Bg);
        Gfx.Raised(e.Graphics, new RectangleF(5, 3, Width - 10, Height - 12), 18, Theme.Card);
    }
    public void ApplyTheme() => Invalidate();
}

public class Lbl : Label, IThemed
{
    Role _role;
    public Role Role { get => _role; set { _role = value; ApplyTheme(); } }
    public Lbl(string text, Role role = Role.Text, float size = 9.5f, bool bold = false)
    {
        Text = text; AutoSize = true; _role = role; BackColor = Color.Transparent;
        Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size);
        ForeColor = Theme.For(role);
    }
    public void ApplyTheme() { ForeColor = Theme.For(_role); BackColor = Color.Transparent; Invalidate(); }
}

public class LogBox : TextBox, IThemed
{
    public LogBox()
    {
        Multiline = true; ReadOnly = true; ScrollBars = ScrollBars.Vertical; BorderStyle = BorderStyle.None;
        Font = new Font("Consolas", 8.75f); WordWrap = true; TabStop = false;
        ApplyTheme();
    }
    public void ApplyTheme() { BackColor = Theme.Card; ForeColor = Gfx.Blend(Theme.Text, Theme.Muted, .35); }
    public void Add(string line)
    {
        AppendText(line + Environment.NewLine);
        if (Lines.Length > 3000) Lines = Lines.Skip(1000).ToArray();
    }
}

// ---------------------------------------------------------------- inputs

public class FlatButton : Control, IThemed
{
    public enum Kind { Secondary, Primary, Ghost }
    public Kind Style { get; set; } = Kind.Secondary;
    bool _hover, _down;
    public FlatButton(string text, Kind kind = Kind.Secondary)
    {
        Gfx.Styles(this, true); Text = text; Style = kind; Cursor = Cursors.Hand; Height = 42;
        Font = new Font("Segoe UI", 9.5f); Margin = new Padding(0, 0, 8, 0); BackColor = Color.Transparent; AutoSize = true;
    }
    public int MinWidth { get; set; }
    public override Size GetPreferredSize(Size proposed) => new(Math.Max(MinWidth, TextRenderer.MeasureText(Text, Font).Width + 40), 42);
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Focus(); Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
    protected override bool IsInputKey(Keys k) => k == Keys.Enter || k == Keys.Space || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Space or Keys.Enter) { OnClick(EventArgs.Empty); e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var g = e.Graphics;
        var r = new RectangleF(4, 3, Width - 8, Height - 9);          // room around it for the soft shadow
        Color text; bool en = Enabled;
        switch (Style)
        {
            case Kind.Primary:
                var acc = Gfx.Blend(Theme.Accent, Theme.Night ? Color.White : Color.Black, _hover ? .08 : 0);
                text = Theme.Night ? Color.FromArgb(0x05, 0x22, 0x22) : Color.White;
                if (!en) acc = Gfx.Blend(acc, Theme.Card, .6);
                if (_down) Gfx.Inset(g, r, 12, Gfx.Blend(acc, Color.Black, .12)); else Gfx.Raised(g, r, 12, acc, .8, Gfx.Blend(Theme.Accent, Theme.ShadowDark, .55));
                break;
            case Kind.Ghost:
                text = _hover ? Theme.Text : Theme.Muted;
                if (_down) Gfx.Inset(g, r, 12, Theme.InputBg); else if (_hover) Gfx.Raised(g, r, 12, Theme.Card, .6);
                break;
            default:
                text = Theme.Text;
                var f = _hover ? Gfx.Blend(Theme.Card, Theme.ShadowLight, Theme.Night ? .06 : .35) : Theme.Card;
                if (!en) f = Gfx.Blend(f, Theme.Bg, .5);
                if (_down) Gfx.Inset(g, r, 12, Theme.InputBg); else Gfx.Raised(g, r, 12, f, .8);
                break;
        }
        if (!en) text = Gfx.Blend(text, Theme.Card, .55);
        if (Focused && ShowFocusCues) using (var p = new Pen(Gfx.Alpha(Theme.Accent, 170), 1.5f)) { g.SmoothingMode = SmoothingMode.AntiAlias; using var pp = Gfx.Round(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), 13); g.DrawPath(p, pp); }
        var tr = new Rectangle(0, _down ? 1 : 0, Width, Height - 6);
        TextRenderer.DrawText(g, Text, Font, tr, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
    public void ApplyTheme() => Invalidate();
}

/// <summary>Single-line text input with a rounded border.</summary>
public class Field : Panel, IThemed
{
    public readonly TextBox Box = new() { BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 9.75f) };
    bool _focus;
    public Field()
    {
        Height = 36; DoubleBuffered = true; Margin = new Padding(0, 3, 0, 3);
        Controls.Add(Box);
        Box.GotFocus += (_, _) => { _focus = true; Invalidate(); };
        Box.LostFocus += (_, _) => { _focus = false; Invalidate(); };
        Box.TextChanged += (_, e) => OnTextChanged(e);
        ApplyTheme();
    }
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text { get => Box.Text; set => Box.Text = value ?? ""; }
    public bool UseSystemPasswordChar { get => Box.UseSystemPasswordChar; set => Box.UseSystemPasswordChar = value; }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Box.SetBounds(11, (Height - Box.PreferredHeight) / 2, Math.Max(10, Width - 22), Box.PreferredHeight);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Control? p = Parent; while (p != null && p is not CardPanel && p is not Form) p = p.Parent;
        e.Graphics.Clear(p is CardPanel ? Theme.Card : Theme.Bg);
        Gfx.Inset(e.Graphics, new RectangleF(1, 1, Width - 2, Height - 2), 11, Theme.InputBg);
        if (_focus) { using var pen = new Pen(Gfx.Alpha(Theme.Accent, 190), 1.6f); using var pp = Gfx.Round(new RectangleF(1, 1, Width - 2, Height - 2), 11); e.Graphics.DrawPath(pen, pp); }
    }
    public void ApplyTheme() { Box.BackColor = Theme.InputBg; Box.ForeColor = Theme.Text; Invalidate(); }
}

public class Spin : Control, IThemed
{
    decimal _v = 1;
    public decimal Minimum { get; set; } = 1;
    public decimal Maximum { get; set; } = 99;
    public event EventHandler? ValueChanged;
    public Spin() { Gfx.Styles(this, true); Size = new Size(118, 36); Margin = new Padding(0, 3, 0, 3); BackColor = Color.Transparent; Font = new Font("Segoe UI", 9.75f); Cursor = Cursors.Hand; }
    public decimal Value
    {
        get => _v;
        set { var n = Math.Clamp(value, Minimum, Maximum); if (n == _v) return; _v = n; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty); }
    }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.X < 34) Value--; else if (e.X > Width - 34) Value++; base.OnMouseDown(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        Gfx.Inset(e.Graphics, new RectangleF(1, 1, Width - 2, Height - 2), 11, Theme.InputBg);
        var f = new Font("Segoe UI", 12f);
        TextRenderer.DrawText(e.Graphics, ((char)0x2212).ToString(), f, new Rectangle(0, 0, 34, Height), Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(e.Graphics, "+", f, new Rectangle(Width - 34, 0, 34, Height), Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(e.Graphics, _v.ToString("0"), Font, new Rectangle(34, 0, Width - 68, Height), Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        f.Dispose();
    }
    public void ApplyTheme() => Invalidate();
}

public class Check : Control, IThemed
{
    bool _c;
    public event EventHandler? CheckedChanged;
    public Check(string text) { Gfx.Styles(this, true); Text = text; Height = 28; Cursor = Cursors.Hand; Font = new Font("Segoe UI", 9.5f); Margin = new Padding(0, 3, 0, 3); BackColor = Color.Transparent; AutoSize = true; }
    public bool Checked { get => _c; set { if (_c == value) return; _c = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); } }
    public override Size GetPreferredSize(Size proposed) => new(30 + TextRenderer.MeasureText(Text, Font).Width, 28);
    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override bool IsInputKey(Keys k) => k == Keys.Space || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { Checked = !Checked; e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var r = new RectangleF(1, (Height - 18) / 2f, 18, 18);
        if (_c) Gfx.Raised(e.Graphics, r, 6, Theme.Accent, .5, Gfx.Blend(Theme.Accent, Theme.ShadowDark, .5)); else Gfx.Inset(e.Graphics, r, 6, Theme.InputBg);
        if (Focused) { using var fp = new Pen(Gfx.Alpha(Theme.Accent, 190), 1.5f); using var fpp = Gfx.Round(new RectangleF(r.X - 1.5f, r.Y - 1.5f, r.Width + 3, r.Height + 3), 7); e.Graphics.DrawPath(fp, fpp); }
        if (_c)
        {
            using var pen = new Pen(Theme.Night ? Color.FromArgb(0x06, 0x24, 0x24) : Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            e.Graphics.DrawLines(pen, new[] { new PointF(r.X + 4.5f, r.Y + 9.5f), new PointF(r.X + 7.8f, r.Y + 12.8f), new PointF(r.X + 13.5f, r.Y + 5.8f) });
        }
        TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(28, 0, Width - 28, Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
    public void ApplyTheme() => Invalidate();
}

/// <summary>Sun / moon switch for day and night mode.</summary>
public class ThemeToggle : Control, IThemed
{
    public ThemeToggle() { Gfx.Styles(this, true); Size = new Size(66, 32); Cursor = Cursors.Hand; BackColor = Color.Transparent; Margin = new Padding(0, 0, 8, 0); AccessibleName = "Day or night mode"; }
    protected override void OnClick(EventArgs e) { Theme.Set(Theme.Night ? ThemeMode.Day : ThemeMode.Night); base.OnClick(e); }
    protected override bool IsInputKey(Keys k) => k == Keys.Space || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        Gfx.Inset(g, new RectangleF(1, 1, Width - 2, Height - 2), (Height - 2) / 2f, Theme.InputBg);
        float k = Height - 10, x = Theme.Night ? Width - k - 5 : 5;
        Gfx.Raised(g, new RectangleF(x, 5, k, k), k / 2f, Theme.Card, .5);
        float cx = x + k / 2, cy = 5 + k / 2;
        // the icon of the mode that is NOT active sits in the track
        float ox = Theme.Night ? 5 + k / 2 : Width - k / 2 - 5;
        if (Theme.Night)
        {   // sun in the track, moon on the knob
            Sun(g, ox, cy, 5f, Theme.Muted);
            using var mb = new SolidBrush(Theme.Accent); g.FillEllipse(mb, cx - 6, cy - 6, 12, 12);
            using var cut = new SolidBrush(Theme.Card); g.FillEllipse(cut, cx - 1, cy - 8, 11, 11);
        }
        else
        {   // moon in the track, sun on the knob
            using var mb = new SolidBrush(Theme.Muted); g.FillEllipse(mb, ox - 6, cy - 6, 12, 12);
            using var cut = new SolidBrush(Theme.Inset); g.FillEllipse(cut, ox - 1, cy - 8, 11, 11);
            Sun(g, cx, cy, 5f, Theme.Warn);
        }
    }
    static void Sun(Graphics g, float cx, float cy, float r, Color c)
    {
        using var b = new SolidBrush(c); using var p = new Pen(c, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.FillEllipse(b, cx - r + 1, cy - r + 1, 2 * r - 2, 2 * r - 2);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            g.DrawLine(p, cx + (float)Math.Cos(a) * (r + 1.5f), cy + (float)Math.Sin(a) * (r + 1.5f), cx + (float)Math.Cos(a) * (r + 3.5f), cy + (float)Math.Sin(a) * (r + 3.5f));
        }
    }
    public void ApplyTheme() => Invalidate();
}

// ---------------------------------------------------------------- transfer window pieces

public class ProgressBarEx : Control, IThemed
{
    double _v;
    public Color? Override { get; set; }
    public double Value { get => _v; set { _v = Math.Clamp(value, 0, 1); Invalidate(); } }
    public ProgressBarEx() { Gfx.Styles(this); Height = 10; BackColor = Color.Transparent; }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        Gfx.Inset(e.Graphics, new RectangleF(0, 0, Width, Height), Height / 2f, Theme.InputBg);
        float w = (float)(Width * _v);
        var c = Override ?? Theme.Good;
        if (w > 1) Gfx.Raised(e.Graphics, new RectangleF(1.5f, 1.5f, Math.Max(Height - 3, w - 3), Height - 3), (Height - 3) / 2f, c, .35, Gfx.Blend(c, Theme.ShadowDark, .6));
    }
    public void ApplyTheme() => Invalidate();
}

public class Tile : Control, IThemed
{
    string _value = "-";
    public string Title { get; set; } = "";
    public string Value { get => _value; set { _value = value; Invalidate(); } }
    public Tile(string title) { Gfx.Styles(this); Title = title; Height = 64; BackColor = Color.Transparent; Margin = new Padding(0, 0, 8, 0); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        Gfx.Inset(e.Graphics, new RectangleF(1, 1, Width - 2, Height - 2), 14, Theme.InputBg);
        using var f1 = new Font("Segoe UI", 8.25f); using var f2 = new Font("Segoe UI Semibold", 13f);
        TextRenderer.DrawText(e.Graphics, Title, f1, new Point(12, 9), Theme.Muted, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(e.Graphics, _value, f2, new Point(12, 28), Theme.Text, TextFormatFlags.NoPadding);
    }
    public void ApplyTheme() => Invalidate();
}

public class Chip : Control, IThemed
{
    int _state;
    public int State { get => _state; set { if (_state == value) return; _state = value; Invalidate(); } }   // 0 idle, 1 active, 2 done
    public Chip(string text) { Gfx.Styles(this); Text = text; Height = 28; BackColor = Color.Transparent; Margin = new Padding(0, 0, 8, 0); AutoSize = true; }
    public override Size GetPreferredSize(Size proposed) => new(TextRenderer.MeasureText(Text, new Font("Segoe UI Semibold", 9f)).Width + 28, 28);
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        Color text = _state == 2 ? Theme.Good : _state == 1 ? Theme.Accent : Theme.Muted;
        var rc = new RectangleF(1, 1, Width - 2, Height - 2);
        if (_state == 0) Gfx.Inset(e.Graphics, rc, 14, Theme.InputBg);
        else Gfx.Raised(e.Graphics, new RectangleF(2, 1, Width - 4, Height - 5), 13, Gfx.Blend(Theme.Card, text, Theme.Night ? .16 : .12), .4, Gfx.Blend(text, Theme.ShadowDark, .5));
        using var f = new Font(_state == 0 ? "Segoe UI" : "Segoe UI Semibold", 9f);
        TextRenderer.DrawText(e.Graphics, Text, f, ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
    public void ApplyTheme() => Invalidate();
}

public class Graph : Control, IThemed
{
    public List<double> Samples { get; } = new();
    public int MaxSamples { get; set; } = 120;
    public Graph() { Gfx.Styles(this); BackColor = Color.Transparent; MinimumSize = new Size(100, 60); }
    public void Add(double v) { Samples.Add(v); while (Samples.Count > MaxSamples) Samples.RemoveAt(0); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var g = e.Graphics;
        Gfx.Inset(g, new RectangleF(1, 1, Width - 2, Height - 2), 14, Theme.InputBg);
        using (var gp = new Pen(Gfx.Alpha(Theme.Border, 160)))
            for (int i = 1; i <= 3; i++) g.DrawLine(gp, 8, Height * i / 4f, Width - 8, Height * i / 4f);
        if (Samples.Count < 2) return;
        double peak = Math.Max(1, Samples.Max()) * 1.15;
        float x0 = 8, w = Width - 16, h = Height - 16;
        var pts = new PointF[Samples.Count];
        for (int i = 0; i < pts.Length; i++)
            pts[i] = new PointF(x0 + w * i / (float)(MaxSamples - 1) + w * (MaxSamples - pts.Length) / (float)(MaxSamples - 1), 8 + h - (float)(Samples[i] / peak) * h);
        var poly = pts.Concat(new[] { new PointF(pts[^1].X, 8 + h), new PointF(pts[0].X, 8 + h) }).ToArray();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var fb = new SolidBrush(Gfx.Alpha(Theme.Good, Theme.Night ? 40 : 34))) g.FillPolygon(fb, poly);
        using var lp = new Pen(Theme.Good, 1.8f) { LineJoin = LineJoin.Round };
        g.DrawLines(lp, pts);
    }
    public void ApplyTheme() => Invalidate();
}

public class QueueList : Control, IThemed
{
    public List<QueueItem> Items { get; set; } = new();
    public QueueList() { Gfx.Styles(this); BackColor = Color.Transparent; }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        using var f1 = new Font("Segoe UI Semibold", 9.5f); using var f2 = new Font("Segoe UI", 8.25f);
        int y = 0;
        foreach (var it in Items.ToList())
        {
            if (y + 40 > Height + 6) break;
            Color sc = it.Status switch { "Done" => Theme.Good, "Active" => Theme.Accent, "Failed" => Theme.Bad, "Skipped" => Theme.Warn, _ => Theme.Muted };
            TextRenderer.DrawText(e.Graphics, it.Name, f1, new Point(0, y + 2), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(e.Graphics, Gb(it.Bytes), f2, new Point(0, y + 21), Theme.Muted, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(e.Graphics, it.Status, f2, new Rectangle(0, y + 4, Width, 18), sc, TextFormatFlags.Right | TextFormatFlags.NoPadding);
            using (var p = new Pen(Gfx.Alpha(Theme.Border, 160))) e.Graphics.DrawLine(p, 0, y + 38, Width, y + 38);
            y += 42;
        }
    }
    static string Gb(long b) => b <= 0 ? "" : (b / 1073741824.0).ToString("0.0") + " GB";
    public void ApplyTheme() => Invalidate();
}

// ---------------------------------------------------------------- grid

public class ThemedGrid : DataGridView, IThemed
{
    public ThemedGrid()
    {
        DoubleBuffered = true; AllowUserToAddRows = false; AllowUserToDeleteRows = false; AllowUserToResizeRows = false;
        RowHeadersVisible = false; SelectionMode = DataGridViewSelectionMode.FullRowSelect; BorderStyle = BorderStyle.None;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal; ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        EnableHeadersVisualStyles = false; ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        ColumnHeadersHeight = 38; RowTemplate.MinimumHeight = 42; AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        Font = new Font("Segoe UI", 9.5f); MultiSelect = false;
        ApplyTheme();
    }
    /// <summary>Column 0 becomes a rounded tick box that toggles on any click in the cell.</summary>
    public void EnableTicks()
    {
        Columns[0].ReadOnly = true;
        CellMouseDown += (_, e) => { if (e.ColumnIndex == 0 && e.RowIndex >= 0 && e.Button == MouseButtons.Left) this[0, e.RowIndex].Value = !(this[0, e.RowIndex].Value is true); };
        CellPainting += (_, e) =>
        {
            if (e.ColumnIndex != 0 || e.RowIndex < 0 || e.Graphics == null) return;
            e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border | DataGridViewPaintParts.SelectionBackground);
            var r = new RectangleF(e.CellBounds.X + (e.CellBounds.Width - 18) / 2f, e.CellBounds.Y + (e.CellBounds.Height - 18) / 2f, 18, 18);
            bool on = e.Value is true;
            Gfx.Fill(e.Graphics, r, 5, on ? Theme.Accent : Theme.InputBg, on ? Theme.Accent : Theme.Border);
            if (on)
            {
                using var pen = new Pen(Theme.Night ? Color.FromArgb(0x06, 0x24, 0x24) : Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new[] { new PointF(r.X + 4.5f, r.Y + 9.5f), new PointF(r.X + 7.8f, r.Y + 12.8f), new PointF(r.X + 13.5f, r.Y + 5.8f) });
            }
            e.Handled = true;
        };
    }

    public void ApplyTheme()
    {
        BackgroundColor = Theme.Card; GridColor = Gfx.Blend(Theme.Card, Theme.Border, .8); ForeColor = Theme.Text;
        var hd = ColumnHeadersDefaultCellStyle;
        hd.BackColor = Theme.Card; hd.ForeColor = Theme.Muted; hd.SelectionBackColor = Theme.Card; hd.SelectionForeColor = Theme.Muted;
        hd.Font = new Font("Segoe UI Semibold", 8.5f); hd.Padding = new Padding(4, 0, 0, 0);
        var d = DefaultCellStyle;
        d.BackColor = Theme.Card; d.ForeColor = Theme.Text; d.Padding = new Padding(4, 2, 4, 2); d.WrapMode = DataGridViewTriState.True;
        d.SelectionBackColor = Gfx.Blend(Theme.Card, Theme.Accent, Theme.Night ? .16 : .10); d.SelectionForeColor = Theme.Text;
        Invalidate();
    }
}

// ---------------------------------------------------------------- wizard pieces

public class StepBar : Control, IThemed
{
    public string[] Titles { get; set; } = Array.Empty<string>();
    int _cur;
    public int Current { get => _cur; set { _cur = value; Invalidate(); } }
    public StepBar() { Gfx.Styles(this); Height = 56; BackColor = Color.Transparent; }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        int n = Titles.Length; if (n == 0) return;
        float slot = Width / (float)n;
        using var f = new Font("Segoe UI Semibold", 9f); using var fn = new Font("Segoe UI Semibold", 9f);
        for (int i = 0; i < n; i++)
        {
            float cx = slot * i + slot / 2, cy = 16;
            if (i < n - 1)
                Gfx.Inset(g, new RectangleF(cx + 18, cy - 2.5f, slot - 36, 5), 2.5f, i < _cur ? Gfx.Blend(Theme.InputBg, Theme.Accent, .55) : Theme.InputBg);
            bool done = i < _cur, now = i == _cur;
            var circ = new RectangleF(cx - 14, cy - 14, 28, 28);
            if (done) Gfx.Raised(g, circ, 14, Theme.Accent, .5, Gfx.Blend(Theme.Accent, Theme.ShadowDark, .5));
            else if (now) { Gfx.Inset(g, circ, 14, Theme.InputBg); using var ring = new Pen(Gfx.Alpha(Theme.Accent, 200), 1.8f); g.DrawEllipse(ring, circ.X + 1, circ.Y + 1, 26, 26); }
            else Gfx.Inset(g, circ, 14, Theme.InputBg);
            if (done)
            {
                using var pen = new Pen(Theme.Night ? Color.FromArgb(0x06, 0x24, 0x24) : Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(pen, new[] { new PointF(cx - 5, cy), new PointF(cx - 1.5f, cy + 3.5f), new PointF(cx + 5, cy - 4) });
            }
            else TextRenderer.DrawText(g, (i + 1).ToString(), fn, new Rectangle((int)cx - 14, (int)cy - 14, 28, 28), now ? Theme.Accent : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Titles[i], f, new Rectangle((int)(slot * i), 36, (int)slot, 20), now ? Theme.Text : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
        }
    }
    public void ApplyTheme() => Invalidate();
}

public class Drop : ComboBox, IThemed
{
    public Drop() { DropDownStyle = ComboBoxStyle.DropDownList; FlatStyle = FlatStyle.Flat; Font = new Font("Segoe UI", 9.75f); Margin = new Padding(0, 3, 8, 3); ApplyTheme(); }
    public void ApplyTheme() { BackColor = Theme.InputBg; ForeColor = Theme.Text; Invalidate(); }
}

public class ThemedList : ListBox, IThemed
{
    public ThemedList() { BorderStyle = BorderStyle.None; Font = new Font("Segoe UI", 9.5f); IntegralHeight = false; ApplyTheme(); }
    public void ApplyTheme() { BackColor = Theme.InputBg; ForeColor = Theme.Text; Invalidate(); }
}




