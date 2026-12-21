namespace WhiteCoatFoundry.VmBackup;

/// <summary>The card on the home screens. Click it to open the drive health window.</summary>
public class DriveCard : CardPanel
{
    readonly Lbl _title = new("Drive health", Role.Text, 11f, true), _sum = new("", Role.Muted, 9.5f);
    readonly FlatButton _open = new("Open", FlatButton.Kind.Secondary);

    public DriveCard()
    {
        Dock = DockStyle.Top; Height = 96; Cursor = Cursors.Hand; Padding = new Padding(18, 12, 18, 12);
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Color.Transparent };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _sum.MaximumSize = new Size(560, 0); _sum.Margin = new Padding(0, 2, 0, 0);
        t.Controls.Add(_title, 0, 0); t.Controls.Add(_sum, 0, 1); t.Controls.Add(_open, 1, 0); t.SetRowSpan(_open, 2);
        Controls.Add(t);
        _open.Anchor = AnchorStyles.Right;
        foreach (Control c in new Control[] { this, t, _title, _sum, _open }) c.Click += (_, _) => DriveHealthForm.ShowSingle(FindForm());
        DriveHealthStore.Changed += Refresh;
        Disposed += (_, _) => DriveHealthStore.Changed -= Refresh;
        Refresh();
    }

    public void Refresh()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { if (IsHandleCreated) BeginInvoke(Refresh); return; }
        var (text, role) = DriveHealthStore.Summary(AppSettings.Shared);
        _sum.Text = text; _sum.Role = role;
    }
}

/// <summary>Every attached drive with its health, plus a speed test per drive (only when clicked).</summary>
public class DriveHealthForm : Form
{
    static DriveHealthForm? _one;
    public static void ShowSingle(Form? owner)
    {
        if (_one is { IsDisposed: false }) { if (_one.WindowState == FormWindowState.Minimized) _one.WindowState = FormWindowState.Normal; _one.Show(); _one.Activate(); return; }
        _one = new DriveHealthForm(); _one.Show();
    }

    readonly ThemedGrid _grid = new() { Dock = DockStyle.Fill };
    readonly FlatButton _scan = new("Scan all drives", FlatButton.Kind.Primary), _close = new("Close");
    readonly Lbl _status = new("", Role.Muted, 9.5f);
    bool _busy;

    public DriveHealthForm()
    {
        Text = $"{Brand.Company} - Drive health"; Icon = Brand.AppIcon(); ClientSize = new Size(1120, 560); MinimumSize = new Size(1000, 420);
        StartPosition = FormStartPosition.CenterScreen; Font = new Font("Segoe UI", 9.5f); BackColor = Theme.Bg; DoubleBuffered = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(24, 18, 24, 18) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.Controls.Add(new Lbl("Drive health", Role.Text, 18f, true));
        root.Controls.Add(new Lbl("Read from Windows storage when you click Scan, and before a backup if a drive has not been checked for a week. The speed test writes a 192 MB temporary file, only when you click it on a drive.", Role.Muted, 9.5f) { MaximumSize = new Size(940, 0), Margin = new Padding(0, 2, 0, 12) });

        var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "drive", HeaderText = "DRIVE", ReadOnly = true, Width = 240 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "letters", HeaderText = "LETTERS", ReadOnly = true, Width = 64 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "type", HeaderText = "TYPE", ReadOnly = true, Width = 72 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "SIZE", ReadOnly = true, Width = 72 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "detail", HeaderText = "DETAILS", ReadOnly = true, Width = 150 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "health", HeaderText = "HEALTH", ReadOnly = true, Width = 76 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "checked", HeaderText = "CHECKED", ReadOnly = true, Width = 86 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "speed", HeaderText = "SPEED", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "test", HeaderText = "", ReadOnly = true, Width = 96 });
        card.Controls.Add(_grid);
        root.Controls.Add(card);

        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 12, 0, 0) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _status.Anchor = AnchorStyles.Left; _status.Margin = new Padding(14, 0, 0, 0);
        _close.Margin = new Padding(8, 0, 0, 0);
        var right = new FlowLayoutPanel { AutoSize = true, WrapContents = false }; right.Controls.Add(_close);
        bar.Controls.Add(_scan, 0, 0); bar.Controls.Add(_status, 1, 0); bar.Controls.Add(right, 2, 0);
        root.Controls.Add(bar);
        Controls.Add(root);

        _scan.Click += async (_, _) => await ScanAll();
        _close.Click += (_, _) => Close();
        _grid.CellClick += async (_, e) => { if (e.RowIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "test" && _grid.Rows[e.RowIndex].Tag is DriveRecord d) await RunSpeed(d, e.RowIndex); };
        _grid.CellMouseMove += (_, e) => _grid.Cursor = e.RowIndex >= 0 && e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "test" ? Cursors.Hand : Cursors.Default;

        Theme.Changed += OnTheme; FormClosed += (_, _) => Theme.Changed -= OnTheme;
        Theme.Apply(this); Shown += (_, _) => Theme.TitleBar(this);
        TrayHooks.Attach(this);
        Fill();
        if (AppSettings.Shared.Drives.Count == 0) Shown += async (_, _) => await ScanAll();
    }

    void OnTheme() { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { Theme.Apply(this); Fill(); }); }

    void Fill()
    {
        var s = AppSettings.Shared;
        var target = DriveHealthStore.For(s, s.Destination);
        _grid.Rows.Clear();
        foreach (var d in DriveHealthStore.All(s))
        {
            var (lvl, text, note) = DriveHealthStore.Evaluate(d);
            var tags = new List<string>();
            if (target == d) tags.Add("backup target");
            if (d.Letters.Split(',').Contains(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))?[..1] ?? "C")) tags.Add("system");
            if ((DateTime.Now - d.FirstSeen).TotalDays < 7) tags.Add("new");
            string size = d.SizeBytes >= 1L << 40 ? $"{d.SizeBytes / 1099511627776.0:0.0} TB" : $"{d.SizeBytes / 1073741824.0:0} GB";
            string type = (d.Media is "" or "Unspecified" ? d.Bus : d.Media) + (d.Bus.Length > 0 && d.Media.Length > 0 && d.Media != "Unspecified" && d.Bus is "RAID" or "Virtual" ? " / " + d.Bus : "");
            string speed = d.SpeedAt is DateTime at ? $"write {d.SpeedW:0} / read {d.SpeedR:0} MB/s{(d.SpeedOk ? "" : " - DATA MISMATCH")}  ({DriveHealthStore.Ago(at)})" : "not tested";
            int i = _grid.Rows.Add(d.Name + (tags.Count > 0 ? "  [" + string.Join(", ", tags) + "]" : ""), d.Letters.Replace(",", ", "), type, size, note, text, d.CheckedAt == default ? "never" : DriveHealthStore.Ago(d.CheckedAt), speed, d.Letters.Length > 0 ? "Test speed" : "no letter");
            var row = _grid.Rows[i]; row.Tag = d;
            row.Cells["health"].Style.ForeColor = lvl == Role.Good ? Theme.Good : lvl == Role.Warn ? Theme.Warn : lvl == Role.Bad ? Theme.Bad : Theme.Muted;
            row.Cells["test"].Style.ForeColor = d.Letters.Length > 0 ? Theme.Accent : Theme.Muted;
            if (!d.SpeedOk && d.SpeedAt != null) row.Cells["speed"].Style.ForeColor = Theme.Bad;
        }
        var (st, role) = DriveHealthStore.Summary(s);
        if (!_busy) { _status.Text = st; _status.Role = role; }
    }

    async Task ScanAll()
    {
        if (_busy) return; _busy = true; _scan.Enabled = false; _status.Role = Role.Muted; _status.Text = "Reading drive health from Windows...";
        try { await Task.Run(() => DriveHealthStore.Scan(AppSettings.Shared)); }
        catch (Exception ex) { _status.Role = Role.Bad; _status.Text = "Scan failed: " + ex.Message; _busy = false; _scan.Enabled = true; return; }
        _busy = false; _scan.Enabled = true;
        if (!IsDisposed) Fill();
    }

    async Task RunSpeed(DriveRecord d, int row)
    {
        if (_busy) return; _busy = true; _scan.Enabled = false;
        _grid.Rows[row].Cells["speed"].Value = "testing..."; _status.Role = Role.Muted; _status.Text = $"Speed test on {d.Name} - writing and reading back 192 MB...";
        try { await Task.Run(() => DriveHealthStore.Speed(AppSettings.Shared, d)); }
        catch (Exception ex) { _grid.Rows[row].Cells["speed"].Value = "could not test"; _status.Role = Role.Warn; _status.Text = ex.Message; _busy = false; _scan.Enabled = true; return; }
        _busy = false; _scan.Enabled = true;
        if (!IsDisposed) Fill();
    }
}









