using Microsoft.Win32;

namespace WhiteCoatFoundry.VmBackup;

public enum NotifyLevel { Quiet = 0, Normal = 1, Talkative = 2 }

/// <summary>Start with Windows: a per-user Run entry (no Administrator needed) that opens the app straight into the tray.</summary>
public static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "WhiteCoatFoundryVmBackup";

    public static bool IsOn()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(ValueName) is string; } catch { return false; }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --tray");
        else k.DeleteValue(ValueName, false);
    }
}

/// <summary>The tray icon, the watcher that starts scheduled backups and spots new VMs, and the notifications.</summary>
public class TrayService : IDisposable
{
    readonly NotifyIcon _ni = new();
    readonly ContextMenuStrip _menu = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 30000 };
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    readonly List<TransferForm> _progress = new();
    readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);
    ToolStripMenuItem _miWatcher = null!, _miStart = null!, _miShow = null!, _miNow = null!;
    readonly ToolStripMenuItem[] _miLevel = new ToolStripMenuItem[3];
    RunLogger? _log, _watchLog;
    BackupEngine? _eng;
    volatile bool _running;
    DateTime _noRetryUntil = DateTime.MinValue, _lastNewVmCheck = DateTime.MinValue;
    string _status = "Idle";
    string _lastKey = ""; int _milestone; long _lastCopied; DateTime _lastCopiedAt; double _speedMb;
    bool _warnedVmrun;

    public bool Running => _running;
    static AppSettings S => AppSettings.Shared;

    public TrayService()
    {
        _ni.Icon = Brand.AppIcon(); _ni.Text = "VM Backup Utility"; _ni.Visible = true;
        BuildMenu();
        _ni.ContextMenuStrip = _menu;
        _ni.DoubleClick += (_, _) => Shell.ShowMain();
        _ni.BalloonTipClicked += (_, _) => { if (_running) ShowProgress(); else Shell.ShowMain(); };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Theme.Changed += StyleMenu;
        StyleMenu();
        // first look shortly after start, so a missed schedule is picked up without waiting 30 s
        var first = new System.Windows.Forms.Timer { Interval = 4000 };
        first.Tick += (_, _) => { first.Stop(); first.Dispose(); Tick(); Greet(); };
        first.Start();
    }

    // ------------------------------------------------------------ menu

    void BuildMenu()
    {
        var open = new ToolStripMenuItem("Open VM Backup Utility", null, (_, _) => Shell.ShowMain()) { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        _miNow = new ToolStripMenuItem("Back up protected VMs now", null, (_, _) => BackupNow());
        _miShow = new ToolStripMenuItem("Show progress", null, (_, _) => ShowProgress());
        _miWatcher = new ToolStripMenuItem("Watcher: start scheduled backups from the tray", null, (_, _) => ToggleWatcher()) { CheckOnClick = false };
        _miStart = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStart());
        var lv = new ToolStripMenuItem("Notifications");
        string[] names = { "Quiet - failures only", "Normal - start, finish, problems", "Talkative - every step" };
        for (int i = 0; i < 3; i++) { int k = i; _miLevel[i] = new ToolStripMenuItem(names[i], null, (_, _) => SetLevel((NotifyLevel)k)); lv.DropDownItems.Add(_miLevel[i]); }
        var exit = new ToolStripMenuItem("Exit", null, (_, _) => Shell.ExitApp());
        var disk = new ToolStripMenuItem("Check backup disk now", null, (_, _) => TriggerDiskCheck("Reading drive health and running a short speed test."));
        var dump = new ToolStripMenuItem("Create log dump...", null, async (_, _) => await LogDump.RunUi(null, S));
        _menu.Items.AddRange(new ToolStripItem[] { open, new ToolStripSeparator(), _miNow, _miShow, new ToolStripSeparator(), _miWatcher, _miStart, lv, disk, dump, new ToolStripSeparator(), exit });
        _menu.Opening += (_, _) =>
        {
            _miWatcher.Checked = S.Schedule.UseWatcher; _miStart.Checked = Autostart.IsOn();
            _miNow.Enabled = !_running; _miShow.Enabled = _running;
            var cur = Level; for (int i = 0; i < 3; i++) _miLevel[i].Checked = (int)cur == i;
            StyleMenu();
        };
    }

    void StyleMenu()
    {
        void Do(ToolStripItem it) { it.BackColor = Theme.Card; it.ForeColor = Theme.Text; if (it is ToolStripMenuItem m) foreach (ToolStripItem c in m.DropDownItems) Do(c); }
        _menu.BackColor = Theme.Card; _menu.ForeColor = Theme.Text; _menu.Font = new Font("Segoe UI", 9.5f);
        foreach (ToolStripItem i in _menu.Items) Do(i);
    }

    void ToggleWatcher()
    {
        S.Schedule.UseWatcher = !S.Schedule.UseWatcher; try { S.Save(); } catch { }
        Notify(NotifyLevel.Quiet, "Watcher " + (S.Schedule.UseWatcher ? "on" : "off"), S.Schedule.UseWatcher ? "Scheduled backups will start from this tray icon. " + NextText() : "Scheduled backups will no longer start from the tray.", ToolTipIcon.Info);
    }

    void ToggleStart()
    {
        bool on = !Autostart.IsOn();
        try { Autostart.Set(on); S.Tray.StartWithWindows = on; S.Save(); Notify(NotifyLevel.Quiet, "Start with Windows " + (on ? "on" : "off"), on ? "The app will open in the tray when you sign in." : "The app will no longer start by itself.", ToolTipIcon.Info); }
        catch (Exception ex) { Notify(NotifyLevel.Quiet, "Could not change start with Windows", ex.Message, ToolTipIcon.Warning); }
    }

    void SetLevel(NotifyLevel l)
    {
        S.Tray.NotifyLevel = l.ToString().ToLowerInvariant(); try { S.Save(); } catch { }
        Notify(NotifyLevel.Quiet, "Notifications: " + l, l == NotifyLevel.Talkative ? "You will hear about every step." : l == NotifyLevel.Normal ? "You will hear about starts, finishes and problems." : "You will only hear about failures.", ToolTipIcon.Info);
    }

    // ------------------------------------------------------------ notifications

    public static NotifyLevel Level => Enum.TryParse<NotifyLevel>(S.Tray.NotifyLevel, true, out var l) ? l : NotifyLevel.Talkative;

    /// <summary>Shows a balloon/toast if the user's notification level is at least <paramref name="needs"/>.</summary>
    public void Notify(NotifyLevel needs, string title, string text, ToolTipIcon icon = ToolTipIcon.Info, bool force = false)
    {
        if (!force && Level < needs) return;
        _ui.Post(_ => { try { _ni.ShowBalloonTip(7000, title, text.Length > 250 ? text[..247] + "..." : text, icon); } catch { } }, null);
    }

    void SetStatus(string s)
    {
        _status = s;
        _ui.Post(_ => { try { _ni.Text = ("VM Backup - " + s).Length > 63 ? ("VM Backup - " + s)[..63] : "VM Backup - " + s; } catch { } }, null);
    }

    void Greet()
    {
        var n = S.Schedule.UseWatcher ? "Watching for scheduled backups. " + NextText() : "Running in the tray. The watcher is off.";
        Notify(NotifyLevel.Normal, "VM Backup Utility is running", n, ToolTipIcon.Info);
        SetStatus(S.Schedule.UseWatcher ? "watching - " + NextText().Replace("Next backup: ", "next ") : "idle");
    }

    // ------------------------------------------------------------ schedule maths

    static readonly string[] Dows = { "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" };

    static bool DayMatches(ScheduleSettings sc, DateTime d) =>
        sc.Day.Equals("DAILY", StringComparison.OrdinalIgnoreCase) || sc.Day.Equals(Dows[(int)d.DayOfWeek], StringComparison.OrdinalIgnoreCase);

    /// <summary>The most recent scheduled start that is not in the future, or null.</summary>
    public static DateTime? LatestSlot(ScheduleSettings sc, DateTime now)
    {
        if (!TimeSpan.TryParse(sc.Time, out var tod)) return null;
        for (int back = 0; back <= 7; back++)
        {
            var d = now.Date.AddDays(-back);
            if (!DayMatches(sc, d)) continue;
            var slot = d + tod;
            if (slot <= now) return slot;
        }
        return null;
    }

    public static DateTime? NextSlot(ScheduleSettings sc, DateTime now)
    {
        if (!TimeSpan.TryParse(sc.Time, out var tod)) return null;
        for (int fwd = 0; fwd <= 8; fwd++)
        {
            var d = now.Date.AddDays(fwd);
            if (DayMatches(sc, d) && d + tod > now) return d + tod;
        }
        return null;
    }

    static string NextText()
    {
        var n = NextSlot(S.Schedule, DateTime.Now);
        return n == null ? "No schedule set." : $"Next backup: {n:ddd d MMM, h:mm tt}.";
    }

    /// <summary>Due when a slot has started, has not been served, and (with a window) the window is still open.</summary>
    public static bool IsDue(ScheduleSettings sc, DateTime now, DateTime? lastRun, out DateTime slot)
    {
        slot = default;
        if (!sc.UseWatcher || LatestSlot(sc, now) is not DateTime s) return false;
        slot = s;
        if (lastRun is DateTime lr && lr >= s) return false;
        TimeSpan span = TimeSpan.FromHours(12);                                   // how long after the start a late run is still welcome
        if (sc.WindowEnabled && TimeSpan.TryParse(sc.Time, out var st) && TimeSpan.TryParse(sc.WindowEnd, out var en))
            span = en > st ? en - st : en + TimeSpan.FromHours(24) - st;
        return now < s + span;
    }

    // ------------------------------------------------------------ the watcher

    void Tick()
    {
        if (_running || BackupEngine.RunLocked()) return;
        try
        {
            DateTime? disk = null; try { disk = AppSettings.Load().Schedule.LastRun; } catch { }   // another process (Task Scheduler) may have run it
            var last = new[] { S.Schedule.LastRun, disk }.Where(x => x != null).Select(x => x!.Value).DefaultIfEmpty().Max();
            if (DateTime.Now >= _noRetryUntil && IsDue(S.Schedule, DateTime.Now, last == default ? null : last, out var slot))
            {
                StartRun($"Scheduled backup ({slot:ddd h:mm tt})", scheduled: true);
                return;
            }
            if (!_diskBusy && DateTime.Now >= _diskRetry && DiskCheckCache.Due(S) && InQuietTime()) { _diskBusy = true; Task.Run(() => WeeklyDiskCheck()); }
            if (S.Tray.WatchNewVms && (DateTime.Now - _lastNewVmCheck).TotalMinutes >= 10) { _lastNewVmCheck = DateTime.Now; Task.Run(CheckNewVms); }
        }
        catch (Exception ex) { _watchLog?.Log("watcher tick error: " + ex.Message); }
    }

    DateTime _emptyDump = DateTime.MinValue;
    volatile bool _diskBusy; DateTime _diskRetry = DateTime.MinValue;

    /// <summary>With an allowed window set, the slow disk test only runs inside it; otherwise any time no backup is running.</summary>
    static bool InQuietTime()
    {
        var sc = S.Schedule;
        if (!sc.WindowEnabled || !TimeSpan.TryParse(sc.Time, out var st) || !TimeSpan.TryParse(sc.WindowEnd, out var en)) return true;
        var t = DateTime.Now.TimeOfDay;
        return st <= en ? t >= st && t < en : t >= st || t < en;
    }

    /// <summary>Runs the disk check now for a reason other than the weekly timer (menu, failed backup).</summary>
    public void TriggerDiskCheck(string why)
    {
        if (_diskBusy || string.IsNullOrWhiteSpace(S.Destination)) return;
        _diskBusy = true; Notify(NotifyLevel.Talkative, "Checking the backup disk", why, ToolTipIcon.Info);
        Task.Run(() => WeeklyDiskCheck(why));
    }

    DateTime _dumpAt = DateTime.MinValue;
    /// <summary>Makes a log dump on its own when something goes wrong (at most once per hour) and points to it.</summary>
    public void AutoDump(string why)
    {
        if (DateTime.Now - _dumpAt < TimeSpan.FromHours(1)) return;
        _dumpAt = DateTime.Now;
        Task.Run(() =>
        {
            try { var p = LogDump.Create(S); Notify(NotifyLevel.Quiet, "Log dump saved", why + " Send this file: " + p, ToolTipIcon.Warning); }
            catch (Exception ex) { _watchLog?.Log("auto log dump failed: " + ex.Message); }
        });
    }

    void WeeklyDiskCheck(string why = "weekly")
    {
        try
        {
            var dest = S.Destination;
            _watchLog ??= new RunLogger("watch");
            _watchLog.Log(why + " disk check of " + dest);
            var r = DiskCheckCache.RunAndStore(S, dest);
            _watchLog.Log($"disk check: {r.Level} - {r.Summary}");
            if (r.Summary.StartsWith("Destination not reachable")) { _diskRetry = DateTime.Now.AddHours(1); Notify(NotifyLevel.Normal, "Backup disk not reachable", "The weekly disk check could not find " + dest + ". Is the drive connected?", ToolTipIcon.Warning); return; }
            var text = r.Summary + (r.Details.Count > 0 ? " " + r.Details[0] : "");
            if (r.Level == Role.Bad) Notify(NotifyLevel.Quiet, "Backup disk problem", text, ToolTipIcon.Error);
            else if (r.Level == Role.Warn) Notify(NotifyLevel.Normal, "Backup disk: caution", text, ToolTipIcon.Warning);
            else Notify(NotifyLevel.Talkative, why == "weekly" ? "Weekly disk check" : "Disk check", text, ToolTipIcon.Info);
        }
        catch (Exception ex) { _diskRetry = DateTime.Now.AddHours(6); _watchLog?.Log("weekly disk check failed: " + ex.Message); }
        finally { _diskBusy = false; }
    }

    void CheckNewVms()
    {
        var s = S;
        if (!File.Exists(s.VmrunPath))
        {
            if (!_warnedVmrun) { _warnedVmrun = true; Notify(NotifyLevel.Normal, "Watcher cannot see your VMs", "vmrun.exe was not found at the saved path. Open the app and set it under Connection.", ToolTipIcon.Warning); }
            return;
        }
        try
        {
            _watchLog ??= new RunLogger("watch");
            var vm = new Vmrun(s, _watchLog);
            var all = vm.ListRunning().Concat(vm.ListRegistered()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var known = s.Vms.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fresh = all.Where(id => !known.Contains(id) && _announced.Add(id)).ToList();
            foreach (var id in fresh)
            {
                var name = Path.GetFileNameWithoutExtension(id.Replace('/', '\\'));
                Notify(NotifyLevel.Normal, $"New VM found: {name}", "It gets one safety backup at the next run, then the app asks you to mark it Protected or Ignored. Open the app to decide now.", ToolTipIcon.Info);
                _watchLog.Log("new VM seen by the watcher: " + id);
            }
            if (fresh.Count == 0) _watchLog.Log($"watcher check: {all.Count} VM(s) listed, nothing new");
            if (all.Count == 0 && DateTime.Now - _emptyDump > TimeSpan.FromHours(24)) { _emptyDump = DateTime.Now; AutoDump("VMware listed no VMs."); }
        }
        catch (Exception ex) { _watchLog?.Log("new-VM check failed: " + ex.Message); }
    }

    // ------------------------------------------------------------ running a backup from the tray

    public void BackupNow()
    {
        if (_running) { Notify(NotifyLevel.Quiet, "A backup is already running", "Use Show progress to see it.", ToolTipIcon.Info, force: true); return; }
        StartRun("Backup started from the tray", scheduled: false);
    }

    void StartRun(string reason, bool scheduled)
    {
        if (_running) return;
        _running = true; _lastKey = ""; _milestone = 0;
        SetStatus("starting");
        Task.Run(() =>
        {
            var started = DateTime.Now;
            RunSummary? sum = null;
            try
            {
                _log = new RunLogger(scheduled ? "run" : "tray");
                _eng = new BackupEngine(S, _log);
                _eng.Transfer += OnTransfer;
                Notify(NotifyLevel.Normal, "Backup starting", reason + ". VMs are shut down one at a time and started again afterwards.", ToolTipIcon.Info);
                sum = _eng.Run(false, null, honorWindow: scheduled);
                int ok = sum.Results.Count(r => r.Status == "OK"), bad = sum.Failures, skip = sum.Results.Count(r => r.Status == "SKIPPED");
                var took = DateTime.Now - started;
                if (ok + bad == 0) _noRetryUntil = DateTime.Now.AddMinutes(30);            // nothing could run (window, space, ...): do not retry every 30 s
                var text = $"{ok} backed up, {bad} failed, {skip} skipped in {(took.TotalHours >= 1 ? $"{(int)took.TotalHours} h {took.Minutes} min" : $"{Math.Max(1, (int)took.TotalMinutes)} min")}.";
                if (bad > 0) text += " " + string.Join("; ", sum.Results.Where(r => r.Status == "FAILED").Take(2).Select(r => r.Name + ": " + r.Message));
                if (sum.Unreviewed.Count > 0 && bad == 0) text += $" {sum.Unreviewed.Count} VM(s) waiting for your decision.";
                Notify(bad > 0 ? NotifyLevel.Quiet : NotifyLevel.Normal, bad > 0 ? "Backup finished with problems" : ok + skip == 0 ? "Nothing to back up" : "Backup finished", text, bad > 0 ? ToolTipIcon.Error : ToolTipIcon.Info);
                if (S.Schedule.UseWatcher) Notify(NotifyLevel.Talkative, "Next backup", NextText(), ToolTipIcon.Info);
                if (bad > 0) { _ui.Post(_ => { TriggerDiskCheck("A backup failed, so the backup disk is being checked."); }, null); AutoDump("A backup failed."); }
            }
            catch (Exception ex)
            {
                _noRetryUntil = DateTime.Now.AddMinutes(30);
                Notify(NotifyLevel.Quiet, "Backup could not run", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                var done = sum ?? new RunSummary();
                _ui.Post(_ => { foreach (var f in _progress.ToList()) { try { f.Finish(done); } catch { } } _progress.Clear(); }, null);
                _running = false; _eng = null; _log?.Dispose(); _log = null;
                SetStatus(S.Schedule.UseWatcher ? "watching - " + NextText().Replace("Next backup: ", "next ") : "idle");
            }
        });
    }

    void OnTransfer(TransferInfo t)
    {
        var key = t.Vm + "|" + t.Phase;
        if (t.Phase == "Copy" && t.Need > 0)
        {   // speed estimate for the "remaining" part of milestone messages
            var now = DateTime.Now;
            if (_lastCopiedAt != default && t.Copied > _lastCopied) { var sp = (t.Copied - _lastCopied) / 1048576.0 / Math.Max(0.5, (now - _lastCopiedAt).TotalSeconds); _speedMb = _speedMb == 0 ? sp : _speedMb * .8 + sp * .2; }
            _lastCopied = t.Copied; _lastCopiedAt = now;
            int pct = (int)(t.Copied * 100 / t.Need);
            SetStatus($"{t.Vm}: copying {pct}%");
            foreach (var m in new[] { 25, 50, 75 })
                if (pct >= m && _milestone < m && key == _lastKey)
                {
                    _milestone = m;
                    var left = _speedMb > 1 ? TimeSpan.FromSeconds((t.Need - t.Copied) / 1048576.0 / _speedMb) : (TimeSpan?)null;
                    Notify(NotifyLevel.Talkative, $"{t.Vm}: {m}% copied", $"{Gb(t.Copied)} of {Gb(t.Need)} GB" + (left != null ? $", about {Math.Max(1, (int)left.Value.TotalMinutes)} min left." : "."), ToolTipIcon.Info);
                }
        }
        if (key == _lastKey) return;
        _lastKey = key; _milestone = 0; _lastCopied = 0; _lastCopiedAt = default; _speedMb = 0;
        var pos = t.Count > 1 ? $" ({t.Index} of {t.Count})" : "";
        switch (t.Phase)
        {
            case "Shutdown": SetStatus($"{t.Vm}: shutting down"); Notify(NotifyLevel.Talkative, $"{t.Vm}{pos}", "Shutting the VM down cleanly...", ToolTipIcon.Info); break;
            case "Copy": SetStatus($"{t.Vm}: copying"); Notify(NotifyLevel.Talkative, $"{t.Vm}: copying", $"VM is off. Copying {Gb(t.Need)} GB to the backup disk.", ToolTipIcon.Info); break;
            case "Verify": SetStatus($"{t.Vm}: verifying"); Notify(NotifyLevel.Talkative, $"{t.Vm}: verifying", "Copy finished. Checking file count and size" + (S.VerifyHash ? " and the disk checksums." : "."), ToolTipIcon.Info); break;
            case "Restart": SetStatus($"{t.Vm}: restarting"); Notify(NotifyLevel.Talkative, $"{t.Vm}: starting again", "Backup verified. Turning the VM back on.", ToolTipIcon.Info); break;
            case "Done":
                var q = t.Queue.FirstOrDefault(x => x.Name == t.Vm);
                if (q?.Status == "Done") Notify(NotifyLevel.Normal, $"{t.Vm}: backed up", $"{Gb(t.Need)} GB verified.", ToolTipIcon.Info);
                else if (q?.Status == "Failed") Notify(NotifyLevel.Quiet, $"{t.Vm}: FAILED", "The backup did not complete. The VM was started again if it had been running. See the log.", ToolTipIcon.Error);
                else if (q?.Status == "Skipped") Notify(NotifyLevel.Normal, $"{t.Vm}: skipped", "It was not backed up this time (space, window or cancel). See the log.", ToolTipIcon.Warning);
                break;
        }
    }

    static string Gb(long b) => (b / 1073741824.0).ToString("0.0");

    public void ShowProgress()
    {
        _ui.Post(_ =>
        {
            var eng = _eng; var log = _log;
            if (eng == null || log == null) { Notify(NotifyLevel.Quiet, "No backup is running", "Nothing to show right now.", ToolTipIcon.Info, force: true); return; }
            var tf = new TransferForm(eng, detached: true);
            Action<string> h = tf.AddLog; log.Line += h;
            tf.FormClosed += (_, _) => { log.Line -= h; _progress.Remove(tf); };
            _progress.Add(tf); tf.Show(); eng.Resend();
        }, null);
    }

    public void Dispose()
    {
        _timer.Stop(); Theme.Changed -= StyleMenu;
        _ni.Visible = false; _ni.Dispose(); _menu.Dispose(); _watchLog?.Dispose();
    }
}

/// <summary>Minimise-to-tray and close-to-tray behaviour for the two main windows.</summary>
public static class TrayHooks
{
    public static void Attach(Form f)
    {
        f.Resize += (_, _) =>
        {
            if (f.WindowState != FormWindowState.Minimized || !AppSettings.Shared.Tray.MinimizeToTray) return;
            Shell.EnsureTray();
            f.Hide();
            Shell.Tray?.Notify(NotifyLevel.Talkative, "Still here", "Minimised to the tray. Double-click the icon to open it again.", ToolTipIcon.Info);
        };
        f.FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing || Shell.Bypass.Contains(f)) return;
            var s = AppSettings.Shared;
            if (!(s.Tray.CloseToTray || s.Schedule.UseWatcher)) return;
            e.Cancel = true; Shell.EnsureTray(); f.Hide();
            Shell.Tray?.Notify(NotifyLevel.Normal, "Still running in the tray", s.Schedule.UseWatcher ? "The watcher keeps starting scheduled backups. Right-click the icon and choose Exit to stop it." : "Right-click the icon and choose Exit to quit.", ToolTipIcon.Info);
        };
    }
}

/// <summary>Start with Windows, tray and notification choices. Used by the wizard and the advanced window.</summary>
public class BackgroundPanel : TableLayoutPanel
{
    readonly Check _watch = new("Watcher: start my backup schedule from the tray");
    readonly Check _start = new("Start with Windows (opens quietly in the tray)");
    readonly Check _min = new("Minimise to the system tray");
    readonly Check _close = new("Keep running in the tray when I close the window");
    readonly Check _newVm = new("Tell me when VMware shows a VM the app has not seen");
    readonly Drop _level = new() { Width = 330 };

    public BackgroundPanel()
    {
        ColumnCount = 1; AutoSize = true; Dock = DockStyle.Top;
        _level.Items.AddRange(new object[] { "Quiet - only failures", "Normal - starts, finishes and problems", "Talkative - every step of every backup" });
        Controls.Add(_watch);
        Controls.Add(new Lbl("Uses the day and start hour from the Schedule page. The app must be running in the tray (turn on Start with Windows). No Task Scheduler entry needed.", Role.Muted, 9f) { MaximumSize = new Size(500, 0), Margin = new Padding(28, 0, 0, 12) });
        Controls.Add(_start); Controls.Add(_min); Controls.Add(_close); Controls.Add(_newVm);
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 6, 0, 0) };
        row.Controls.Add(new Lbl("Notifications", Role.Text) { Margin = new Padding(0, 8, 12, 0) }); row.Controls.Add(_level);
        var test = new FlatButton("Send a test"); test.Click += (_, _) => { Shell.EnsureTray(); Shell.Tray?.Notify(NotifyLevel.Quiet, "VM Backup Utility", "This is what a notification looks like. If you do not see it, check Windows Settings > System > Notifications.", ToolTipIcon.Info, force: true); };
        row.Controls.Add(test);
        Controls.Add(row);
    }

    public void Load(AppSettings s)
    {
        _watch.Checked = s.Schedule.UseWatcher;
        _start.Checked = s.Tray.StartWithWindows || Autostart.IsOn(); _min.Checked = s.Tray.MinimizeToTray; _close.Checked = s.Tray.CloseToTray; _newVm.Checked = s.Tray.WatchNewVms;
        _level.SelectedIndex = Enum.TryParse<NotifyLevel>(s.Tray.NotifyLevel, true, out var l) ? (int)l : 2;
    }

    /// <summary>Copies the choices into the settings and applies the Windows start-up entry.</summary>
    public string? Apply(AppSettings s)
    {
        s.Schedule.UseWatcher = _watch.Checked;
        s.Tray.StartWithWindows = _start.Checked; s.Tray.MinimizeToTray = _min.Checked; s.Tray.CloseToTray = _close.Checked; s.Tray.WatchNewVms = _newVm.Checked;
        s.Tray.NotifyLevel = ((NotifyLevel)Math.Max(0, _level.SelectedIndex)).ToString().ToLowerInvariant();
        string? err = null;
        try { if (Autostart.IsOn() != _start.Checked) Autostart.Set(_start.Checked); } catch (Exception ex) { err = "Could not change start with Windows: " + ex.Message; }
        Shell.SettingsChanged();
        return err;
    }
}









/// <summary>Small window with the background choices: watcher, start with Windows, tray and notifications.</summary>
public class BackgroundDialog : Form
{
    public BackgroundDialog()
    {
        Text = "Background, tray and notifications"; ClientSize = new Size(560, 440); FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent; Font = new Font("Segoe UI", 9.5f); Icon = Brand.AppIcon(); BackColor = Theme.Bg; ShowInTaskbar = false;
        var panel = new BackgroundPanel { Location = new Point(28, 20), Width = 504 };
        panel.Load(AppSettings.Shared);
        var ok = new FlatButton("Save", FlatButton.Kind.Primary) { Location = new Point(560 - 28 - 110, 440 - 62) };
        var cancel = new FlatButton("Cancel") { Location = new Point(560 - 28 - 110 - 120, 440 - 62) };
        ok.Click += (_, _) =>
        {
            var s = AppSettings.Shared; var err = panel.Apply(s);
            try { s.Save(); } catch (Exception ex) { err = (err ?? "") + " " + ex.Message; }
            if (err != null) MessageBox.Show(this, err, Brand.Product, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Shell.Tray?.Notify(NotifyLevel.Talkative, "Background settings saved", s.Schedule.UseWatcher ? "The watcher is on. It starts your schedule from the tray." : "The watcher is off.", ToolTipIcon.Info);
            DialogResult = DialogResult.OK;
        };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        Controls.AddRange(new Control[] { panel, cancel, ok });
        Theme.Apply(this); Shown += (_, _) => Theme.TitleBar(this);
    }
}










