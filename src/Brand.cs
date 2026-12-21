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
    public static Bitmap Logo(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float u = size / 100f;
        using (var bg = new SolidBrush(Navy)) g.FillEllipse(bg, 2 * u, 2 * u, 96 * u, 96 * u);
        using (var ring = new Pen(Teal, 4 * u)) g.DrawEllipse(ring, 7 * u, 7 * u, 86 * u, 86 * u);
        // flask
        var flask = new PointF[] { new(43 * u, 22 * u), new(57 * u, 22 * u), new(57 * u, 42 * u), new(74 * u, 72 * u), new(26 * u, 72 * u), new(43 * u, 42 * u) };
        using (var white = new SolidBrush(Coat)) g.FillPolygon(white, flask);
        var liquid = new PointF[] { new(36 * u, 60 * u), new(64 * u, 60 * u), new(74 * u, 72 * u), new(26 * u, 72 * u) };
        using (var teal = new SolidBrush(Teal)) g.FillPolygon(teal, liquid);
        using (var lip = new Pen(Coat, 4 * u)) g.DrawLine(lip, 40 * u, 21 * u, 60 * u, 21 * u);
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
