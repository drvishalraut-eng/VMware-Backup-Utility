using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;

namespace WhiteCoatFoundry.VmBackup;

public class VmDiagRow
{
    public string Name = "", Id = "", Fs = "", Where = "";
    public bool InList;
    public string Tools = "", Process = "", Guest = "";
    public int Locks;
    public string Verdict = "", Reason = "";
    public Role Level = Role.Muted;
    public bool? VerdictRunning;            // null = could not tell
    public string Actual = "";              // what the user says it really is: "" / "Running" / "Off"
    public string Raw = "";
    public bool Mismatch => Actual.Length > 0 && VerdictRunning != null && (Actual == "Running") != VerdictRunning;
}

/// <summary>Looks at every VM from several sides (vmrun list, tools state, lock files, the VM process, a ping) and says what it thinks and why.</summary>
public static class VmDiag
{
    /// <summary>Command lines of every vmware-vmx.exe, or null when Windows would not tell. A VM that is on always has one.</summary>
    public static List<string>? VmxProcesses()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='vmware-vmx.exe'\\\" | ForEach-Object { '' + $_.ProcessId + '|' + $_.CommandLine }\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(25000)) { try { p.Kill(true); } catch { } return null; }
            if (p.ExitCode != 0) return null;
            return o.Result.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        }
        catch { return null; }
    }

    public static string? ProcessFor(List<string>? procs, string fsPath)
    {
        if (procs == null) return null;
        var want = fsPath.Replace('/', '\\').ToLowerInvariant();
        foreach (var l in procs)
            if (l.Replace('/', '\\').ToLowerInvariant().Contains(want)) return l.Split('|')[0];
        return "";
    }

    public static List<VmDiagRow> Collect(AppSettings s, IEnumerable<VmEntry> vms, Action<string>? progress = null)
    {
        using var log = new RunLogger("diag");
        var v = new Vmrun(s, log);
        var rows = new List<VmDiagRow>();
        progress?.Invoke("Asking vmrun which VMs are running...");
        var (lc, lo) = v.Exec(new[] { "list" }, 40, true, true);
        var listed = lc == 0 ? lo.Split('\n').Select(x => x.Trim()).Where(x => x.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase)).ToList() : new List<string>();
        progress?.Invoke("Looking for VM processes...");
        var procs = VmxProcesses();
        foreach (var e in vms.Where(x => !x.Missing || x.Running))
        {
            progress?.Invoke("Checking " + e.Name + "...");
            var fs = string.IsNullOrEmpty(e.FsVmx) ? e.Id : e.FsVmx;
            var r = new VmDiagRow { Name = e.Name, Id = e.Id, Fs = fs, Where = e.Unregistered ? "Found on disk" : e.Id.StartsWith("[") ? "Shared" : "My Computer" };
            r.InList = listed.Any(x => string.Equals(x, fs, StringComparison.OrdinalIgnoreCase) || string.Equals(x, e.Id, StringComparison.OrdinalIgnoreCase));
            var sb = new StringBuilder();
            sb.AppendLine("vmrun -T ws list (all running local VMs): " + (lc == 0 ? (r.InList ? "this VM is listed" : "this VM is NOT listed") : "failed: " + lo));
            try
            {
                var (c, o) = v.Exec(new[] { "checkToolsState", e.Id }, 25, true);
                var one = o.Replace("\r", "").Replace("\n", " ").Trim();
                r.Tools = c == -2 ? "no answer" : c != 0 || one.Contains("Error", StringComparison.OrdinalIgnoreCase) ? (one.Contains("not powered on", StringComparison.OrdinalIgnoreCase) ? "not powered on" : "error") : one;
                sb.AppendLine($"vmrun checkToolsState: exit {c}, \"{one}\"");
            }
            catch (Exception ex) { r.Tools = "error"; sb.AppendLine("checkToolsState failed: " + ex.Message); }
            try
            {
                var dir = Path.GetDirectoryName(fs);
                r.Locks = dir != null && Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir, "*.lck", SearchOption.AllDirectories).Count() : 0;
                sb.AppendLine($"lock entries (*.lck) in {dir}: {r.Locks}");
            }
            catch (Exception ex) { sb.AppendLine("lock check failed: " + ex.Message); }
            var pid = ProcessFor(procs, fs);
            r.Process = pid == null ? "unknown" : pid.Length > 0 ? "pid " + pid : "none";
            sb.AppendLine("vmware-vmx.exe holding this VM: " + (pid == null ? "could not query Windows" : pid.Length > 0 ? "yes, process " + pid : "no"));
            try
            {
                var host = string.IsNullOrWhiteSpace(e.ProbeHost) ? null : e.ProbeHost;
                if (host == null && (r.Tools is "running" or "installed")) host = v.GuestIp(e.Id);
                if (host == null) r.Guest = "no address";
                else { using var pg = new Ping(); r.Guest = pg.Send(host, 2500).Status == IPStatus.Success ? host + " answers" : host + " silent"; }
            }
            catch { r.Guest = "no address"; }
            sb.AppendLine("guest address check: " + r.Guest);
            Decide(r);
            r.Raw = sb.ToString();
            rows.Add(r);
        }
        return rows;
    }

    static void Decide(VmDiagRow r)
    {
        bool toolsOn = r.Tools is "running" or "installed" or "notInstalled";
        bool toolsOff = r.Tools == "not powered on";
        if (r.Process.StartsWith("pid"))
        { r.VerdictRunning = true; r.Verdict = "Running"; r.Level = Role.Good; r.Reason = "A VM process (" + r.Process + ") is holding this VM. That is the surest sign."; return; }
        if (r.InList)
        { r.VerdictRunning = true; r.Verdict = "Running"; r.Level = Role.Good; r.Reason = "vmrun lists it as running."; return; }
        if (r.Process == "none")
        {
            if (toolsOn) { r.VerdictRunning = null; r.Verdict = "Unsure"; r.Level = Role.Warn; r.Reason = "vmrun reports a tools state but no VM process was found. The app treats this as running so nothing is copied."; return; }
            if (r.Locks > 0) { r.VerdictRunning = false; r.Verdict = "Off, stale locks"; r.Level = Role.Warn; r.Reason = $"No VM process and vmrun says it is off, but {r.Locks} lock entr{(r.Locks == 1 ? "y is" : "ies are")} left over (a crash or bad power-off). The backup will refuse until the VM is powered on and off once in Workstation."; return; }
            r.VerdictRunning = false; r.Verdict = "Off"; r.Level = Role.Muted; r.Reason = "No VM process, no locks" + (toolsOff ? ", and vmrun says it is not powered on." : "."); return;
        }
        // the process list could not be read: fall back to vmrun and the lock files
        if (toolsOff) { r.VerdictRunning = false; r.Verdict = "Off"; r.Level = Role.Muted; r.Reason = "vmrun says it is not powered on (the process list was not available)."; return; }
        if (toolsOn) { r.VerdictRunning = true; r.Verdict = "Running"; r.Level = Role.Good; r.Reason = "vmrun answers with a tools state (the process list was not available)."; return; }
        if (r.Locks > 0) { r.VerdictRunning = null; r.Verdict = "Unsure"; r.Level = Role.Warn; r.Reason = "Lock files exist and no other sign was available. Treated as running."; return; }
        r.VerdictRunning = false; r.Verdict = "Off"; r.Level = Role.Muted; r.Reason = "Nothing says it is on.";
    }

    public static string Report(IEnumerable<VmDiagRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"VM status diagnostics  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("'App says' is what this app decided; 'You say' is what the user marked as the real status.");
        sb.AppendLine();
        foreach (var r in rows)
        {
            sb.AppendLine($"=== {r.Name}  ({r.Where})  {r.Id}");
            sb.AppendLine($"  App says: {r.Verdict}    You say: {(r.Actual.Length == 0 ? "(not marked)" : r.Actual)}{(r.Mismatch ? "    <<< MISMATCH" : "")}");
            sb.AppendLine("  Why: " + r.Reason);
            sb.AppendLine($"  vmrun list: {(r.InList ? "listed" : "not listed")} | tools: {r.Tools} | locks: {r.Locks} | process: {r.Process} | guest: {r.Guest}");
            foreach (var l in r.Raw.Split('\n')) if (l.Trim().Length > 0) sb.AppendLine("    " + l.TrimEnd());
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

/// <summary>Window that shows, for each VM, what every check says and what the app decided. The user can mark the real status next to it.</summary>
public class VmDiagForm : Form
{
    static VmDiagForm? _one;
    public static void ShowSingle(Form? owner)
    {
        if (_one is { IsDisposed: false }) { if (_one.WindowState == FormWindowState.Minimized) _one.WindowState = FormWindowState.Normal; _one.Show(); _one.Activate(); return; }
        _one = new VmDiagForm(); _one.Show();
    }

    readonly ThemedGrid _grid = new() { Dock = DockStyle.Fill };
    readonly FlatButton _all = new("Check all VMs", FlatButton.Kind.Primary), _one1 = new("Check selected"), _save = new("Save report"), _close = new("Close");
    readonly Lbl _status = new("", Role.Muted, 9.5f);
    readonly LogBox _detail = new() { Dock = DockStyle.Fill };
    readonly List<VmDiagRow> _rows = new();
    bool _busy;

    public VmDiagForm()
    {
        Text = $"{Brand.Company} - VM status diagnostics"; Icon = Brand.AppIcon(); ClientSize = new Size(1180, 700); MinimumSize = new Size(1000, 560);
        StartPosition = FormStartPosition.CenterScreen; Font = new Font("Segoe UI", 9.5f); BackColor = Theme.Bg; DoubleBuffered = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(24, 18, 24, 18) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 62)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 38)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.Controls.Add(new Lbl("Which VMs are really running?", Role.Text, 18f, true));
        root.Controls.Add(new Lbl("Each VM is looked at from several sides. Nothing is started or stopped. If the app is wrong, click the last cell of that row to mark what the VM really is (Running or Off), then Save report and send it.", Role.Muted, 9.5f) { MaximumSize = new Size(1100, 0), Margin = new Padding(0, 2, 0, 12) });

        var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        void Col(string n, string h, int w, bool fill = false) => _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = n, HeaderText = h, ReadOnly = true, Width = w, AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None });
        Col("vm", "VM", 170); Col("where", "WHERE", 100); Col("list", "VMRUN LIST", 90); Col("tools", "TOOLS", 110); Col("locks", "LOCKS", 60);
        Col("proc", "VM PROCESS", 90); Col("guest", "GUEST", 130); Col("says", "APP SAYS", 120, true); Col("actual", "REAL STATUS (click)", 140);
        card.Controls.Add(_grid); root.Controls.Add(card);

        var dcard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(14, 10, 14, 10), Margin = new Padding(0, 12, 0, 0) };
        dcard.Controls.Add(_detail); root.Controls.Add(dcard);

        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 12, 0, 0) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var left = new FlowLayoutPanel { AutoSize = true, WrapContents = false }; _one1.Margin = new Padding(8, 0, 0, 0); left.Controls.Add(_all); left.Controls.Add(_one1);
        _status.Anchor = AnchorStyles.Left; _status.Margin = new Padding(14, 0, 0, 0);
        var right = new FlowLayoutPanel { AutoSize = true, WrapContents = false }; _close.Margin = new Padding(8, 0, 0, 0); right.Controls.Add(_save); right.Controls.Add(_close);
        bar.Controls.Add(left, 0, 0); bar.Controls.Add(_status, 1, 0); bar.Controls.Add(right, 2, 0);
        root.Controls.Add(bar);
        Controls.Add(root);

        _all.Click += async (_, _) => await Check(null);
        _one1.Click += async (_, _) => { if (_grid.CurrentRow?.Tag is VmDiagRow r) await Check(r); };
        _save.Click += (_, _) => SaveReport();
        _close.Click += (_, _) => Close();
        _grid.SelectionChanged += (_, _) => ShowDetail();
        _grid.CellClick += (_, e) =>
        {
            if (e.RowIndex < 0 || _grid.Columns[e.ColumnIndex].Name != "actual" || _grid.Rows[e.RowIndex].Tag is not VmDiagRow r) return;
            r.Actual = r.Actual == "" ? "Running" : r.Actual == "Running" ? "Off" : "";
            Fill(); _grid.ClearSelection(); if (e.RowIndex < _grid.Rows.Count) _grid.Rows[e.RowIndex].Selected = true;
        };
        _grid.CellMouseMove += (_, e) => _grid.Cursor = e.RowIndex >= 0 && e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "actual" ? Cursors.Hand : Cursors.Default;

        Theme.Changed += OnTheme; FormClosed += (_, _) => Theme.Changed -= OnTheme;
        Theme.Apply(this); Shown += async (_, _) => { Theme.TitleBar(this); await Check(null); };
        TrayHooks.Attach(this);
    }

    void OnTheme() { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { Theme.Apply(this); Fill(); }); }

    async Task Check(VmDiagRow? only)
    {
        if (_busy) return; _busy = true; _all.Enabled = _one1.Enabled = false; _status.Role = Role.Muted;
        var s = AppSettings.Shared;
        try
        {
            var vms = s.Vms.Where(v => only == null || v.Id == only.Id).ToList();
            if (only == null && s.Vms.Count == 0)
            {
                _status.Text = "Asking VMware for its VM list...";
                await Task.Run(() => { using var log = new RunLogger("list"); new BackupEngine(s, log).Discover(); });
                vms = s.Vms.ToList();
            }
            var fresh = await Task.Run(() => VmDiag.Collect(s, vms, t => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => _status.Text = t); }));
            foreach (var n in fresh)
            {
                var old = _rows.FirstOrDefault(x => x.Id == n.Id);
                if (old != null) { n.Actual = old.Actual; _rows[_rows.IndexOf(old)] = n; } else _rows.Add(n);
            }
            if (only == null) _rows.RemoveAll(x => fresh.All(f => f.Id != x.Id));
            _status.Text = $"Checked {fresh.Count} VM(s) at {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex) { _status.Role = Role.Bad; _status.Text = "Check failed: " + ex.Message; }
        _busy = false; _all.Enabled = _one1.Enabled = true;
        if (!IsDisposed) Fill();
    }

    void Fill()
    {
        var sel = (_grid.CurrentRow?.Tag as VmDiagRow)?.Id;
        _grid.Rows.Clear();
        foreach (var r in _rows.OrderBy(x => x.Where).ThenBy(x => x.Name))
        {
            int i = _grid.Rows.Add(r.Name, r.Where, r.InList ? "listed" : "not listed", r.Tools, r.Locks.ToString(), r.Process, r.Guest, r.Verdict, r.Actual.Length == 0 ? "(not marked)" : r.Actual + (r.Mismatch ? "  - differs" : ""));
            var row = _grid.Rows[i]; row.Tag = r;
            row.Cells["says"].Style.ForeColor = Theme.For(r.Level);
            row.Cells["actual"].Style.ForeColor = r.Mismatch ? Theme.Bad : r.Actual.Length == 0 ? Theme.Accent : Theme.Text;
            if (r.Id == sel) { _grid.ClearSelection(); row.Selected = true; _grid.CurrentCell = row.Cells[0]; }
        }
        ShowDetail();
    }

    void ShowDetail()
    {
        _detail.Clear();
        if (_grid.CurrentRow?.Tag is not VmDiagRow r) { _detail.Text = _rows.Count == 0 ? "Checking..." : "Select a VM to see why the app decided what it did."; return; }
        _detail.Text = $"{r.Name}  ({r.Id})\r\nApp says: {r.Verdict}\r\nWhy: {r.Reason}\r\n\r\n{r.Raw.Replace("\n", "\r\n")}" + (r.Mismatch ? $"\r\nYou marked it as {r.Actual}, which differs. Save the report and send it." : "");
    }

    void SaveReport()
    {
        try
        {
            var p = Path.Combine(AppSettings.BaseDir, $"WCF-vm-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            try { File.WriteAllText(p, VmDiag.Report(_rows)); } catch { p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Path.GetFileName(p)); File.WriteAllText(p, VmDiag.Report(_rows)); }
            _status.Role = Role.Good; _status.Text = "Saved " + p;
            try { Process.Start("explorer.exe", "/select,\"" + p + "\""); } catch { }
        }
        catch (Exception ex) { _status.Role = Role.Bad; _status.Text = "Could not save: " + ex.Message; }
    }
}
