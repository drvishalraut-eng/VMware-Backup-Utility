namespace WhiteCoatFoundry.VmBackup;

/// <summary>Step-by-step interface: VMs, destination (with disk check), schedule, options, review.</summary>
public class WizardForm : Form
{
    static readonly string[] Titles = { "VMs", "Destination", "Schedule", "Options", "Review" };
    static readonly string[] Days = { "DAILY", "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" };
    static readonly string[] DayNames = { "Every day", "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

    AppSettings _s = AppSettings.Shared;
    readonly StepBar _steps = new() { Titles = Titles };
    readonly Panel _host = new() { Dock = DockStyle.Fill };
    readonly CardPanel[] _pages = new CardPanel[5];
    readonly FlatButton _back = new("Back"), _next = new("Next", FlatButton.Kind.Primary);
    readonly Lbl _err = new("", Role.Bad, 9.25f);
    readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);
    int _cur;
    bool _busy;

    // page 1
    readonly ThemedGrid _grid = new();
    readonly Lbl _p1Status = new("", Role.Muted, 9f);
    // page 2
    readonly Field _dest = new();
    readonly Spin _keep = new() { Minimum = 1, Maximum = 99 };
    readonly Lbl _space = new("Choose a destination to check free space.", Role.Muted, 9.5f);
    readonly Lbl _hTitle = new("Not checked yet", Role.Muted, 11f, true), _hDetail = new("", Role.Muted, 9f);
    readonly Check _override = new("I understand the risk - use this disk anyway") { Visible = false };
    readonly FlatButton _runHealth = new("Check the disk");
    readonly System.Windows.Forms.Timer _spaceTimer = new() { Interval = 500 };
    HealthResult? _health; string _healthFor = ""; int _spaceGen; bool _spaceBlocked;
    // page 3
    readonly Check _sched = new("Run this backup automatically (recurring job)");
    readonly Drop _day = new() { Width = 170 }, _start = new() { Width = 130 }, _end = new() { Width = 130 };
    readonly Check _win = new("Only start VMs inside an allowed window");
    readonly TableLayoutPanel _schedBox = new() { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top };
    // page 4
    readonly Check _restart = new("Turn VMs back on after the backup (recommended)"), _sum = new("Verify the copies with a checksum"), _hard = new("Allow a hard power-off if a VM will not shut down");
    readonly Drop _kind = new() { Width = 220 };
    readonly Spin _timeout = new() { Minimum = 1, Maximum = 120 };
    // page 5
    readonly Lbl _review = new("", Role.Text, 10f);
    readonly LogBox _reviewLog = new();
    readonly FlatButton _dry = new("Dry run"), _save = new("Save settings"), _go = new("Save and back up now", FlatButton.Kind.Primary);

    public WizardForm()
    {
        Text = $"{Brand.Company} - {Brand.Product}";
        Icon = Brand.AppIcon(); ClientSize = new Size(1080, 780); MinimumSize = new Size(940, 720);
        Font = new Font("Segoe UI", 9.5f); DoubleBuffered = true; StartPosition = FormStartPosition.CenterScreen;
        if (!Theme.Forced) Theme.Mode = _s.ThemeChoice == "day" ? ThemeMode.Day : _s.ThemeChoice == "night" ? ThemeMode.Night : Theme.FromWindows();

        // ---- header
        var header = new Panel { Dock = DockStyle.Top, Height = 76 };
        var logo = new PictureBox { Image = Brand.Logo(44), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(44, 44), Location = new Point(28, 16), BackColor = Color.Transparent };
        var t1 = new Lbl(Brand.Company.ToUpperInvariant(), Role.Accent, 8.5f, true) { Location = new Point(82, 15) };
        var t2 = new Lbl("Backup wizard", Role.Text, 16f, true) { Location = new Point(80, 30) };
        var adv = new FlatButton("Advanced view", FlatButton.Kind.Ghost) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        adv.Click += (_, _) => Shell.Switch(this, "advanced");
        var toggle = new ThemeToggle { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        header.Resize += (_, _) => { adv.Location = new Point(header.Width - 28 - adv.Width, 20); toggle.Location = new Point(adv.Left - toggle.Width - 8, 22); };
        header.Controls.AddRange(new Control[] { logo, t1, t2, toggle, adv });

        // ---- footer
        var foot = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 72, ColumnCount = 3, Padding = new Padding(28, 12, 28, 16) };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foot.Controls.Add(_back, 0, 0); _err.Anchor = AnchorStyles.Left; _err.Margin = new Padding(8, 0, 8, 0); _err.MaximumSize = new Size(640, 0); foot.Controls.Add(_err, 1, 0);
        _next.Margin = new Padding(0); _next.Anchor = AnchorStyles.Right; foot.Controls.Add(_next, 2, 0);
        _back.Click += (_, _) => Go(_cur - 1);
        _next.Click += async (_, _) => await NextAsync();

        // ---- body
        _steps.Dock = DockStyle.Top; _steps.Margin = new Padding(0);
        var stepWrap = new Panel { Dock = DockStyle.Top, Height = 66, Padding = new Padding(60, 4, 60, 0) };
        _steps.Dock = DockStyle.Fill; stepWrap.Controls.Add(_steps);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(28, 0, 28, 4) };
        body.Controls.Add(_host);
        BuildPage1(); BuildPage2(); BuildPage3(); BuildPage4(); BuildPage5();
        foreach (var p in _pages) { p.Dock = DockStyle.Fill; p.Visible = false; _host.Controls.Add(p); }

        Controls.Add(body); Controls.Add(stepWrap); Controls.Add(foot); Controls.Add(header);
        LoadFromSettings();
        Theme.Changed += OnTheme; FormClosed += (_, _) => Theme.Changed -= OnTheme;
        Theme.Apply(this);
        Shown += async (_, _) => { Theme.TitleBar(this); await RefreshVms(); };
        TrayHooks.Attach(this);
        Go(0);
    }

    void OnTheme()
    {
        if (IsDisposed) return;
        Theme.Apply(this); StyleRows();
        _s.ThemeChoice = Theme.Night ? "night" : "day";
        if (!_busy) { try { _s.Save(); } catch { } }
    }

    // ============================================================ navigation

    void Go(int i)
    {
        _cur = Math.Clamp(i, 0, _pages.Length - 1);
        for (int k = 0; k < _pages.Length; k++) _pages[k].Visible = k == _cur;
        _steps.Current = _cur; _err.Text = "";
        _back.Visible = _cur > 0; _next.Visible = _cur < _pages.Length - 1;
        if (_cur == 1) { DebounceSpace(); if (_dest.Text.Trim().Length > 0 && _healthFor != _dest.Text.Trim()) UseCachedOrRun(); }
        if (_cur == 4) BuildReview();
    }

    void Fail(string m) { _err.Text = m; }

    async Task NextAsync()
    {
        _err.Text = "";
        if (_busy) return;
        if (_cur == 0 && Ticked().Count == 0) { Fail("Tick at least one VM to back up."); return; }
        if (_cur == 1)
        {
            if (_dest.Text.Trim().Length == 0) { Fail("Choose where the backups should go."); return; }
            if (_spaceBlocked) { Fail("That destination is inside a VM folder. Choose another location."); return; }
            if (_health?.Level == Role.Bad && !_override.Checked) { _override.Visible = true; Fail("The disk check found a serious problem. Pick another disk, or tick the box to continue anyway."); return; }
        }
        Go(_cur + 1);
    }

    // ============================================================ page 1: VMs

    static CardPanel Page() => new() { Padding = new Padding(26, 20, 26, 18) };
    static Lbl Head(string t) => new(t, Role.Text, 14f, true);
    static Lbl Sub(string t) => new(t, Role.Muted, 9.5f) { MaximumSize = new Size(820, 0), Margin = new Padding(0, 2, 0, 12) };

    void BuildPage1()
    {
        var p = _pages[0] = Page();
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        t.Controls.Add(Head("Which VMs should be backed up?"));
        t.Controls.Add(Sub("Shared VMs come first. Ticked VMs are protected: they are backed up on every run. New VMs you leave unticked still get one safety backup before you decide."));
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
        var refresh = new FlatButton("Refresh from VMware"); refresh.Click += async (_, _) => await RefreshVms();
        var scan = new FlatButton("Find more VMs on disk..."); scan.Click += (_, _) => ScanForVms();
        var conn = new FlatButton("Connection...", FlatButton.Kind.Ghost); conn.Click += (_, _) => ConnectionDialog();
        _p1Status.Margin = new Padding(8, 10, 0, 0);
        FlatButton? dump = null; dump = new FlatButton("Log dump", FlatButton.Kind.Ghost); dump.Click += async (_, _) => await LogDump.RunUi(this, _s, dump);
        row.Controls.AddRange(new Control[] { refresh, scan, conn, dump, _p1Status });
        t.Controls.Add(row);
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "run", HeaderText = "BACK UP", Width = 78 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "VM", ReadOnly = true, Width = 170 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "where", HeaderText = "WHERE", ReadOnly = true, Width = 120 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "SIZE", ReadOnly = true, Width = 90 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "state", HeaderText = "STATUS", ReadOnly = true, Width = 100 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "info", HeaderText = "NOTES", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.EnableTicks();
        t.Controls.Add(_grid);
        p.Controls.Add(t);
    }

    List<VmEntry> Ticked() => _grid.Rows.Cast<DataGridViewRow>().Where(r => r.Tag is VmEntry && r.Cells["run"].Value is true).Select(r => (VmEntry)r.Tag!).ToList();

    async Task RefreshVms()
    {
        if (_busy) return;
        if (!File.Exists(_s.VmrunPath)) { _p1Status.Text = "vmrun.exe not found - open Connection... and set its path."; _p1Status.Role = Role.Warn; FillGrid(); return; }
        SetBusy(true); _p1Status.Role = Role.Muted; _p1Status.Text = "Asking VMware for its VMs...";
        try
        {
            using var log = new RunLogger("list");
            var eng = new BackupEngine(_s, log);
            var rows = await Task.Run(() => { eng.Discover(); return _s.Vms.ToDictionary(v => v.Id, v => eng.Hints(v)); });
            _s.Save(); _hints = rows;
            FillGrid();
            if (eng.ListedCount == 0) { _p1Status.Role = Role.Warn; _p1Status.Text = "VMware returned no VMs. Click Log dump and send me the zip."; }
        }
        catch (Exception ex) { _p1Status.Role = Role.Bad; _p1Status.Text = "Could not list VMs: " + ex.Message + "  (Log dump collects the details)"; }
        finally { SetBusy(false); }
    }

    Dictionary<string, List<string>> _hints = new();

    void FillGrid()
    {
        var keepTicks = _grid.Rows.Cast<DataGridViewRow>().Where(r => r.Tag is VmEntry).ToDictionary(r => ((VmEntry)r.Tag!).Id, r => r.Cells["run"].Value is true);
        _grid.Rows.Clear();
        foreach (var v in _s.Vms.OrderBy(v => v.Unregistered).ThenBy(v => v.Order).ThenBy(v => v.Name))
        {
            bool tick = keepTicks.TryGetValue(v.Id, out var k) ? k : v.State == VmState.Protected;
            int i = _grid.Rows.Add(tick, v.Name, v.Unregistered ? "Found on disk" : v.Id.StartsWith("[") ? "Shared (VMware)" : "My Computer (Workstation)", "...", v.State.ToString(), "");
            var row = _grid.Rows[i]; row.Tag = v;
            var info = new List<string>();
            if (v.State == VmState.New) info.Add(v.FirstBackupDone ? "NEW - backed up once, please decide" : "NEW - gets one safety backup");
            if (v.Missing) info.Add(v.Unregistered ? "folder not found" : "NOT LISTED by VMware any more");
            if (v.Unregistered) info.Add("VMware does not know this VM: it is never stopped or started; refused if it looks in use");
            else info.Add(v.Running ? "running" : "off");
            if (_hints.TryGetValue(v.Id, out var h)) info.AddRange(h);
            row.Cells["info"].Value = string.Join("; ", info);
        }
        StyleRows();
        _p1Status.Role = Role.Muted; _p1Status.Text = $"{_s.Vms.Count} VM(s) known.";
        _ = FillSizes();
    }

    async Task FillSizes()
    {
        var rows = _grid.Rows.Cast<DataGridViewRow>().Where(r => r.Tag is VmEntry).ToList();
        foreach (var r in rows)
        {
            var v = (VmEntry)r.Tag!;
            long sz = await Task.Run(() => { if (!File.Exists(v.FsVmx)) return -1L; var d = Path.GetDirectoryName(v.FsVmx)!; lock (_sizes) { if (_sizes.TryGetValue(d, out var c)) return c; } var n = BackupEngine.DirSize(d); lock (_sizes) _sizes[d] = n; return n; });
            if (IsDisposed || r.DataGridView == null) return;
            r.Cells["size"].Value = sz < 0 ? "-" : (sz / 1073741824.0).ToString("0.0") + " GB";
        }
    }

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

    void ScanForVms()
    {
        if (_busy) return;
        using var d = new ScanDialog(_s);
        if (d.ShowDialog(this) == DialogResult.OK) { _hints = _hints; _s.Save(); using var log = new RunLogger("list"); new BackupEngine(_s, log).Discover(); FillGrid(); }
    }

    void ConnectionDialog()
    {
        using var f = SmallForm("VMware connection", 520, 420);
        Field F(string label, int y, string val, bool pw = false)
        {
            f.Controls.Add(new Lbl(label, Role.Muted, 8.75f) { Location = new Point(24, y) });
            var x = new Field { Location = new Point(24, y + 20), Width = 470, Text = val, UseSystemPasswordChar = pw }; f.Controls.Add(x); return x;
        }
        var vm = F("vmrun.exe", 18, _s.VmrunPath); var url = F("Host URL", 86, _s.HostUrl); var user = F("Host user (leave empty if not needed)", 154, _s.HostUser); var pass = F("Host password (stored encrypted)", 222, Secret.Unprotect(_s.HostPasswordEnc), true);
        bool ok = false;
        var save = new FlatButton("Save", FlatButton.Kind.Primary) { Location = new Point(394, 346), MinWidth = 100 };
        save.Click += (_, _) => { ok = true; f.Close(); };
        f.Controls.Add(save); Theme.Apply(f); f.ShowDialog(this);
        if (ok) { _s.VmrunPath = vm.Text.Trim(); _s.HostUrl = url.Text.Trim(); _s.HostUser = user.Text.Trim(); _s.HostPasswordEnc = Secret.Protect(pass.Text); _s.Save(); _ = RefreshVms(); }
    }

    // ============================================================ page 2: destination + disk check

    void BuildPage2()
    {
        var p = _pages[1] = Page();
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var h = Head("Where should the backups go?"); t.Controls.Add(h); t.SetColumnSpan(h, 2);
        var s = Sub("Pick a drive or folder that is NOT the one the VMs live on. Each VM gets its own folder, with one dated sub-folder per backup."); t.Controls.Add(s); t.SetColumnSpan(s, 2);
        _dest.Dock = DockStyle.Fill; _dest.Margin = new Padding(0, 0, 8, 4); t.Controls.Add(_dest);
        var browse = new FlatButton("Browse...") { Margin = new Padding(0, 0, 0, 4) };
        browse.Click += (_, _) => { using var d = new FolderBrowserDialog { SelectedPath = _dest.Text }; if (d.ShowDialog() == DialogResult.OK) { _dest.Text = d.SelectedPath; UseCachedOrRun(); } };
        t.Controls.Add(browse);
        _space.MaximumSize = new Size(820, 0); _space.Margin = new Padding(2, 4, 0, 14); t.Controls.Add(_space); t.SetColumnSpan(_space, 2);
        var kr = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 14) };
        kr.Controls.Add(new Lbl("Copies to keep per VM", Role.Text) { Margin = new Padding(0, 10, 12, 0) }); kr.Controls.Add(_keep);
        kr.Controls.Add(new Lbl("Older copies are deleted only after the new one is verified.", Role.Muted, 9f) { Margin = new Padding(14, 11, 0, 0) });
        t.Controls.Add(kr); t.SetColumnSpan(kr, 2);

        var hc = new CardPanel { Dock = DockStyle.Top, Height = 170, Margin = new Padding(0), Padding = new Padding(18, 14, 18, 14) };
        var hl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
        hl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); hl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        hl.Controls.Add(new Lbl("Destination disk check", Role.Muted, 8.75f)); hl.Controls.Add(_runHealth); hl.SetRowSpan(_runHealth, 2);
        hl.Controls.Add(_hTitle);
        _hDetail.AutoSize = false; _hDetail.Size = new Size(780, 40); _hDetail.Margin = new Padding(0, 4, 0, 0); hl.Controls.Add(_hDetail); hl.SetColumnSpan(_hDetail, 2);
        _override.Margin = new Padding(0, 8, 0, 0); hl.Controls.Add(_override); hl.SetColumnSpan(_override, 2);
        hc.Controls.Add(hl); t.Controls.Add(hc); t.SetColumnSpan(hc, 2);
        p.Controls.Add(t);

        _dest.TextChanged += (_, _) => { _health = null; _healthFor = ""; _override.Visible = false; _override.Checked = false; DebounceSpace(); };
        _keep.ValueChanged += (_, _) => DebounceSpace();
        _spaceTimer.Tick += async (_, _) => { _spaceTimer.Stop(); await UpdateSpace(); };
        _runHealth.Click += async (_, _) => await RunHealth();
    }

    void DebounceSpace() { _spaceTimer.Stop(); _spaceTimer.Start(); }

    async Task UpdateSpace()
    {
        int gen = ++_spaceGen; var dest = _dest.Text; var picked = Ticked(); int keep = (int)_keep.Value; int pct = _s.FreeSpaceHeadroomPct;
        _space.Role = Role.Muted; _space.Text = dest.Trim().Length == 0 ? "Choose a destination to check free space." : "Checking free space...";
        var r = await Task.Run(() => SpaceCheck.Evaluate(dest, picked, keep, pct, _sizes));
        if (gen != _spaceGen || IsDisposed) return;
        _space.Text = r.Text; _space.Role = r.Level; _spaceBlocked = r.Blocked;
    }

    /// <summary>Shows this week's stored check at once; only runs the slow test (in the background, never blocking Next) when there is none.</summary>
    void UseCachedOrRun()
    {
        var dest = _dest.Text.Trim();
        if (dest.Length > 0 && DiskCheckCache.TryFresh(_s, dest, out var r, out var when)) ShowHealth(r, dest, when);
        else _ = RunHealth();
    }

    void ShowHealth(HealthResult r, string dest, DateTime when)
    {
        _health = r; _healthFor = dest;
        _hTitle.Role = r.Level; _hTitle.Text = (r.Level == Role.Warn ? "Caution - " : r.Level == Role.Bad ? "Problem - " : "") + r.Summary;
        _hDetail.Text = string.Join("   |   ", r.Details) + $"   |   checked {DiskCheckCache.Ago(when)}, repeated automatically every {Math.Max(1, _s.DiskCheckDays)} days";
        _override.Visible = r.Level == Role.Bad;
        _runHealth.Text = "Check again";
    }

    async Task RunHealth()
    {
        var dest = _dest.Text.Trim();
        if (dest.Length == 0) { _hTitle.Role = Role.Muted; _hTitle.Text = "Choose a destination first"; return; }
        _runHealth.Enabled = false; _hTitle.Role = Role.Muted; _hTitle.Text = "Checking the disk..."; _hDetail.Text = "Reading drive health and writing a small temporary test file (deleted afterwards).";
        try
        {
            var r = await Task.Run(() => DiskCheckCache.RunAndStore(_s, dest));
            if (IsDisposed || dest != _dest.Text.Trim()) return;
            ShowHealth(r, dest, DateTime.Now);
        }
        catch (Exception ex) { _hTitle.Role = Role.Warn; _hTitle.Text = "The disk check could not run"; _hDetail.Text = ex.Message; }
        finally { if (!IsDisposed) _runHealth.Enabled = true; }
    }

    // ============================================================ page 3: schedule

    static string HourText(int h) => $"{(h % 12 == 0 ? 12 : h % 12)}:00 {(h < 12 ? "AM" : "PM")}";

    void BuildPage3()
    {
        var p = _pages[2] = Page();
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        t.Controls.Add(Head("Make it a recurring job?"));
        t.Controls.Add(Sub("The job runs on its own through Windows Task Scheduler, even when nobody is logged in. Creating it needs this app to be run as Administrator."));
        t.Controls.Add(_sched);
        _schedBox.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); _schedBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _schedBox.Margin = new Padding(28, 12, 0, 0);
        void Row(string label, Control c) { _schedBox.Controls.Add(new Lbl(label, Role.Text) { Margin = new Padding(0, 8, 16, 0), Anchor = AnchorStyles.Left }); _schedBox.Controls.Add(c); }
        foreach (var n in DayNames) _day.Items.Add(n);
        for (int h = 0; h < 24; h++) { _start.Items.Add(HourText(h)); _end.Items.Add(HourText(h)); }
        Row("Repeat", _day); Row("Start at", _start);
        _schedBox.Controls.Add(new Control { Height = 6 }); _schedBox.Controls.Add(new Control { Height = 6 });
        _schedBox.Controls.Add(_win); _schedBox.SetColumnSpan(_win, 2);
        Row("Window closes at", _end);
        var note = new Lbl("With the window on, the job will not start a VM that it expects to be unable to finish (and restart) before the window closes. That VM waits for the next run, so a VM is never left off past your quiet hours. It learns your disk's speed from earlier backups; the first run is allowed to go ahead.\n12:00 AM is midnight and 12:00 PM is noon.", Role.Muted, 9f) { MaximumSize = new Size(780, 0), Margin = new Padding(0, 14, 0, 0) };
        _schedBox.Controls.Add(note); _schedBox.SetColumnSpan(note, 2);
        t.Controls.Add(_schedBox);
        p.Controls.Add(t);
        _sched.CheckedChanged += (_, _) => SchedEnable();
        _win.CheckedChanged += (_, _) => SchedEnable();
    }

    void SchedEnable() { foreach (Control c in _schedBox.Controls) if (c != _win) c.Enabled = _sched.Checked; _win.Enabled = _sched.Checked; _end.Enabled = _sched.Checked && _win.Checked; }

    // ============================================================ page 4: options

    void BuildPage4()
    {
        var p = _pages[3] = Page();
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        t.Controls.Add(Head("Options"));
        t.Controls.Add(Sub("File count and total size are always compared after every copy."));
        t.Controls.Add(_restart);
        t.Controls.Add(new Lbl("VMs that were running are started again when their backup is done, even if something goes wrong. VMs that were already off stay off.", Role.Muted, 9f) { MaximumSize = new Size(780, 0), Margin = new Padding(28, 0, 0, 14) });
        t.Controls.Add(_sum);
        _kind.Items.AddRange(new object[] { "CRC32 - fast", "SHA-256 - strongest" });
        var kr = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(28, 2, 0, 0) };
        kr.Controls.Add(new Lbl("Method", Role.Text) { Margin = new Padding(0, 8, 12, 0) }); kr.Controls.Add(_kind); t.Controls.Add(kr);
        t.Controls.Add(new Lbl("Compares every .vmdk disk file of the copy against the original while the VM is still off, so it adds downtime. Off is fine for most setups.", Role.Muted, 9f) { MaximumSize = new Size(780, 0), Margin = new Padding(28, 2, 0, 14) });
        var tr = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        tr.Controls.Add(new Lbl("Wait up to", Role.Text) { Margin = new Padding(0, 10, 10, 0) }); tr.Controls.Add(_timeout); tr.Controls.Add(new Lbl("minutes for a VM to shut down cleanly", Role.Text) { Margin = new Padding(10, 10, 0, 0) });
        t.Controls.Add(tr);
        t.Controls.Add(_hard);
        t.Controls.Add(new Lbl("Off by default. If a VM will not shut down on its own, it is refused and left alone unless this is on.", Role.Muted, 9f) { MaximumSize = new Size(780, 0), Margin = new Padding(28, 0, 0, 14) });
        var bg = new FlatButton("Tray, start with Windows, watcher, notifications..."); bg.Click += (_, _) => { using var d = new BackgroundDialog(); d.ShowDialog(this); };
        t.Controls.Add(bg);
        t.Controls.Add(new Lbl("Email alerts for failures are in the Advanced view.", Role.Muted, 9f) { Margin = new Padding(0, 10, 0, 0) });
        p.Controls.Add(t);
        _sum.CheckedChanged += (_, _) => _kind.Enabled = _sum.Checked;
        _restart.CheckedChanged += (_, _) =>
        {
            if (_restart.Checked || _loading) return;
            if (MessageBox.Show(this, "VMs that are running now will stay OFF after their backup until someone starts them. Servers that other people depend on would go offline.\n\nTurn this off anyway?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                _restart.Checked = true;
        };
    }

    // ============================================================ page 5: review

    void BuildPage5()
    {
        var p = _pages[4] = Page();
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.Controls.Add(Head("Review"));
        _review.MaximumSize = new Size(840, 0); _review.Margin = new Padding(0, 6, 0, 10); t.Controls.Add(_review);
        _reviewLog.Dock = DockStyle.Fill; t.Controls.Add(_reviewLog);
        var bar = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0), WrapContents = false };
        bar.Controls.AddRange(new Control[] { _dry, _save, _go });
        t.Controls.Add(bar);
        p.Controls.Add(t);
        _dry.Click += async (_, _) => await DryRun();
        _save.Click += (_, _) => { if (Apply(out var msg)) MessageBox.Show(this, "Settings saved." + (msg.Length > 0 ? "\n\n" + msg : ""), Brand.Product); };
        _go.Click += async (_, _) => await BackupNow();
    }

    string DayName() => DayNames[Math.Max(0, _day.SelectedIndex)];

    void BuildReview()
    {
        var picked = Ticked();
        var l = new List<string>
        {
            $"VMs:  {string.Join(", ", picked.Select(v => v.Name))}",
            $"Destination:  {_dest.Text.Trim()}   (keep {_keep.Value} cop{(_keep.Value == 1 ? "y" : "ies")} per VM)",
            $"Disk check:  {(_health == null ? "not run" : _hTitle.Text)}",
            _sched.Checked ? $"Recurring job:  {DayName()} at {_start.Text}" + (_win.Checked ? $", only inside the window until {_end.Text}" : "") : "Recurring job:  none (runs only when you start it)",
            $"After the backup:  {(_restart.Checked ? "VMs that were running are turned back on" : "VMs are LEFT OFF")}",
            $"Checksum:  {(_sum.Checked ? (_kind.SelectedIndex == 0 ? "CRC32" : "SHA-256") + " of .vmdk files (adds downtime)" : "off - file count and size only")}",
            $"Shutdown:  wait {_timeout.Value} min, hard power-off {(_hard.Checked ? "allowed" : "not allowed")}",
        };
        _review.Text = string.Join("\n", l);
        _reviewLog.Clear();
    }

    // ============================================================ apply / run

    bool _loading;

    void LoadFromSettings()
    {
        _loading = true;
        _dest.Text = _s.Destination; _keep.Value = _s.RetentionCount;
        _sched.Checked = _s.Schedule.Enabled;
        _day.SelectedIndex = Math.Max(0, Array.IndexOf(Days, _s.Schedule.Day.ToUpperInvariant()));
        _start.SelectedIndex = HourIndex(_s.Schedule.Time, 2); _end.SelectedIndex = HourIndex(_s.Schedule.WindowEnd, 6);
        _win.Checked = _s.Schedule.WindowEnabled; SchedEnable();
        _restart.Checked = _s.RestartAfter; _sum.Checked = _s.VerifyHash; _kind.SelectedIndex = _s.ChecksumKind.Equals("crc32", StringComparison.OrdinalIgnoreCase) ? 0 : 1; _kind.Enabled = _sum.Checked;
        _timeout.Value = Math.Max(1, _s.ShutdownTimeoutSec / 60); _hard.Checked = _s.AllowHardStop;
        _loading = false;
    }

    static int HourIndex(string hhmm, int fallback) => TimeSpan.TryParse(hhmm, out var t) ? Math.Clamp((int)Math.Round(t.TotalHours) % 24, 0, 23) : fallback;

    bool Apply(out string message)
    {
        message = "";
        _s.Destination = _dest.Text.Trim(); _s.RetentionCount = (int)_keep.Value;
        _s.RestartAfter = _restart.Checked; _s.VerifyHash = _sum.Checked; _s.ChecksumKind = _kind.SelectedIndex == 0 ? "crc32" : "sha256";
        _s.ShutdownTimeoutSec = (int)_timeout.Value * 60; _s.AllowHardStop = _hard.Checked;
        _s.ThemeChoice = Theme.Night ? "night" : "day"; _s.UiMode = "wizard";
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Tag is not VmEntry v) continue;
            bool on = r.Cells["run"].Value is true;
            if (on && v.State != VmState.Protected) { v.State = VmState.Protected; v.Expires = null; }
            else if (!on && v.State == VmState.Protected) v.State = VmState.Ignored;
        }
        var sc = _s.Schedule;
        sc.Day = Days[Math.Max(0, _day.SelectedIndex)]; sc.Time = $"{Math.Max(0, _start.SelectedIndex):00}:00";
        sc.WindowEnabled = _win.Checked; sc.WindowEnd = $"{Math.Max(0, _end.SelectedIndex):00}:00";
        if (_sched.Checked)
        {
            var r = Scheduler.Create(sc.Day, sc.Time); sc.Enabled = r.Ok;
            message = r.Ok ? $"Recurring job created: {DayName()} at {_start.Text}." : "The recurring job could NOT be created:\n" + r.Message;
        }
        else if (sc.Enabled) { var r = Scheduler.Remove(); sc.Enabled = !r.Ok; message = r.Ok ? "The recurring job was removed." : "The old recurring job could not be removed:\n" + r.Message; }
        try { _s.Save(); } catch (Exception ex) { MessageBox.Show(this, "Could not save settings: " + ex.Message, Brand.Product); return false; }
        return true;
    }

    async Task DryRun()
    {
        if (_busy || !Apply(out _)) return;
        SetBusy(true); _reviewLog.Clear();
        try
        {
            using var log = new RunLogger("dryrun"); log.Line += AddReviewLog;
            var ids = Ticked().Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await Task.Run(() => new BackupEngine(_s, log).Run(true, ids));
        }
        catch (Exception ex) { AddReviewLog("Dry run failed: " + ex.Message); }
        finally { SetBusy(false); }
    }

    void AddReviewLog(string m)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => AddReviewLog(m)); return; }
        _reviewLog.Add(System.Text.RegularExpressions.Regex.Replace(m, @"^\d{4}-\d\d-\d\d\s+", ""));
    }

    async Task BackupNow()
    {
        if (_busy) return;
        var ids = Ticked().Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (MessageBox.Show(this, $"This will shut down {ids.Count} VM(s) that are running, copy them, and {(_restart.Checked ? "start them again" : "LEAVE THEM OFF")}. Continue?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (!Apply(out var msg)) return;
        if (msg.Length > 0) AddReviewLog(msg.Replace('\n', ' '));
        SetBusy(true);
        TransferForm? tf = null;
        try
        {
            using var log = new RunLogger("run"); log.Line += AddReviewLog;
            var eng = new BackupEngine(_s, log);
            tf = new TransferForm(eng); log.Line += tf.AddLog; tf.Show(this);
            var sum = await Task.Run(() => eng.Run(false, ids));
            tf.Finish(sum); log.Line -= tf.AddLog;
        }
        catch (Exception ex) { AddReviewLog("Run failed: " + ex.Message); tf?.Finish(new RunSummary()); }
        finally { SetBusy(false); }
    }

    void SetBusy(bool b) { _busy = b; _next.Enabled = _back.Enabled = _dry.Enabled = _save.Enabled = _go.Enabled = !b; UseWaitCursor = b; }

    static Form SmallForm(string title, int w, int h) => new()
    {
        Text = title, ClientSize = new Size(w, h), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
        StartPosition = FormStartPosition.CenterParent, Font = new Font("Segoe UI", 9.5f), Icon = Brand.AppIcon(), BackColor = Theme.Bg, ShowInTaskbar = false
    };

    /// <summary>Test helper: jump straight to a page.</summary>
    public void ShowPage(int i) => Go(i);
}

/// <summary>Disk scan for VMs that VMware does not list, with a list of excluded locations.</summary>
public class ScanDialog : Form
{
    readonly AppSettings _s;
    readonly ThemedList _roots = new() { Height = 92 }, _skip = new() { Height = 92 }, _found = new() { SelectionMode = SelectionMode.MultiExtended };
    readonly Lbl _status = new("", Role.Muted, 9f);
    readonly FlatButton _scan = new("Scan", FlatButton.Kind.Primary), _add = new("Add selected VMs");
    CancellationTokenSource? _cts;

    public ScanDialog(AppSettings s)
    {
        _s = s;
        Text = "Find more VMs on disk"; Icon = Brand.AppIcon(); ClientSize = new Size(660, 700);
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9.5f); BackColor = Theme.Bg;
        if (_s.ScanRoots.Count == 0) foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)) _s.ScanRoots.Add(d.Name);

        var card = new CardPanel { Location = new Point(20, 16), Size = new Size(620, 618) };
        var y = 4;
        Lbl L(string t, Role r = Role.Muted, float sz = 9f, bool b = false) { var l = new Lbl(t, r, sz, b) { Location = new Point(0, y) }; card.Controls.Add(l); return l; }
        L("Scan for VMs that VMware does not list", Role.Text, 11f, true); y += 26;
        L("Found VMs are never stopped or started by this app. They are refused if they look in use."); y += 28;
        L("Look in", Role.Text, 9.5f, true); y += 22;
        Place(_roots, 0, y, 578); y += 98; AddRemove(_roots, y, true); y += 40;
        L("Skip these locations", Role.Text, 9.5f, true); y += 22;
        Place(_skip, 0, y, 578); y += 98; AddRemove(_skip, y, false); y += 40;
        _scan.Location = new Point(0, y); card.Controls.Add(_scan); _status.Location = new Point(110, y + 9); card.Controls.Add(_status); y += 46;
        Place(_found, 0, y, 578); _found.Height = 120; y += 126;
        _add.Location = new Point(0, y); _add.Enabled = false; card.Controls.Add(_add);
        foreach (var r in _s.ScanRoots) _roots.Items.Add(r);
        foreach (var r in _s.ExcludedPaths) _skip.Items.Add(r);
        Controls.Add(card);
        var close = new FlatButton("Close") { Location = new Point(540, 650) }; close.Click += (_, _) => Close(); Controls.Add(close);

        _scan.Click += async (_, _) => await Scan();
        _add.Click += (_, _) => AddSelected();
        FormClosing += (_, _) => { _cts?.Cancel(); Save(); };
        Theme.Apply(this);
        Shown += (_, _) => Theme.TitleBar(this);

        void Place(Control c, int x, int yy, int w) { c.SetBounds(x, yy, w, c.Height); card.Controls.Add(c); }
        void AddRemove(ThemedList list, int yy, bool roots)
        {
            var a = new FlatButton("Add folder...") { Location = new Point(0, yy) };
            var r = new FlatButton("Remove", FlatButton.Kind.Ghost) { Location = new Point(120, yy) };
            a.Click += (_, _) => { using var d = new FolderBrowserDialog(); if (d.ShowDialog() == DialogResult.OK && !list.Items.Contains(d.SelectedPath)) list.Items.Add(d.SelectedPath); };
            r.Click += (_, _) => { if (list.SelectedIndex >= 0) list.Items.RemoveAt(list.SelectedIndex); };
            card.Controls.Add(a); card.Controls.Add(r);
        }
    }

    void Save() { _s.ScanRoots = _roots.Items.Cast<string>().ToList(); _s.ExcludedPaths = _skip.Items.Cast<string>().ToList(); _s.Save(); }

    async Task Scan()
    {
        Save(); _found.Items.Clear(); _add.Enabled = false; _scan.Enabled = false;
        _cts = new CancellationTokenSource(); var ct = _cts.Token;
        var roots = _s.ScanRoots.ToList(); var ex = _s.ExcludedPaths.ToList();
        var last = DateTime.MinValue;
        var found = await Task.Run(() => DiskScan.Find(roots, ex, ct, d => { if ((DateTime.Now - last).TotalMilliseconds > 200 && !IsDisposed) { last = DateTime.Now; try { BeginInvoke(() => _status.Text = "Looking in " + Trim(d)); } catch { } } }));
        if (IsDisposed) return;
        var known = _s.Vms.Select(v => v.FsVmx).Concat(_s.Vms.Select(v => v.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = found.Where(f => !known.Contains(f)).ToList();
        foreach (var f in fresh) _found.Items.Add(f);
        _status.Text = fresh.Count == 0 ? $"Nothing new found ({found.Count - fresh.Count} already known)." : $"{fresh.Count} new VM(s) found. Select the ones to add.";
        if (fresh.Count > 0) { for (int i = 0; i < _found.Items.Count; i++) _found.SetSelected(i, true); _add.Enabled = true; }
        _scan.Enabled = true;
    }

    static string Trim(string d) => d.Length > 60 ? "..." + d[^57..] : d;

    void AddSelected()
    {
        foreach (string p in _found.SelectedItems.Cast<string>().ToList())
        {
            _s.Vms.Add(new VmEntry { Id = p, FsVmx = p, Name = Path.GetFileNameWithoutExtension(p), Unregistered = true, State = VmState.New, FirstSeen = DateTime.Now });
            _found.Items.Remove(p);
        }
        _s.Save(); DialogResult = DialogResult.OK; Close();
    }
}
















