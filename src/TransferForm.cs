namespace WhiteCoatFoundry.VmBackup;

/// <summary>Live transfer window: progress, speed, time left, throughput graph, queue and running log.</summary>
public class TransferForm : Form
{
    static readonly string[] Phases = { "Shutdown", "Copy", "Verify", "Restart" };
    readonly BackupEngine? _eng;
    readonly Lbl _vm = new("Starting...", Role.Text, 18f, true), _of = new("", Role.Muted, 10f), _pct = new("0%", Role.Text, 20f, true);
    readonly Chip[] _chips = Phases.Select(p => new Chip(p)).ToArray();
    readonly ProgressBarEx _bar = new();
    readonly Tile _speed = new("Speed"), _left = new("Time remaining"), _copied = new("Copied"), _elapsed = new("Elapsed");
    readonly Graph _graph = new();
    readonly Lbl _peak = new("peak -", Role.Muted, 8.5f), _avg = new("avg -", Role.Muted, 8.5f);
    readonly QueueList _queue = new();
    readonly LogBox _log = new();
    readonly FlatButton _pause = new("Pause"), _cancel = new("Cancel after this VM"), _close = new("Close", FlatButton.Kind.Primary);
    readonly Lbl _note = new("VM stays off until the copy is verified, then restarts.", Role.Muted, 8.5f);
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    readonly DateTime _start = DateTime.Now;
    volatile TransferInfo? _latest;
    DateTime _latestAt = DateTime.Now;
    string _lastVm = "";
    long _lastCopied; double _ema, _peakV, _sumV; int _n;
    bool _finished, _paused;

    readonly bool _detached;
    /// <param name="detached">opened from the tray onto a run the tray owns: closing it only closes the view</param>
    public TransferForm(BackupEngine? eng, bool detached = false)
    {
        _eng = eng; _detached = detached;
        Text = $"{Brand.Company} - {Brand.Product} - Transfer";
        Icon = Brand.AppIcon(); ClientSize = new Size(820, 760); MinimumSize = new Size(760, 700);
        StartPosition = FormStartPosition.CenterParent; Font = new Font("Segoe UI", 9.5f); DoubleBuffered = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(24, 16, 24, 20) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 230));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));

        // top bar
        var top = new Panel { Dock = DockStyle.Fill };
        var logo = new PictureBox { Image = Brand.Logo(28), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(28, 28), Location = new Point(0, 6), BackColor = Color.Transparent };
        var title = new Lbl($"{Brand.Company}  \u00B7  VM Backup  \u00B7  Transfer", Role.Muted, 9.5f) { Location = new Point(36, 11) };
        var toggle = new ThemeToggle { Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(top.Width - 74, 4) };
        top.Resize += (_, _) => toggle.Left = top.Width - toggle.Width - 4;
        top.Controls.AddRange(new Control[] { logo, title, toggle });
        root.Controls.Add(top);

        // header card
        var head = new CardPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 12) };
        var h = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true };
        var line1 = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, AutoSize = true };
        line1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); line1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); line1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _of.Margin = new Padding(10, 12, 0, 0); _pct.Anchor = AnchorStyles.Right;
        line1.Controls.Add(_vm); line1.Controls.Add(_of); line1.Controls.Add(_pct);
        h.Controls.Add(line1);
        var chips = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 6, 0, 8) };
        chips.Controls.AddRange(_chips);
        h.Controls.Add(chips);
        _bar.Dock = DockStyle.Top; _bar.Margin = new Padding(0, 0, 0, 14); h.Controls.Add(_bar);
        var tiles = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, Height = 66 };
        for (int i = 0; i < 4; i++) tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        foreach (var t in new[] { _speed, _left, _copied, _elapsed }) { t.Dock = DockStyle.Fill; tiles.Controls.Add(t); }
        _elapsed.Margin = new Padding(0);
        h.Controls.Add(tiles);
        head.Controls.Add(h); root.Controls.Add(head);

        // graph + queue
        var mid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0, 0, 0, 12) };
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62)); mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        var gc = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0) };
        var gt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        gt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); gt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        gt.RowStyles.Add(new RowStyle(SizeType.AutoSize)); gt.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); gt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var gh = new Lbl("Throughput (MB/s, last 2 minutes)", Role.Muted, 8.75f); gt.Controls.Add(gh); gt.SetColumnSpan(gh, 2);
        _graph.Dock = DockStyle.Fill; _graph.Margin = new Padding(0, 6, 0, 6); gt.Controls.Add(_graph); gt.SetColumnSpan(_graph, 2);
        _avg.Anchor = AnchorStyles.Right; gt.Controls.Add(_peak); gt.Controls.Add(_avg);
        gc.Controls.Add(gt); mid.Controls.Add(gc);
        var qc = new CardPanel { Dock = DockStyle.Fill };
        var qt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        qt.RowStyles.Add(new RowStyle(SizeType.AutoSize)); qt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        qt.Controls.Add(new Lbl("Queue", Role.Muted, 8.75f)); _queue.Dock = DockStyle.Fill; _queue.Margin = new Padding(0, 8, 0, 0); qt.Controls.Add(_queue);
        qc.Controls.Add(qt); mid.Controls.Add(qc);
        root.Controls.Add(mid);

        // activity
        var ac = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
        var at = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        at.RowStyles.Add(new RowStyle(SizeType.AutoSize)); at.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        at.Controls.Add(new Lbl("Activity", Role.Muted, 8.75f)); _log.Dock = DockStyle.Fill; _log.Margin = new Padding(0, 8, 0, 0); at.Controls.Add(_log);
        ac.Controls.Add(at); root.Controls.Add(ac);

        // buttons
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var left = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        left.Controls.Add(_pause); left.Controls.Add(_cancel);
        _note.Anchor = AnchorStyles.Right; _note.Margin = new Padding(0, 0, 12, 0);
        _close.Visible = false; _close.Anchor = AnchorStyles.Right;
        bar.Controls.Add(left); bar.Controls.Add(_note); bar.Controls.Add(_close);
        root.Controls.Add(bar);
        Controls.Add(root);

        _pause.Click += (_, _) => { _paused = !_paused; _eng?.SetPaused(_paused); _pause.Text = _paused ? "Resume" : "Pause"; _note.Text = _paused ? "Paused. The VM stays off until you resume." : "VM stays off until the copy is verified, then restarts."; };
        _cancel.Click += (_, _) => { if (_eng != null) _eng.CancelRequested = true; _cancel.Enabled = false; _cancel.Text = "Stopping after this VM..."; AddLog("Cancel requested: the VM being copied will finish and restart; the rest are skipped."); };
        _close.Click += (_, _) => Close();
        _pause.Enabled = false;

        if (_eng != null) _eng.Transfer += OnTransfer;
        _tick.Tick += (_, _) => Sample();
        _tick.Start();
        Theme.Changed += OnTheme;
        Theme.Apply(this);
        Shown += (_, _) => Theme.TitleBar(this);
        FormClosing += (_, e) =>
        {
            if (!_finished && !_detached && _eng != null && e.CloseReason == CloseReason.UserClosing && !Shell.Bypass.Contains(this))
            {
                e.Cancel = true;
                MessageBox.Show(this, "A backup is still running. Use \"Cancel after this VM\" to stop safely - the VM being copied is always restarted.", Brand.Product);
            }
        };
        FormClosed += (_, _) => { Theme.Changed -= OnTheme; _tick.Stop(); if (_eng != null) _eng.Transfer -= OnTransfer; };
    }

    void OnTheme() { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Theme.Apply(this)); }

    void OnTransfer(TransferInfo t)
    {
        _latest = t; _latestAt = DateTime.Now;
        if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Render(t));
    }

    public void AddLog(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { if (IsHandleCreated) BeginInvoke(() => AddLog(line)); return; }
        _log.Add(System.Text.RegularExpressions.Regex.Replace(line, @"^\d{4}-\d\d-\d\d\s+", ""));
    }

    static string Gb(long b) => (b / 1073741824.0).ToString("0.0");
    static string Dur(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}:{t.Seconds:00}";

    void Render(TransferInfo t)
    {
        if (_finished && t.Phase != "Done") return;
        _vm.Text = t.Vm.Length == 0 ? "Starting..." : t.Vm;
        _of.Text = t.Count > 0 ? $"VM {t.Index} of {t.Count}" : "";
        int cur = Array.IndexOf(Phases, t.Phase);
        for (int i = 0; i < _chips.Length; i++) _chips[i].State = t.Phase == "Done" ? 2 : cur < 0 ? 0 : i < cur ? 2 : i == cur ? 1 : 0;
        double frac = t.Need > 0 ? Math.Min(1, (double)t.Copied / t.Need) : 0;
        if (t.Phase is "Verify" or "Restart") frac = 1;
        _bar.Value = frac; _pct.Text = $"{frac * 100:0}%";
        _copied.Value = t.Need > 0 ? $"{Gb(Math.Min(t.Copied, t.Need))} / {Gb(t.Need)} GB" : "-";
        _queue.Items = t.Queue; _queue.Invalidate();
        _pause.Enabled = !_finished && (t.Phase == "Copy" || _paused);
    }

    /// <summary>Each phase chip shows the time spent in it; the running phase ticks up live.</summary>
    void UpdateChips()
    {
        var t = _latest; if (t == null) return;
        for (int i = 0; i < Phases.Length; i++)
        {
            double sec = t.PhaseSecs.TryGetValue(Phases[i], out var v) ? v : 0;
            if (t.Phase == Phases[i] && !_finished) sec += t.PhaseNow + (DateTime.Now - _latestAt).TotalSeconds;
            _chips[i].Text = sec >= 1 ? $"{Phases[i]}  {Dur(TimeSpan.FromSeconds(sec))}" : Phases[i];
        }
    }

    void Sample()
    {
        UpdateChips();
        _elapsed.Value = Dur(DateTime.Now - _start);
        var t = _latest; if (t == null) return;
        if (t.Vm != _lastVm) { _lastVm = t.Vm; _lastCopied = 0; _ema = 0; }
        double mbps = 0;
        if (t.Phase == "Copy") { mbps = Math.Max(0, (t.Copied - _lastCopied) / 1048576.0); _lastCopied = t.Copied; }
        _ema = _ema == 0 ? mbps : _ema * .7 + mbps * .3;
        if (t.Phase == "Copy" && !_paused) { _sumV += mbps; _n++; _peakV = Math.Max(_peakV, mbps); }
        if (!_finished) _graph.Add(mbps);
        _speed.Value = t.Phase == "Copy" ? $"{_ema:0} MB/s" : "0 MB/s";
        _peak.Text = $"peak {_peakV:0} MB/s"; _avg.Text = $"avg {(_n > 0 ? _sumV / _n : 0):0} MB/s";
        _left.Value = t.Phase == "Copy" && _ema > 0.5 && t.Need > t.Copied ? Dur(TimeSpan.FromSeconds((t.Need - t.Copied) / 1048576.0 / _ema)) : t.Phase == "Copy" ? "..." : "-";
    }

    public void Finish(RunSummary sum)
    {
        if (InvokeRequired) { BeginInvoke(() => Finish(sum)); return; }
        _finished = true; _tick.Stop(); UpdateChips();
        int ok = sum.Results.Count(r => r.Status == "OK"), bad = sum.Failures, skip = sum.Results.Count(r => r.Status == "SKIPPED");
        _vm.Text = bad == 0 ? "Finished" : "Finished with problems";
        _of.Text = $"{ok} backed up, {bad} failed, {skip} skipped";
        foreach (var c in _chips) c.State = 2;
        if (ok > 0 && bad == 0) { _bar.Value = 1; _pct.Text = "100%"; _bar.Override = null; } else if (bad > 0) _bar.Override = Theme.Bad;
        _speed.Value = "0 MB/s"; _left.Value = "0:00"; _elapsed.Value = Dur(DateTime.Now - _start);
        _pause.Visible = _cancel.Visible = false; _note.Visible = false; _close.Visible = true;
        AcceptButton = null; _close.Focus();
    }

    /// <summary>Fills the window with made-up numbers (used for the screenshots).</summary>
    public void LoadDemo()
    {
        var r = new Random(7);
        for (int i = 0; i < 110; i++) _graph.Add(Math.Max(20, 190 + Math.Sin(i / 7.0) * 22 + r.Next(-14, 15)));
        _sumV = 187 * 90; _n = 90; _peakV = 218;
        var q = new List<QueueItem> { new() { Name = "web01", Bytes = 96L << 30, Status = "Done" }, new() { Name = "db02", Bytes = 142L << 30, Status = "Active" }, new() { Name = "files03", Bytes = 58L << 30, Status = "Waiting" } };
        var t = new TransferInfo { Index = 2, Count = 3, Vm = "db02", Phase = "Copy", Copied = 92L << 30, Need = 142L << 30, Queue = q };
        _latest = t; _lastVm = "db02"; _lastCopied = t.Copied; _ema = 196;
        Render(t); _pause.Enabled = true;
        _speed.Value = "196 MB/s"; _left.Value = "4:21"; _elapsed.Value = "12:48"; _peak.Text = "peak 218 MB/s"; _avg.Text = "avg 187 MB/s";
        foreach (var l in new[] { "12:26:38  --- db02 ---", "12:26:38    size 142.0 GB, free on destination 1810.4 GB, headroom 7.1 GB", "12:26:40    VM is running", "12:27:02    VM is off", "12:27:07    confirmed off, no .lck left", "12:27:07    copying to E:\\Backups\\db02\\20261221-1226", "12:31:44    copying vmware.log 87%" }) _log.Add(l);
    }
}






