namespace WhiteCoatFoundry.VmBackup;

public class MainForm : Form
{
    AppSettings _s = AppSettings.Shared;
    readonly ThemedGrid _grid = new();
    readonly LogBox _log = new();
    readonly Field _dest = new(), _url = new(), _user = new(), _pass = new() { UseSystemPasswordChar = true }, _vmrun = new();
    readonly Spin _timeout = new() { Minimum = 1, Maximum = 120 }, _keep = new() { Minimum = 1, Maximum = 99 };
    readonly Check _hard = new("Allow hard stop"), _hash = new("SHA-256 of .vmdk (adds downtime)");
    readonly List<FlatButton> _btns = new();
    BackupEngine? _engine;
    bool _busy;
    readonly Lbl _space = new("Choose a destination to check free space.", Role.Muted, 9.5f);
    readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Windows.Forms.Timer _spaceTimer = new() { Interval = 500 };
    int _spaceGen;

    public MainForm()
    {
        Text = $"{Brand.Company} - {Brand.Product}";
        Icon = Brand.AppIcon();
        ClientSize = new Size(1180, 800);
        MinimumSize = new Size(1040, 720);
        Font = new Font("Segoe UI", 9.5f);
        DoubleBuffered = true;

        if (!Theme.Forced)
            Theme.Mode = _s.ThemeChoice == "day" ? ThemeMode.Day : _s.ThemeChoice == "night" ? ThemeMode.Night : Theme.FromWindows();

        // ---- header
        var header = new Panel { Dock = DockStyle.Top, Height = 76 };
        var logo = new PictureBox { Image = Brand.Logo(44), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(44, 44), Location = new Point(28, 16), BackColor = Color.Transparent };
        var t1 = new Lbl(Brand.Company.ToUpperInvariant(), Role.Accent, 8.5f, true) { Location = new Point(82, 15) };
        var t2 = new Lbl(Brand.Product, Role.Text, 16f, true) { Location = new Point(80, 30) };
        var about = new FlatButton("About", FlatButton.Kind.Ghost) { Anchor = AnchorStyles.Top | AnchorStyles.Right, MinWidth = 76 };
        about.Click += (_, _) => { using var f = new AboutForm(); f.ShowDialog(this); };
        var toggle = new ThemeToggle { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        var wiz = new FlatButton("Wizard view", FlatButton.Kind.Ghost) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        wiz.Click += (_, _) => { if (_busy) return; Collect(); Shell.Switch(this, "wizard"); };
        header.Resize += (_, _) => { about.Location = new Point(header.Width - 28 - about.Width, 20); wiz.Location = new Point(about.Left - wiz.Width - 4, 20); toggle.Location = new Point(wiz.Left - toggle.Width - 8, 22); };
        header.Controls.AddRange(new Control[] { logo, t1, t2, toggle, wiz, about });

        // ---- destination card
        var dest = new CardPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 14) };
        var dt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
        dt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); dt.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var dh = new Lbl("Backup destination", Role.Text, 11f, true); dt.Controls.Add(dh); dt.SetColumnSpan(dh, 2);
        _dest.Dock = DockStyle.Fill; _dest.Margin = new Padding(0, 8, 8, 4);
        dt.Controls.Add(_dest);
        var browse = new FlatButton("Browse...") { Margin = new Padding(0, 8, 0, 4) };
        browse.Click += (_, _) => { using var d = new FolderBrowserDialog { SelectedPath = _dest.Text }; if (d.ShowDialog() == DialogResult.OK) _dest.Text = d.SelectedPath; };
        dt.Controls.Add(browse);
        _space.MaximumSize = new Size(700, 0); _space.Margin = new Padding(2, 6, 0, 0);
        dt.Controls.Add(_space); dt.SetColumnSpan(_space, 2);
        dest.Controls.Add(dt);
        _dest.TextChanged += (_, _) => DebounceSpace();
        _spaceTimer.Tick += async (_, _) => { _spaceTimer.Stop(); await UpdateSpace(); };

        // ---- VM grid card
        var vms = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14), Padding = new Padding(18, 14, 18, 8) };
        var vt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        vt.RowStyles.Add(new RowStyle(SizeType.AutoSize)); vt.RowStyles.Add(new RowStyle(SizeType.AutoSize)); vt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        vt.Controls.Add(new Lbl("Virtual machines", Role.Text, 11f, true));
        vt.Controls.Add(new Lbl("Tick the ones to back up now. Shaded rows are new: back up once, then mark Protected or Ignored. Expiry is yyyy-mm-dd.", Role.Muted, 9f) { Margin = new Padding(0, 2, 0, 8) });
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "run", HeaderText = "BACK UP", Width = 78, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "VM", ReadOnly = true, Width = 140 });
        _grid.Columns.Add(new DataGridViewComboBoxColumn { Name = "state", HeaderText = "STATUS", Width = 104, DataSource = Enum.GetValues<VmState>(), FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "order", HeaderText = "ORDER", Width = 64 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "exp", HeaderText = "EXPIRES", Width = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "info", HeaderText = "NOTES", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.CellValueChanged += (_, e) => { if (e.ColumnIndex == 0) DebounceSpace(); };
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.ColumnIndex == 0 && e.RowIndex >= 0 && e.Button == MouseButtons.Left && !_busy)
                _grid[0, e.RowIndex].Value = !(_grid[0, e.RowIndex].Value is true);
        };
        _grid.CellPainting += (_, e) =>
        {
            if (e.ColumnIndex != 0 || e.RowIndex < 0) return;
            e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border | DataGridViewPaintParts.SelectionBackground);
            var r = new RectangleF(e.CellBounds.X + (e.CellBounds.Width - 18) / 2f, e.CellBounds.Y + (e.CellBounds.Height - 18) / 2f, 18, 18);
            bool on = e.Value is true;
            Gfx.Fill(e.Graphics!, r, 5, on ? Theme.Accent : Theme.InputBg, on ? Theme.Accent : Theme.Border);
            if (on)
            {
                using var pen = new Pen(Theme.Night ? Color.FromArgb(0x06, 0x24, 0x24) : Color.White, 2f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                e.Graphics.DrawLines(pen, new[] { new PointF(r.X + 4.5f, r.Y + 9.5f), new PointF(r.X + 7.8f, r.Y + 12.8f), new PointF(r.X + 13.5f, r.Y + 5.8f) });
            }
            e.Handled = true;
        };
        vt.Controls.Add(_grid);
        vms.Controls.Add(vt);

        // ---- activity card
        var act = new CardPanel { Dock = DockStyle.Fill };
        var at = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        at.RowStyles.Add(new RowStyle(SizeType.AutoSize)); at.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        at.Controls.Add(new Lbl("Activity", Role.Muted, 8.75f));
        _log.Dock = DockStyle.Fill; _log.Margin = new Padding(0, 6, 0, 0); at.Controls.Add(_log);
        act.Controls.Add(at);

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0, 0, 14, 0) };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize)); left.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); left.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
        left.Controls.Add(dest); left.Controls.Add(vms); left.Controls.Add(act);

        // ---- options card
        var opt = new CardPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 14) };
        var ot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
        ot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); ot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var oh = new Lbl("Options", Role.Text, 11f, true) { Margin = new Padding(0, 0, 0, 8) }; ot.Controls.Add(oh); ot.SetColumnSpan(oh, 2);
        ot.Controls.Add(new Lbl("Shutdown timeout (minutes)") { Anchor = AnchorStyles.Left }); ot.Controls.Add(_timeout);
        ot.Controls.Add(new Lbl("Backups to keep per VM") { Anchor = AnchorStyles.Left }); ot.Controls.Add(_keep);
        ot.Controls.Add(_hard); ot.SetColumnSpan(_hard, 2);
        ot.Controls.Add(_hash); ot.SetColumnSpan(_hash, 2);
        opt.Controls.Add(ot);

        // ---- connection card
        var con = new CardPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var ct = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true };
        ct.Controls.Add(new Lbl("VMware connection", Role.Text, 11f, true) { Margin = new Padding(0, 0, 0, 6) });
        void Row(string label, Field f) { ct.Controls.Add(new Lbl(label, Role.Muted, 8.75f) { Margin = new Padding(0, 6, 0, 0) }); f.Dock = DockStyle.Top; ct.Controls.Add(f); }
        Row("vmrun.exe", _vmrun); Row("Host URL", _url); Row("Host user", _user); Row("Host password", _pass);
        con.Controls.Add(ct);

        var right = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), AutoScroll = true };
        right.Controls.Add(con); right.Controls.Add(opt); right.Controls.Add(new DriveCard { Margin = new Padding(0, 0, 0, 14) });

        var mid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(28, 4, 28, 0) };
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); mid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320));
        mid.Controls.Add(left); mid.Controls.Add(right);

        // ---- action bar
        var bar = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 72, ColumnCount = 2, Padding = new Padding(28, 12, 28, 16) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var bl = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        bl.Controls.Add(Btn("Refresh VMs", async (_, _) => await RefreshVms()));
        bl.Controls.Add(Btn("Schedule...", (_, _) => ScheduleDialog()));
        bl.Controls.Add(Btn("Email alerts...", (_, _) => EmailDialog()));
        bl.Controls.Add(Btn("Save settings", (_, _) => { Collect(); Log("Settings saved to " + AppSettings.FilePath); }));
        bl.Controls.Add(Btn("Background...", (_, _) => { using var d = new BackgroundDialog(); d.ShowDialog(this); }, FlatButton.Kind.Secondary, false));
        FlatButton? ld = null; ld = Btn("Log dump", async (_, _) => await LogDump.RunUi(this, _s, ld), FlatButton.Kind.Ghost, false); bl.Controls.Add(ld);
        var vd = Btn("VM status", (_, _) => { _s.Save(); VmDiagForm.ShowSingle(this); }, FlatButton.Kind.Ghost, false); bl.Controls.Add(vd);
        bl.Controls.Add(Btn("Open logs", (_, _) => { Directory.CreateDirectory(AppSettings.LogDir); System.Diagnostics.Process.Start("explorer.exe", AppSettings.LogDir); }, FlatButton.Kind.Ghost, false));
        var br = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        var dry = Btn("Dry run", async (_, _) => await RunBackup(true));
        var go = Btn("Back up ticked VMs", async (_, _) => await RunBackup(false), FlatButton.Kind.Primary); go.Margin = new Padding(0);
        br.Controls.Add(dry); br.Controls.Add(go);
        bar.Controls.Add(bl); bar.Controls.Add(br);

        Controls.Add(mid); Controls.Add(bar); Controls.Add(header);

        Populate();
        Theme.Changed += OnTheme;
        FormClosed += (_, _) => Theme.Changed -= OnTheme;
        Theme.Apply(this); StyleRows();
        Shown += (_, _) => { Theme.TitleBar(this); _dest.Box.SelectionLength = 0; ActiveControl = null; };
        TrayHooks.Attach(this);
        Load += async (_, _) => { if (File.Exists(_vmrun.Text)) await RefreshVms(); else Log("Set the path to vmrun.exe, then click Refresh VMs."); };
    }

    void OnTheme()
    {
        if (IsDisposed) return;
        Theme.Apply(this); StyleRows(); DebounceSpace();
        _s.ThemeChoice = Theme.Night ? "night" : "day";
        if (!_busy) { try { _s.Save(); } catch { } }
    }

    /// <summary>Row shading depends on the theme, so it is reapplied whenever the theme changes.</summary>
    void StyleRows()
    {
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Tag is not VmEntry v) continue;
            var back = v.State == VmState.New ? Gfx.Blend(Theme.Card, Theme.Warn, Theme.Night ? .13 : .10) : Theme.Card;
            r.DefaultCellStyle.BackColor = back;
            r.DefaultCellStyle.ForeColor = v.Missing ? Theme.Muted : Theme.Text;
            r.DefaultCellStyle.SelectionBackColor = Gfx.Blend(back, Theme.Accent, Theme.Night ? .16 : .10);
            r.DefaultCellStyle.SelectionForeColor = r.DefaultCellStyle.ForeColor;
        }
    }

    FlatButton Btn(string text, EventHandler click, FlatButton.Kind kind = FlatButton.Kind.Secondary, bool track = true)
    {
        var b = new FlatButton(text, kind);
        b.Click += click;
        if (track) _btns.Add(b);
        return b;
    }

    void Log(string m)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(m)); return; }
        _log.Add(m.Length > 19 && char.IsDigit(m[0]) ? m : $"{DateTime.Now:HH:mm:ss}  {m}");
    }

    void Populate()
    {
        _dest.Text = _s.Destination; _url.Text = _s.HostUrl; _user.Text = _s.HostUser; _vmrun.Text = _s.VmrunPath;
        _pass.Text = Secret.Unprotect(_s.HostPasswordEnc);
        _timeout.Value = Math.Max(1, _s.ShutdownTimeoutSec / 60); _keep.Value = _s.RetentionCount;
        _hard.Checked = _s.AllowHardStop; _hash.Checked = _s.VerifyHash;
    }

    void Collect()
    {
        _s.Destination = _dest.Text.Trim(); _s.HostUrl = _url.Text.Trim(); _s.HostUser = _user.Text.Trim(); _s.VmrunPath = _vmrun.Text.Trim();
        _s.HostPasswordEnc = Secret.Protect(_pass.Text);
        _s.ShutdownTimeoutSec = (int)_timeout.Value * 60; _s.RetentionCount = (int)_keep.Value;
        _s.AllowHardStop = _hard.Checked; _s.VerifyHash = _hash.Checked;
        _s.ThemeChoice = Theme.Night ? "night" : "day";
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Tag is not VmEntry v) continue;
            if (r.Cells["state"].Value is VmState s) v.State = s;
            if (int.TryParse(r.Cells["order"].Value?.ToString(), out var o)) v.Order = o;
            v.Expires = DateTime.TryParse(r.Cells["exp"].Value?.ToString(), out var d) ? d : null;
        }
        _s.Save();
    }

    async Task RefreshVms()
    {
        if (_busy) return;
        Collect(); SetBusy(true);
        try
        {
            using var log = new RunLogger("list"); log.Line += Log;
            _engine = new BackupEngine(_s, log);
            var rows = await Task.Run(() => { _engine.Discover(); return _s.Vms.Select(v => (v, h: _engine.Hints(v))).ToList(); });
            _s.Save();
            _grid.Rows.Clear();
            foreach (var (v, h) in rows.OrderBy(x => x.v.Order).ThenBy(x => x.v.Name))
            {
                int i = _grid.Rows.Add(v.State == VmState.Protected, v.Name, v.State, v.Order, v.Expires?.ToString("yyyy-MM-dd") ?? "", "");
                var row = _grid.Rows[i]; row.Tag = v;
                var info = new List<string>();
                if (v.State == VmState.New) info.Add(v.FirstBackupDone ? "NEW - backed up once, please decide" : "NEW - will get one safety backup");
                if (v.Missing) info.Add("NOT LISTED by VMware any more");
                info.Add(v.Running ? "running" : "off");
                info.AddRange(h);
                row.Cells["info"].Value = string.Join("; ", info);
            }
            StyleRows();
            Log($"{_s.Vms.Count} VM(s) known. Shaded rows are new and need your decision.");
            if (_engine.ListedCount == 0) Log("VMware returned no VMs. Click Log dump and send the zip.");
            _sizes.Clear(); DebounceSpace();
        }
        catch (Exception ex) { Log("Refresh failed: " + ex.Message); }
        finally { SetBusy(false); }
    }

    async Task RunBackup(bool dry)
    {
        if (_busy) return;
        Collect();
        var ids = _grid.Rows.Cast<DataGridViewRow>().Where(r => r.Tag is VmEntry && r.Cells["run"].Value is true).Select(r => ((VmEntry)r.Tag!).Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) { MessageBox.Show(this, "Tick at least one VM in the 'Back up' column.", Brand.Product); return; }
        if (!dry && !DriveHealthStore.Nudge(this, _s)) return;
        if (!dry && MessageBox.Show(this, $"This will shut down and restart {ids.Count} VM(s) while it copies them. Continue?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        SetBusy(true);
        TransferForm? tf = null;
        try
        {
            using var log = new RunLogger(dry ? "dryrun" : "run"); log.Line += Log;
            _engine = new BackupEngine(_s, log);
            if (!dry) { tf = new TransferForm(_engine); log.Line += tf.AddLog; tf.Show(this); }
            var sum = await Task.Run(() => _engine.Run(dry, ids));
            if (tf != null) { tf.Finish(sum); log.Line -= tf.AddLog; }
            else MessageBox.Show(this, sum.Failures == 0 ? "Finished with no failures." : $"{sum.Failures} failure(s). See the log.", Brand.Product);
        }
        catch (Exception ex) { Log("Run failed: " + ex.Message); tf?.Finish(new RunSummary()); }
        finally { SetBusy(false); _s = AppSettings.Shared; await RefreshVms(); }
    }

    void DebounceSpace() { _spaceTimer.Stop(); _spaceTimer.Start(); }

    static string Gb(long b) => (b / 1073741824.0).ToString("0.0") + " GB";

    /// <summary>Free-space check for the chosen destination against the ticked VMs.</summary>
    async Task UpdateSpace()
    {
        int gen = ++_spaceGen;
        var dest = _dest.Text.Trim();
        if (dest.Length == 0) { SetSpace("Choose a destination to check free space.", Role.Muted); return; }
        var picked = _grid.Rows.Cast<DataGridViewRow>()
            .Where(r => r.Tag is VmEntry && r.Cells["run"].Value is true).Select(r => (VmEntry)r.Tag!).ToList();
        SetSpace("Checking free space...", Role.Muted);
        int pct = _s.FreeSpaceHeadroomPct;
        var (ok, free, total, need, unknown, overlap) = await Task.Run(() =>
        {
            bool okSpace = BackupEngine.DiskSpace(dest, out var f, out var t);
            long sum = 0; int unk = 0; bool ov = false;
            foreach (var v in picked)
            {
                if (!File.Exists(v.FsVmx)) { unk++; continue; }
                var dir = Path.GetDirectoryName(v.FsVmx)!;
                try { if (BackupEngine.Overlaps(dir, dest)) ov = true; } catch { }
                long sz; bool hit; lock (_sizes) hit = _sizes.TryGetValue(dir, out sz);
                if (!hit) { sz = BackupEngine.DirSize(dir); lock (_sizes) _sizes[dir] = sz; }
                sum += sz;
            }
            return (okSpace, f, t, sum, unk, ov);
        });
        if (gen != _spaceGen) return;   // a newer check superseded this one
        if (!ok) { SetSpace("Can't read free space for this location (folder or share not reachable). Free-space checks will be skipped.", Role.Warn); return; }
        var head = BackupEngine.HeadroomFor(need, pct);
        var line = $"{Gb(free)} free of {Gb(total)}.";
        if (picked.Count == 0) { SetSpace(line + " Tick VMs to see whether they fit.", Role.Muted); return; }
        line += $" Ticked VMs need {Gb(need)} (+{Gb(head)} headroom).";
        if (need > 0)
        {
            var copies = Math.Floor((double)free / need);
            line += copies > 99 ? $" Plenty of room; you keep {_keep.Value}."
                                : $" Room for about {copies} full cop{(copies == 1 ? "y" : "ies")}; you keep {_keep.Value}.";
        }
        if (unknown > 0) line += $" {unknown} VM(s) not found on disk, not counted.";
        if (overlap) { SetSpace(line + " Destination is inside a VM folder - refused.", Role.Bad); return; }
        if (free >= need + head)
            SetSpace(line + (free >= need * _keep.Value + head ? " OK." : " This run fits, but not all retained copies at once - old ones are removed only after a new one verifies."),
                     free >= need * _keep.Value + head ? Role.Good : Role.Warn);
        else if (free >= need) SetSpace(line + " Tight: below the safety headroom, so some VMs may be skipped.", Role.Warn);
        else SetSpace(line + " NOT ENOUGH SPACE: VMs that don't fit will be skipped.", Role.Bad);
    }

    void SetSpace(string text, Role role)
    {
        if (InvokeRequired) { BeginInvoke(() => SetSpace(text, role)); return; }
        _space.Text = text; _space.Role = role;
    }

    void SetBusy(bool b) { _busy = b; foreach (var x in _btns) x.Enabled = !b; UseWaitCursor = b; }

    void ScheduleDialog()
    {
        Collect();
        using var f = SmallForm("Weekly schedule", 400, 250);
        var day = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(24, 52), Width = 150, FlatStyle = FlatStyle.Flat };
        day.Items.AddRange(new object[] { "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" }); day.SelectedItem = _s.Schedule.Day;
        var time = new Field { Location = new Point(190, 49), Width = 100, Text = _s.Schedule.Time };
        f.Controls.Add(new Lbl("Day", Role.Muted, 8.75f) { Location = new Point(24, 28) }); f.Controls.Add(day);
        f.Controls.Add(new Lbl("Time (HH:mm)", Role.Muted, 8.75f) { Location = new Point(190, 28) }); f.Controls.Add(time);
        var create = new FlatButton("Create / update", FlatButton.Kind.Primary) { Location = new Point(24, 112), MinWidth = 150 };
        var remove = new FlatButton("Remove") { Location = new Point(184, 112), MinWidth = 100 };
        create.Click += (_, _) => { _s.Schedule.Day = day.Text; _s.Schedule.Time = time.Text; _s.Save(); var r = Scheduler.Create(day.Text, time.Text); MessageBox.Show(f, r.Message, "Task Scheduler"); };
        remove.Click += (_, _) => MessageBox.Show(f, Scheduler.Remove().Message, "Task Scheduler");
        f.Controls.AddRange(new Control[] { create, remove });
        f.Controls.Add(new Lbl("Runs as SYSTEM and needs Administrator rights to create.", Role.Muted, 8.75f) { Location = new Point(24, 176) });
        Theme.Apply(f); day.BackColor = Theme.InputBg; day.ForeColor = Theme.Text;
        f.ShowDialog(this);
    }

    void EmailDialog()
    {
        var m = _s.Email;
        using var f = SmallForm("Email alert on failure (optional)", 470, 420);
        var en = new Check("Enable failure alerts") { Location = new Point(24, 18), Checked = m.Enabled };
        f.Controls.Add(en);
        Field T(string label, int y, string val, bool pw = false)
        {
            f.Controls.Add(new Lbl(label, Role.Muted, 8.75f) { Location = new Point(24, y + 10) });
            var t = new Field { Location = new Point(150, y), Width = 292, Text = val, UseSystemPasswordChar = pw }; f.Controls.Add(t); return t;
        }
        var host = T("SMTP host", 56, m.SmtpHost); var port = T("Port", 98, m.Port.ToString());
        var user = T("Gmail / user", 140, m.User); var pass = T("App password", 182, Secret.Unprotect(m.PasswordEnc), true);
        var from = T("From", 224, m.From); var to = T("To", 266, m.To);
        f.Controls.Add(new Lbl("Gmail needs an App Password (2-step verification on).", Role.Muted, 8.75f) { Location = new Point(24, 330) });
        bool save = false;
        var ok = new FlatButton("Save", FlatButton.Kind.Primary) { Location = new Point(342, 362), MinWidth = 100 };
        ok.Click += (_, _) => { save = true; f.Close(); };
        f.Controls.Add(ok);
        Theme.Apply(f);
        f.ShowDialog(this);
        if (save)
        {
            m.Enabled = en.Checked; m.SmtpHost = host.Text; m.Port = int.TryParse(port.Text, out var p) ? p : 587;
            m.User = user.Text; m.PasswordEnc = Secret.Protect(pass.Text); m.From = from.Text; m.To = to.Text; _s.Save();
        }
    }

    static Form SmallForm(string title, int w, int h) => new()
    {
        Text = title, ClientSize = new Size(w, h), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
        StartPosition = FormStartPosition.CenterParent, Font = new Font("Segoe UI", 9.5f), Icon = Brand.AppIcon(), BackColor = Theme.Bg, ShowInTaskbar = false
    };
}








