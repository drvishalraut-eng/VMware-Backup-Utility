using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace WhiteCoatFoundry.VmBackup;

/// <summary>White Coat Foundry look: lab-coat white, deep navy, a teal accent.</summary>
public static class Brand
{
    public static readonly Color Navy = Color.FromArgb(0x12, 0x26, 0x3F);
    public static readonly Color Teal = Color.FromArgb(0x1F, 0xA3, 0xA3);
    public static readonly Color Coat = Color.FromArgb(0xF7, 0xF9, 0xFB);
    public static readonly Color Ink = Color.FromArgb(0x24, 0x2F, 0x3D);
    public const string Company = "White Coat Foundry";
    public const string Product = "VM Backup Utility";
    public const string Tagline = "Quiet backups. Steady hands.";
    public static string Version => typeof(Brand).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>A flask-in-a-badge mark, drawn in code so the exe needs no image files.</summary>
    static Bitmap? _icon;
    static Bitmap? EmbeddedIcon()
    {
        if (_icon != null) return _icon;
        try { using var s = typeof(Brand).Assembly.GetManifestResourceStream("app-icon.png"); if (s != null) _icon = new Bitmap(s); } catch { }
        return _icon;
    }

    /// <summary>The app icon (Tabler "server-2" glyph on a navy badge), scaled; falls back to a drawn flask if the resource is missing.</summary>
    public static Bitmap Logo(int size)
    {
        if (EmbeddedIcon() is { } src)
        {
            var o = new Bitmap(size, size);
            using var g0 = Graphics.FromImage(o);
            g0.InterpolationMode = InterpolationMode.HighQualityBicubic; g0.SmoothingMode = SmoothingMode.HighQuality; g0.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g0.DrawImage(src, new Rectangle(0, 0, size, size));
            return o;
        }
        return DrawnLogo(size);
    }

    static Bitmap DrawnLogo(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float u = size / 100f;
        bool detail = size >= 40, badge = size >= 28;

        // rounded badge with a navy gradient and a fine teal edge
        using (var badgePath = Gfx.Round(new RectangleF(2 * u, 2 * u, 96 * u, 96 * u), 22 * u))
        {
            using (var br = new LinearGradientBrush(new RectangleF(0, 0, size, size), Color.FromArgb(0x21, 0x46, 0x6E), Color.FromArgb(0x0A, 0x18, 0x2A), 90f)) g.FillPath(br, badgePath);
            using (var edge = new Pen(Color.FromArgb(140, Teal), Math.Max(1f, 2 * u))) g.DrawPath(edge, badgePath);
        }

        // flask outline: neck, shoulders, wide base (slightly left of centre so the check badge has room)
        float cx = 46 * u;
        var flask = new GraphicsPath();
        flask.AddLine(cx - 8 * u, 16 * u, cx + 8 * u, 16 * u);
        flask.AddLine(cx + 8 * u, 16 * u, cx + 8 * u, 38 * u);
        flask.AddBezier(cx + 8 * u, 38 * u, cx + 14 * u, 50 * u, cx + 30 * u, 66 * u, cx + 31 * u, 76 * u);
        flask.AddBezier(cx + 31 * u, 76 * u, cx + 31 * u, 82 * u, cx + 27 * u, 84 * u, cx + 22 * u, 84 * u);
        flask.AddLine(cx + 22 * u, 84 * u, cx - 22 * u, 84 * u);
        flask.AddBezier(cx - 22 * u, 84 * u, cx - 27 * u, 84 * u, cx - 31 * u, 82 * u, cx - 31 * u, 76 * u);
        flask.AddBezier(cx - 31 * u, 76 * u, cx - 30 * u, 66 * u, cx - 14 * u, 50 * u, cx - 8 * u, 38 * u);
        flask.CloseFigure();
        using (var coat = new SolidBrush(Coat)) g.FillPath(coat, flask);

        // teal liquid, clipped to the flask
        var state = g.Save();
        g.SetClip(flask, CombineMode.Intersect);
        using (var lb = new LinearGradientBrush(new RectangleF(0, 52 * u, size, 36 * u), Color.FromArgb(0x35, 0xC9, 0xC6), Color.FromArgb(0x13, 0x8A, 0x8C), 90f))
            g.FillRectangle(lb, 0, 56 * u, size, 40 * u);
        using (var wave = new Pen(Color.FromArgb(200, 255, 255, 255), Math.Max(1f, 1.6f * u)))
            g.DrawBezier(wave, cx - 34 * u, 58 * u, cx - 14 * u, 53 * u, cx + 14 * u, 63 * u, cx + 34 * u, 56 * u);
        if (detail)
        {
            using var bub = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
            g.FillEllipse(bub, cx - 14 * u, 70 * u, 7 * u, 7 * u); g.FillEllipse(bub, cx + 2 * u, 66 * u, 5 * u, 5 * u); g.FillEllipse(bub, cx - 4 * u, 76 * u, 4 * u, 4 * u);
        }
        g.Restore(state);

        // rim of the neck
        using (var rim = new SolidBrush(Color.White)) g.FillPath(rim, Gfx.Round(new RectangleF(cx - 11 * u, 12 * u, 22 * u, 6 * u), 3 * u));

        // "verified" badge: the backup was checked
        if (badge)
        {
            float bx = 74 * u, by = 74 * u, r = 17 * u;
            using (var ring = new SolidBrush(Color.FromArgb(0x0E, 0x1F, 0x35))) g.FillEllipse(ring, bx - r - 3 * u, by - r - 3 * u, 2 * (r + 3 * u), 2 * (r + 3 * u));
            using (var tb = new LinearGradientBrush(new RectangleF(bx - r, by - r, 2 * r, 2 * r), Color.FromArgb(0x3A, 0xD6, 0xD0), Color.FromArgb(0x12, 0x8F, 0x90), 90f)) g.FillEllipse(tb, bx - r, by - r, 2 * r, 2 * r);
            using var chk = new Pen(Color.White, Math.Max(1.4f, 4.2f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(chk, new[] { new PointF(bx - 7.5f * u, by + 0.5f * u), new PointF(bx - 2f * u, by + 6f * u), new PointF(bx + 8f * u, by - 6f * u) });
        }
        return bmp;
    }

    public static Icon AppIcon()
    {
        using var b = Logo(64);
        return Icon.FromHandle(b.GetHicon());
    }

    public static Panel Header(string subtitle)
    {
        var p = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Navy };
        var logo = new PictureBox { Image = Logo(44), SizeMode = PictureBoxSizeMode.Zoom, Location = new Point(14, 10), Size = new Size(44, 44), BackColor = Color.Transparent };
        var t1 = new Label { Text = Company.ToUpperInvariant(), ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 12f), AutoSize = true, Location = new Point(68, 10), BackColor = Color.Transparent };
        var t2 = new Label { Text = subtitle, ForeColor = Color.FromArgb(0x9F, 0xD8, 0xD8), Font = new Font("Segoe UI", 9f), AutoSize = true, Location = new Point(69, 34), BackColor = Color.Transparent };
        p.Controls.AddRange(new Control[] { logo, t1, t2 });
        return p;
    }
}
