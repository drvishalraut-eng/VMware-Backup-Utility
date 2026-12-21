using System.Runtime.InteropServices;

namespace WhiteCoatFoundry.VmBackup;

public class AboutForm : Form
{
    public AboutForm()
    {
        Text = "About " + Brand.Product;
        Icon = Brand.AppIcon();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(540, 690);
        Font = new Font("Segoe UI", 9.5f);

        var logo = new PictureBox { Image = Brand.Logo(84), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(84, 84), Location = new Point(28, 26), BackColor = Color.Transparent };
        var company = new Lbl(Brand.Company.ToUpperInvariant(), Role.Accent, 9f, true) { Location = new Point(128, 34) };
        var product = new Lbl(Brand.Product, Role.Text, 20f, true) { Location = new Point(126, 52) };
        var ver = new Lbl($"Version {Brand.Version}   ·   {Brand.Tagline}", Role.Muted, 9.5f) { Location = new Point(129, 92) };

        var card = new CardPanel { Location = new Point(24, 128), Size = new Size(492, 470), Padding = new Padding(20, 14, 20, 12) };
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false };
        void H(string t) => body.Controls.Add(new Lbl(t, Role.Accent, 10.5f, true) { Margin = new Padding(0, 8, 0, 2) });
        void P(string t) => body.Controls.Add(new Lbl(t, Role.Text) { MaximumSize = new Size(448, 0), Margin = new Padding(0, 0, 0, 6) });
        H("What it does");
        P("Backs up your VMware Workstation shared VMs to a local drive with the least downtime it can manage. For each VM it shuts the guest down cleanly, checks it is really off, copies the whole folder, verifies the copy, then boots the VM again and waits for it to answer.");
        H("Smart about which VMs");
        P("New VMs are never backed up silently. Each one gets one safety backup, then waits for you to mark it Protected (on the whitelist) or Ignored (temporary or lab). Protected VMs can carry an expiry date.");
        H("Safety promises");
        P("It never deletes your source files.\nIt refuses a VM that will not shut down cleanly.\nIt always tries to start VMs again, even after an error.\nOld backups go only after a new one verifies.");
        H("Where things live");
        P($"Settings: {AppSettings.FilePath}\nLogs: {AppSettings.LogDir}");
        H("Credits");
        P("App icon built from the server glyph of Tabler Icons (MIT licence, github.com/tabler/tabler-icons).");
        card.Controls.Add(body);

        var copy = new FlatButton("Copy details") { Location = new Point(24, 616) };
        copy.Click += (_, _) => Clipboard.SetText($"{Brand.Company} - {Brand.Product} {Brand.Version}\n{RuntimeInformation.FrameworkDescription} / {RuntimeInformation.OSDescription}");
        var ok = new FlatButton("Close", FlatButton.Kind.Primary) { Location = new Point(406, 616), MinWidth = 110 };
        ok.Click += (_, _) => Close();
        var foot = new Lbl($"(c) {DateTime.Now.Year} {Brand.Company}. All rights reserved.", Role.Muted, 8.5f) { Location = new Point(26, 662) };

        Controls.AddRange(new Control[] { logo, company, product, ver, card, copy, ok, foot });
        CancelButton = null; KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Theme.Apply(this);
        Shown += (_, _) => Theme.TitleBar(this);
    }
}
