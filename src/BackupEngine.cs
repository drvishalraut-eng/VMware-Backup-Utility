using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WhiteCoatFoundry.VmBackup;

public record VmResult(string Name, string Status, string Message);   // Status: OK / FAILED / SKIPPED

public class RunSummary
{
    public List<VmResult> Results { get; } = new();
    public int Failures => Results.Count(r => r.Status == "FAILED");
    public List<string> Unreviewed { get; } = new();
    public List<string> Warnings { get; } = new();
}

public class QueueItem { public string Name = ""; public long Bytes; public string Status = "Waiting"; }

/// <summary>Snapshot of what the run is doing, raised about once a second while copying.</summary>
public class TransferInfo
{
    public int Index, Count;
    public string Vm = "", Phase = "";      // Phase: Shutdown / Copy / Verify / Restart / Done
    public long Copied, Need;
    public List<QueueItem> Queue = new();
    public Dictionary<string, double> PhaseSecs = new();   // finished phases of this VM, in seconds
    public double PhaseNow;                                 // seconds spent so far in the current phase
}

public class BackupEngine
{
    public const string Marker = "_wcf-backup.ok";
    readonly AppSettings _s;
    readonly RunLogger _log;
    readonly Vmrun _vm;
    public volatile bool CancelRequested;

    // ---- progress for the transfer window
    public event Action<TransferInfo>? Transfer;
    readonly List<QueueItem> _queue = new();
    int _idx; string _curVm = "", _phase = ""; long _need;
    volatile Process? _rc;

    readonly Dictionary<string, double> _phaseSecs = new(); DateTime _phaseAt = DateTime.Now;
    volatile FastCopier? _fc;
    long _lastEmitCopied;
    /// <summary>Re-sends the current state (for a progress window opened mid-run).</summary>
    public void Resend() => Emit(null, _lastEmitCopied);

    void Emit(string? phase = null, long copied = 0)
    {
        if (phase != null && phase != _phase)
            lock (_queue)
            {
                var now = DateTime.Now;
                if (phase == "Shutdown") _phaseSecs.Clear();
                else if (_phase.Length > 0 && _phase != "Done") _phaseSecs[_phase] = (_phaseSecs.TryGetValue(_phase, out var v) ? v : 0) + (now - _phaseAt).TotalSeconds;
                _phaseAt = now;
            }
        if (phase != null) _phase = phase;
        _lastEmitCopied = copied;
        var h = Transfer; if (h == null) return;
        TransferInfo t;
        lock (_queue) t = new TransferInfo { Index = _idx, Count = _queue.Count, Vm = _curVm, Phase = _phase, Copied = copied, Need = _need, Queue = _queue.Select(q => new QueueItem { Name = q.Name, Bytes = q.Bytes, Status = q.Status }).ToList(), PhaseSecs = new Dictionary<string, double>(_phaseSecs), PhaseNow = _phase == "Done" ? 0 : (DateTime.Now - _phaseAt).TotalSeconds };
        try { h(t); } catch { }
    }

    void SetStatus(string name, string status) { lock (_queue) { var q = _queue.FirstOrDefault(x => x.Name == name); if (q != null) q.Status = status; } }

    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);

    /// <summary>Pauses or resumes the copy in progress. The VM stays off while paused.</summary>
    public void SetPaused(bool pause)
    {
        var fc = _fc;
        if (fc != null) { fc.SetPaused(pause); _log.Log(pause ? "  copy paused (VM stays off)" : "  copy resumed"); return; }
        var p = _rc;
        if (p == null) return;
        try
        {
            if (p.HasExited) return;
            int st = pause ? NtSuspendProcess(p.Handle) : NtResumeProcess(p.Handle);
            if (st != 0) { _log.Log($"  pause/resume failed (NTSTATUS 0x{st:X8})"); return; }
            _log.Log(pause ? "  copy paused by user (VM stays off)" : "  copy resumed");
        }
        catch (Exception ex) { _log.Log("  pause/resume failed: " + ex.Message); }
    }

    public BackupEngine(AppSettings s, RunLogger log) { _s = s; _log = log; _vm = new Vmrun(s, log); }

    // ---------------- discovery & whitelist ----------------

    Dictionary<string, string>? _hostdDs;
    public string ResolvePath(string id)
    {
        if (_hostdDs == null) { try { _hostdDs = Vmrun.HostdDatastores(); } catch { _hostdDs = new Dictionary<string, string>(); } }
        var m = Regex.Match(id, @"^\[(?<ds>[^\]]+)\]\s*(?<rel>.+)$");
        if (!m.Success) return id;
        return (_hostdDs.TryGetValue(m.Groups["ds"].Value, out var root) || _s.Datastores.TryGetValue(m.Groups["ds"].Value, out root))
            ? Path.Combine(root, m.Groups["rel"].Value.Replace('/', '\\'))
            : id;
    }

    /// <summary>How many VMs VMware itself listed in the last Discover (0 means vmrun answered but showed nothing).</summary>
    public int ListedCount { get; private set; }

    public List<VmEntry> Discover()
    {
        var running = _vm.ListRunning();
        var reg = _vm.ListRegistered();
        var all = running.Concat(reg).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ListedCount = all.Count;
        _log.Log($"VMware listed {running.Count} running and {reg.Count} registered VM(s).");
        var now = DateTime.Now;
        foreach (var id in all)
        {
            var e = _s.Vms.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
            if (e == null)
            {
                e = new VmEntry { Id = id, FirstSeen = now, State = VmState.New };
                _s.Vms.Add(e);
                _log.Log($"NEW VM discovered: {id}  (state: New, awaiting your decision)");
            }
            e.Name = Path.GetFileNameWithoutExtension(id.Replace('/', '\\'));
            e.FsVmx = ResolvePath(id);
            e.LastSeen = now;
            e.Missing = false;
            e.Running = running.Contains(id, StringComparer.OrdinalIgnoreCase);
        }
        foreach (var e in _s.Vms.Where(v => v.Unregistered))   // found by disk scan: VMware does not know them
        {
            e.FsVmx = e.Id; e.Name = Path.GetFileNameWithoutExtension(e.Id); e.Running = false; e.Missing = !File.Exists(e.Id);
        }
        foreach (var e in _s.Vms.Where(v => !v.Unregistered && !all.Contains(v.Id, StringComparer.OrdinalIgnoreCase)))
        {
            e.Missing = true; e.Running = false;
            if (e.State == VmState.Protected) _log.Log($"WARNING: protected VM no longer listed by VMware: {e.Name} ({e.Id})");
        }
        foreach (var e in _s.Vms.Where(v => v.State == VmState.Protected && v.Expires is { } d && d.Date < now.Date))
        {
            e.State = VmState.Ignored;
            _log.Log($"EXPIRED: {e.Name} reached its expiry date and is now Ignored (existing backups are kept).");
        }
        return _s.Vms;
    }

    public List<string> Hints(VmEntry e)
    {
        var h = new List<string>();
        foreach (var p in _s.TempNamePatterns)
        {
            var rx = "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            if (Regex.IsMatch(e.Name, rx, RegexOptions.IgnoreCase)) { h.Add($"name matches '{p}' (looks temporary)"); break; }
        }
        var fs = e.FsVmx;
        if (Regex.IsMatch(fs, @"\\(Temp|Desktop|Downloads)\\", RegexOptions.IgnoreCase)) h.Add("stored in a temp/desktop/downloads folder");
        try
        {
            if (File.Exists(fs) && File.GetCreationTime(fs) > DateTime.Now.AddDays(-7)) h.Add("created in the last 7 days");
        }
        catch { }
        if (!File.Exists(fs)) h.Add("vmx file not found on disk - cannot be backed up");
        else if (e.Running)
        {
            var t = _vm.ToolsState(e.Id);
            if (!t.Equals("running", StringComparison.OrdinalIgnoreCase)) h.Add($"VMware Tools state '{t}' - soft shutdown may fail");
        }
        try
        {
            var dir = Path.GetDirectoryName(fs);
            if (dir != null && Directory.Exists(dir) && Directory.GetFiles(dir, "*.vmsn").Length > 3) h.Add("many snapshots - large backup");
        }
        catch { }
        return h;
    }

    // ---------------- main run ----------------

    bool _honorWindow;

    /// <param name="honorWindow">scheduled runs: only start a VM that should finish inside the allowed window</param>
    public RunSummary Run(bool dry, ISet<string>? onlyIds = null, bool honorWindow = false)
    {
        _honorWindow = honorWindow && _s.Schedule.WindowEnabled;
        var sum = new RunSummary();
        _log.Log($"=== White Coat Foundry VM Backup {(dry ? "DRY-RUN" : "RUN")} started ===");

        using var lockFile = AcquireLock();
        if (lockFile == null) { sum.Results.Add(new("(run)", "FAILED", "another backup run is already active")); _log.Log("Another run is active. Exiting."); return sum; }

        try
        {
            if (string.IsNullOrWhiteSpace(_s.Destination)) throw new InvalidOperationException("No destination folder configured.");
            if (!File.Exists(_s.VmrunPath)) throw new InvalidOperationException("vmrun not found at: " + _s.VmrunPath);
            Discover();
            _s.Save();

            var targets = _s.Vms
                .Where(v => !v.Missing || onlyIds != null)
                .Where(v => onlyIds != null ? onlyIds.Contains(v.Id)
                    : v.State == VmState.Protected || (v.State == VmState.New && !v.FirstBackupDone))
                .OrderBy(v => v.Order).ThenBy(v => v.Name).ToList();

            foreach (var v in _s.Vms.Where(v => v.State == VmState.New && v.FirstBackupDone))
                sum.Unreviewed.Add(v.Name + " (already backed up once - please mark Protected or Ignored)");

            _log.Log($"Targets: {(targets.Count == 0 ? "none" : string.Join(", ", targets.Select(t => t.Name + (t.State == VmState.New ? " [new, one-off]" : ""))))}");
            foreach (var v in _s.Vms.Where(v => v.State == VmState.Ignored)) _log.Log($"Ignored: {v.Name}");

            if (Transfer != null)
                lock (_queue)
                {
                    _queue.Clear();
                    foreach (var t in targets)
                        _queue.Add(new QueueItem { Name = t.Name, Bytes = File.Exists(t.FsVmx) ? DirSize(Path.GetDirectoryName(t.FsVmx)!) : 0 });
                }

            int n = 0;
            if (_s.ShutdownAllFirst && targets.Count > 1) { RunBatch(targets, dry, sum); targets = new List<VmEntry>(); }
            foreach (var t in targets)
            {
                _idx = ++n; _curVm = t.Name; _need = 0;
                if (CancelRequested) { sum.Results.Add(new(t.Name, "SKIPPED", "run cancelled")); SetStatus(t.Name, "Skipped"); continue; }
                SetStatus(t.Name, "Active"); Emit("Shutdown");
                VmResult r;
                try { r = BackupOne(t, dry); }
                catch (Exception ex) { r = new(t.Name, "FAILED", "unexpected error: " + ex.Message); _log.Log("  ERROR " + ex); }
                sum.Results.Add(r);
                SetStatus(t.Name, r.Status == "OK" ? "Done" : r.Status == "FAILED" ? "Failed" : "Skipped");
                Emit("Done", r.Status == "OK" ? _need : 0);
                lock (_queue) if (_phaseSecs.Count > 0) _log.Log("  phase times: " + string.Join(", ", new[] { "Shutdown", "Copy", "Verify", "Restart" }.Where(p => _phaseSecs.ContainsKey(p)).Select(p => $"{p.ToLowerInvariant()} {FmtSecs(_phaseSecs[p])}")) + $", total {FmtSecs(_phaseSecs.Values.Sum())}");
                _log.Log($"RESULT {t.Name}: {r.Status} - {r.Message}");
                _s.Save();
            }
        }
        catch (Exception ex)
        {
            sum.Results.Add(new("(run)", "FAILED", ex.Message));
            _log.Log("RUN ERROR: " + ex.Message);
        }

        if (_honorWindow || honorWindow)
            if (sum.Results.Any(r => r.Status is "OK" or "FAILED") && !dry) { _s.Schedule.LastRun = DateTime.Now; try { _s.Save(); } catch { } }
        _log.Log("=== Summary ===");
        foreach (var r in sum.Results) _log.Log($"  {r.Status,-8} {r.Name}: {r.Message}");
        foreach (var u in sum.Unreviewed) _log.Log("  REVIEW   " + u);
        _log.Log($"=== finished, {sum.Failures} failure(s) ===");
        if (!dry) Mailer.SendIfNeeded(_s, _log, sum);
        return sum;
    }

    static string FmtSecs(double s) { var t = TimeSpan.FromSeconds(Math.Round(s)); return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m {t.Seconds:00}s" : $"{(int)t.TotalMinutes}m {t.Seconds:00}s"; }

    /// <summary>True while any copy of the app is running a backup (the run lock is held).</summary>
    public static bool RunLocked()
    {
        var p = Path.Combine(AppSettings.BaseDir, "run.lock");
        if (!File.Exists(p)) return false;
        try { using var f = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; } catch (IOException) { return true; } catch { return false; }
    }

    FileStream? AcquireLock()
    {
        try { return new FileStream(Path.Combine(AppSettings.BaseDir, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch { return null; }
    }

    // ---------------- one VM ----------------

    sealed class Job
    {
        public VmEntry E = null!;
        public string Src = "", VmDest = "", Dst = "", RcLog = "";
        public long Need;
        public bool WasRunning, Verified;
        public string? Error, RestartError, GuestHost;
        public VmResult? Result;           // set when this VM failed or was skipped before the end
        public Dictionary<string, string>? SrcHashes;
    }

    /// <summary>Checks one VM and returns its job, or null with the reason in <paramref name="early"/>. <paramref name="accum"/> is what earlier VMs of this run already need.</summary>
    Job? Prepare(VmEntry e, bool dry, long accum, out VmResult? early)
    {
        early = null;
        _log.Log($"--- {e.Name} ---");
        if (!File.Exists(e.FsVmx)) { early = new(e.Name, "FAILED", "vmx file not found: " + e.FsVmx); return null; }
        var src = Path.GetDirectoryName(e.FsVmx)!;
        var vmDest = Path.Combine(_s.Destination, Sanitize(Path.GetFileName(src)));
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        var dst = Path.Combine(vmDest, stamp);

        // Safety: destination must never overlap the source
        if (Overlaps(src, _s.Destination)) { early = new(e.Name, "FAILED", "destination overlaps the VM folder - refused"); return null; }
        if (Directory.Exists(dst)) { early = new(e.Name, "SKIPPED", "backup folder for this minute already exists: " + dst); return null; }

        // Free-space check
        long need = DirSize(src);
        _need = need;
        long headroom = Math.Max(1L << 30, need / 100 * _s.FreeSpaceHeadroomPct);
        long free = FreeBytes(_s.Destination);
        _log.Log($"  size {Gb(need)} GB, free on destination {(free < 0 ? "unknown" : Gb(free) + " GB")}, headroom {Gb(headroom)} GB" + (accum > 0 ? $", already planned in this run {Gb(accum)} GB" : ""));
        if (free >= 0 && free < accum + need + headroom) { early = new(e.Name, "SKIPPED", $"not enough free space (need {Gb(accum + need + headroom)} GB, have {Gb(free)} GB)"); return null; }

        // Allowed window: do not start a VM that cannot be backed up before the window closes (the VM would stay off).
        if (_honorWindow)
        {
            var why = WindowProblem(accum + need);
            if (why != null) { early = new(e.Name, "SKIPPED", why); return null; }
        }

        bool wasRunning = !e.Unregistered && _vm.IsRunning(e.Id);
        _log.Log($"  VM is {(wasRunning ? "running" : e.Unregistered ? "not registered with VMware (assumed off; refused if .lck files exist)" : "already powered off")}");
        return new Job { E = e, Src = src, VmDest = vmDest, Dst = dst, Need = need, WasRunning = wasRunning, RcLog = Path.Combine(AppSettings.LogDir, $"robocopy-{Sanitize(e.Name)}-{stamp}.log") };
    }

    void LogDryStop(Job j)
    {
        if (j.WasRunning) _log.Log($"  [DRY-RUN] would: vmrun stop \"{j.E.Id}\" soft (timeout {_s.ShutdownTimeoutSec}s{(_s.AllowHardStop ? ", then hard" : ", no hard stop")}), then ping its address until it stops answering");
        _log.Log("  [DRY-RUN] would: confirm off and .lck cleared");
    }

    void LogDryRest(Job j)
    {
        var e = j.E;
        _log.Log(_s.CopyEngine.Equals("robocopy", StringComparison.OrdinalIgnoreCase) ? $"  [DRY-RUN] would: robocopy \"{j.Src}\" \"{j.Dst}\" /MIR /R:2 /W:5" : $"  [DRY-RUN] would: copy \"{j.Src}\" to \"{j.Dst}\" with the built-in engine (one read pass{(HashOn(e) ? ", checksum while copying" : "")})");
        _log.Log($"  [DRY-RUN] would: verify file count + size{(HashOn(e) ? " + " + KindName + " of .vmdk" : "")}");
        if (j.WasRunning) _log.Log(_s.RestartAfter ? $"  [DRY-RUN] would: vmrun start \"{e.Id}\" nogui, then wait for guest to answer" : "  [DRY-RUN] would leave the VM powered OFF afterwards (restart option is disabled)");
        _log.Log($"  [DRY-RUN] would: keep last {e.Retention ?? _s.RetentionCount} verified backups, delete older after success");
    }

    /// <summary>Soft stop, then wait until vmrun says it is off, its address stops answering ping, and its lock folders are gone.</summary>
    bool StopPhase(Job j)
    {
        var e = j.E;
        if (j.WasRunning)
        {
            j.GuestHost = !string.IsNullOrWhiteSpace(e.ProbeHost) ? e.ProbeHost : _vm.GuestIp(e.Id);
            if (!GracefulStop(e)) { j.Error = "VM did not shut down cleanly - refused to copy"; return false; }
            WaitGuestDown(j);
        }
        if (!WaitLocksClear(j.Src, e)) { j.Error = "VM is off but .lck folders did not clear - refused to copy"; return false; }
        return true;
    }

    void WaitGuestDown(Job j)
    {
        if (string.IsNullOrWhiteSpace(j.GuestHost)) { _log.Log("  no guest address known, relying on vmrun and the lock files to confirm it is down"); return; }
        var end = DateTime.Now.AddSeconds(90);
        while (DateTime.Now < end)
        {
            if (!_vm.PingAnswers(j.GuestHost)) { _log.Log($"  ping {j.GuestHost}: no answer, the VM is down"); return; }
            Thread.Sleep(3000);
        }
        _log.Log($"  ping {j.GuestHost} still answers 90 s after vmrun reported the VM off (another machine may use that address); vmrun and the lock files decide");
    }

    /// <summary>Copy and verify one VM that is off. Sets j.Result on failure.</summary>
    void CopyPhase(Job j)
    {
        var e = j.E; var src = j.Src; var dst = j.Dst; var need = j.Need; var rcLog = j.RcLog;
        _need = need;
        try
        {
            Directory.CreateDirectory(j.VmDest);
            bool useRobo = _s.CopyEngine.Equals("robocopy", StringComparison.OrdinalIgnoreCase);
            _log.Log($"  copying to {dst}  ({(useRobo ? "robocopy log" : "copy log")}: {rcLog})");
            Emit("Copy");
            var sw = Stopwatch.StartNew();
            int rc;
            if (useRobo) rc = Robocopy(src, dst, rcLog);
            else
            {
                var fc = new FastCopier(); _fc = fc; bool hashOn = HashOn(e);
                using (new System.Threading.Timer(_ => { try { Emit("Copy", Math.Min(fc.Copied, Math.Max(_need, 1))); } catch { } }, null, 0, 1000))
                {
                    var res = fc.Run(src, dst, rel => hashOn && rel.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase), Crc, _log.Log, rcLog);
                    rc = res.Ok ? 0 : 8; j.SrcHashes = hashOn ? res.Hashes : null;
                    foreach (var er in res.Errors.Take(5)) _log.Log("  copy error: " + er);
                }
                _fc = null;
                if (rc == 0) _log.Log("  copy engine finished: all files copied");
            }
            sw.Stop();
            if (rc < 8 && need > (256L << 20) && sw.Elapsed.TotalSeconds > 3)
            {
                var mbps = need / 1048576.0 / sw.Elapsed.TotalSeconds;
                _s.LastMBps = _s.LastMBps <= 0 ? mbps : _s.LastMBps * .5 + mbps * .5;
                _log.Log($"  copy speed {mbps:0} MB/s (planning estimate now {_s.LastMBps:0} MB/s)");
            }
            if (rc >= 8) { j.Error = $"{(useRobo ? "robocopy" : "copy")} failed (exit {rc}); partial copy left at {dst}"; j.Result = new(e.Name, "FAILED", j.Error); return; }

            Emit("Verify", need);
            var vr = Verify(src, dst, HashOn(e), j.SrcHashes);
            if (vr != null) { j.Error = "verification failed: " + vr + $" (partial copy left at {dst})"; j.Result = new(e.Name, "FAILED", j.Error); return; }
            j.Verified = true;
            File.WriteAllText(Path.Combine(dst, Marker), JsonSerializer.Serialize(new { vm = e.Name, source = src, finished = DateTime.Now, bytes = need }));
            _log.Log("  verified OK");
        }
        catch (Exception ex) { j.Error = ex.Message; j.Result = new(e.Name, "FAILED", ex.Message); }
    }

    /// <summary>Always try to bring a VM that was running back, even after an error.</summary>
    void StartPhase(Job j)
    {
        var e = j.E;
        if (j.WasRunning && _s.RestartAfter) { Emit("Restart", _need); string? err = null; RestartVm(e, ref err, j.Verified); j.RestartError = err; }
        else if (j.WasRunning) _log.Log("  VM left powered OFF: 'turn VMs back on after backup' is disabled");
    }

    VmResult Finish(Job j)
    {
        var e = j.E;
        if (j.Result != null) return j.Result;
        e.LastBackup = DateTime.Now;
        if (e.State == VmState.New) { e.FirstBackupDone = true; _log.Log("  one-off backup of NEW VM done - please mark it Protected or Ignored"); }
        ApplyRetention(j.VmDest, e.Retention ?? _s.RetentionCount, j.Src);
        return j.RestartError == null ? new(e.Name, "OK", j.Dst) : new(e.Name, "FAILED", "backup OK but " + j.RestartError);
    }

    /// <summary>One VM from start to finish: stop, copy, start again.</summary>
    VmResult BackupOne(VmEntry e, bool dry)
    {
        var j = Prepare(e, dry, 0, out var early);
        if (j == null) return early!;
        if (dry) { LogDryStop(j); LogDryRest(j); return new(e.Name, "OK", "dry-run only, nothing changed"); }
        try
        {
            Emit("Shutdown");
            if (!StopPhase(j)) return new(e.Name, "FAILED", j.Error!);
            CopyPhase(j);
        }
        catch (Exception ex) { j.Result = new(e.Name, "FAILED", ex.Message); }
        finally { StartPhase(j); }
        return Finish(j);
    }

    /// <summary>All selected VMs: shut them down one after another (each confirmed down before the next), copy them all, then start them again in reverse order.</summary>
    void RunBatch(List<VmEntry> targets, bool dry, RunSummary sum)
    {
        _log.Log($"Order of work: shut down {targets.Count} VM(s) one after another, each confirmed down before the next one is stopped; then copy them; then start them again in reverse order.");
        var jobs = new List<Job>(); long accum = 0; int n = 0;
        foreach (var t in targets)
        {
            _idx = ++n; _curVm = t.Name;
            if (CancelRequested) { sum.Results.Add(new(t.Name, "SKIPPED", "run cancelled")); SetStatus(t.Name, "Skipped"); continue; }
            var j = Prepare(t, dry, accum, out var early);
            if (j == null) { sum.Results.Add(early!); SetStatus(t.Name, early!.Status == "FAILED" ? "Failed" : "Skipped"); _log.Log($"RESULT {t.Name}: {early.Status} - {early.Message}"); continue; }
            accum += j.Need; jobs.Add(j);
        }
        if (dry)
        {
            _log.Log("  [DRY-RUN] shutdown, in this order:");
            foreach (var j in jobs) { _log.Log($"--- {j.E.Name} ---"); LogDryStop(j); }
            _log.Log("  [DRY-RUN] copy, in this order:");
            foreach (var j in jobs) { _log.Log($"--- {j.E.Name} ---"); LogDryRest(j); sum.Results.Add(new(j.E.Name, "OK", "dry-run only, nothing changed")); }
            if (jobs.Any(x => x.WasRunning)) _log.Log("  [DRY-RUN] start again, in this order: " + string.Join(", ", Enumerable.Reverse(jobs).Where(x => x.WasRunning).Select(x => x.E.Name)));
            return;
        }
        _need = jobs.Sum(x => x.Need);
        try
        {
            _log.Log("=== Shutdown ===");
            int i = 0;
            foreach (var j in jobs)
            {
                _idx = ++i; _curVm = j.E.Name; _need = j.Need;
                if (CancelRequested) { j.Result = new(j.E.Name, "SKIPPED", "run cancelled"); continue; }
                SetStatus(j.E.Name, "Active"); Emit("Shutdown"); _log.Log($"--- {j.E.Name}: shutting down ---");
                try { if (!StopPhase(j)) j.Result = new(j.E.Name, "FAILED", j.Error!); }
                catch (Exception ex) { j.Result = new(j.E.Name, "FAILED", "unexpected error: " + ex.Message); }
            }
            _log.Log("=== Copy ===");
            i = 0;
            foreach (var j in jobs)
            {
                _idx = ++i; _curVm = j.E.Name; _need = j.Need;
                if (j.Result != null) continue;
                if (CancelRequested) { j.Result = new(j.E.Name, "SKIPPED", "run cancelled"); continue; }
                SetStatus(j.E.Name, "Active"); _log.Log($"--- {j.E.Name}: copying ---");
                CopyPhase(j);
            }
        }
        finally
        {
            _log.Log("=== Start again (reverse order) ===");
            int i = jobs.Count;
            foreach (var j in Enumerable.Reverse(jobs))
            {
                _idx = i--; _curVm = j.E.Name; _need = j.Need;
                try { StartPhase(j); } catch (Exception ex) { j.RestartError = "restart error: " + ex.Message; _log.Log("  !! " + j.RestartError); }
            }
        }
        foreach (var j in jobs)
        {
            VmResult r;
            try { r = Finish(j); } catch (Exception ex) { r = new(j.E.Name, "FAILED", "unexpected error: " + ex.Message); }
            if (j.Result == null && j.RestartError != null) r = new(j.E.Name, "FAILED", "backup OK but " + j.RestartError);
            if (j.Result != null && j.RestartError != null) r = new(r.Name, r.Status, r.Message + "; " + j.RestartError);
            sum.Results.Add(r);
            SetStatus(j.E.Name, r.Status == "OK" ? "Done" : r.Status == "FAILED" ? "Failed" : "Skipped");
            _log.Log($"RESULT {j.E.Name}: {r.Status} - {r.Message}");
            _s.Save();
        }
        Emit("Done", sum.Results.Any(r => r.Status == "OK") ? _need : 0);
        lock (_queue) if (_phaseSecs.Count > 0) _log.Log("  phase times: " + string.Join(", ", new[] { "Shutdown", "Copy", "Verify", "Restart" }.Where(p => _phaseSecs.ContainsKey(p)).Select(p => $"{p.ToLowerInvariant()} {FmtSecs(_phaseSecs[p])}")) + $", total {FmtSecs(_phaseSecs.Values.Sum())}");
    }
    void RestartVm(VmEntry e, ref string? error, bool _)
    {
        try
        {
            if (_vm.IsRunning(e.Id)) { _log.Log("  VM already running, nothing to restart"); return; }
            _log.Log("  starting VM again");
            var (c, o) = _vm.Exec(new[] { "start", e.Id, "nogui" }, 180);
            if (c != 0) { error = (error == null ? "" : error + "; ") + "COULD NOT START VM: " + o; _log.Log("  !! " + error); return; }
            if (!_vm.WaitForGuest(e, _s.BootWaitSec))
            {
                error = (error == null ? "" : error + "; ") + $"VM started but did not answer within {_s.BootWaitSec}s";
                _log.Log("  !! " + error);
            }
        }
        catch (Exception ex) { error = (error == null ? "" : error + "; ") + "restart error: " + ex.Message; _log.Log("  !! " + error); }
    }

    bool GracefulStop(VmEntry e)
    {
        var deadline = DateTime.Now.AddSeconds(_s.ShutdownTimeoutSec);
        var (c, o) = _vm.Exec(new[] { "stop", e.Id, "soft" }, _s.ShutdownTimeoutSec);
        if (c != 0) _log.Log($"  soft stop reported: {o}");
        while (DateTime.Now < deadline)
        {
            if (!_vm.IsRunning(e.Id)) { _log.Log("  VM is off"); return true; }
            if (c != 0 && c != -2) break;       // soft stop rejected (e.g. no VMware Tools): do not wait the full timeout
            Thread.Sleep(5000);
        }
        if (!_vm.IsRunning(e.Id)) return true;
        if (!_s.AllowHardStop) { _log.Log("  soft shutdown failed and hard stop is disabled"); return false; }
        _log.Log("  hard stop enabled - forcing power off");
        _vm.Exec(new[] { "stop", e.Id, "hard" }, 120);
        for (int i = 0; i < 12; i++) { if (!_vm.IsRunning(e.Id)) return true; Thread.Sleep(5000); }
        return false;
    }

    bool WaitLocksClear(string src, VmEntry e)
    {
        for (int i = 0; i < 24; i++)
        {
            bool locks = Directory.EnumerateFileSystemEntries(src, "*.lck", SearchOption.AllDirectories).Any();
            if (!locks && !_vm.IsRunning(e.Id)) { _log.Log("  confirmed off, no .lck left"); return true; }
            Thread.Sleep(5000);
        }
        return false;
    }

    int Robocopy(string src, string dst, string logFile)
    {
        Directory.CreateDirectory(AppSettings.LogDir);
        var psi = new ProcessStartInfo("robocopy.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { src.TrimEnd('\\'), dst.TrimEnd('\\'), "/MIR", "/R:2", "/W:5", "/XJ", "/BYTES", "/TEE", "/LOG+:" + logFile }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        _rc = p;
        // Progress: robocopy pre-sizes the destination file, so folder size is useless. Parse its own output instead:
        // "New File <bytes> <name>" starts a file, "nn.n%" updates it. copied = finished files + share of the current one.
        long done = 0, cur = 0, shown = 0; double pct = 0;
        using var mon = new System.Threading.Timer(_ => { try { Emit("Copy", Math.Min(Volatile.Read(ref shown), Math.Max(_need, 1))); } catch { } }, null, 0, 1000);
        var sb = new System.Text.StringBuilder();
        var fileRx = new Regex(@"(?:New File|Newer|Older|Changed|Modified|Tweaked)\s+(\d+)\s+\S");
        var pctRx = new Regex(@"^\s*(\d+(?:\.\d+)?)%\s*$");
        int ch;
        while ((ch = p.StandardOutput.Read()) >= 0)
        {
            if (ch != '\r' && ch != '\n') { sb.Append((char)ch); continue; }
            if (sb.Length == 0) continue;
            var line = sb.ToString(); sb.Clear();
            var m = fileRx.Match(line);
            if (m.Success) { done += cur; cur = long.Parse(m.Groups[1].Value); pct = 0; }
            else if ((m = pctRx.Match(line)).Success) pct = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            else continue;
            Volatile.Write(ref shown, done + (long)(cur * pct / 100.0));
        }
        p.WaitForExit();
        _rc = null;
        _log.Log($"  robocopy exit code {p.ExitCode} (0-7 = success)");
        return p.ExitCode;
    }

    string? Verify(string src, string dst, bool hash, Dictionary<string, string>? srcHashes = null)
    {
        var a = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
        var b = Directory.EnumerateFiles(dst, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
        long sa = a.Sum(f => f.Length), sb = b.Sum(f => f.Length);
        _log.Log($"  verify: source {a.Count} files / {sa} bytes, copy {b.Count} files / {sb} bytes");
        if (a.Count != b.Count) return $"file count differs ({a.Count} vs {b.Count})";
        if (sa != sb) return $"total size differs ({sa} vs {sb})";
        if (hash && srcHashes != null)
        {
            // the source was hashed while it was being copied: only the copy is read again
            string? bad = null;
            Parallel.ForEach(a.Where(f => f.Extension.Equals(".vmdk", StringComparison.OrdinalIgnoreCase)), new ParallelOptions { MaxDegreeOfParallelism = 2 }, f =>
            {
                var rel = Path.GetRelativePath(src, f.FullName);
                _log.Log($"  checking {rel} on the copy ({KindName}) ...");
                if (!srcHashes.TryGetValue(rel, out var want)) { bad ??= $"no source checksum recorded for {rel}"; return; }
                var got = Sum(Path.Combine(dst, rel));
                if (got != want) bad ??= $"{KindName} mismatch on {rel}";
            });
            if (bad != null) return bad;
            _log.Log($"  {KindName} of .vmdk files matches (source hashed while copying)");
        }
        else if (hash)
        {
            foreach (var f in a.Where(f => f.Extension.Equals(".vmdk", StringComparison.OrdinalIgnoreCase)))
            {
                var rel = Path.GetRelativePath(src, f.FullName);
                _log.Log($"  hashing {rel} ...");
                string h1 = "", h2 = "";
                Parallel.Invoke(() => h1 = Sum(f.FullName), () => h2 = Sum(Path.Combine(dst, rel)));
                if (h1 != h2) return $"{KindName} mismatch on {rel}";
            }
            _log.Log($"  {KindName} of .vmdk files matches");
        }
        return null;
    }

    bool Crc => _s.ChecksumKind.Equals("crc32", StringComparison.OrdinalIgnoreCase);
    string KindName => Crc ? "CRC32" : "SHA-256";

    string Sum(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (!Crc) return Convert.ToHexString(SHA256.HashData(fs));
        var h = new System.IO.Hashing.Crc32(); var buf = new byte[1 << 20]; int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0) h.Append(buf.AsSpan(0, n));
        return Convert.ToHexString(h.GetCurrentHash());
    }

    /// <summary>Null if a VM of this size can be backed up now; otherwise the reason it must wait for the next run.</summary>
    string? WindowProblem(long need)
    {
        if (!TimeSpan.TryParse(_s.Schedule.Time, out var start) || !TimeSpan.TryParse(_s.Schedule.WindowEnd, out var end)) return null;
        var now = DateTime.Now; var tod = now.TimeOfDay;
        bool inside = start <= end ? tod >= start && tod < end : tod >= start || tod < end;
        if (!inside) return $"outside the allowed window ({_s.Schedule.Time}-{_s.Schedule.WindowEnd})";
        var close = now.Date + end; if (close <= now) close = close.AddDays(1);
        if (_s.LastMBps < 1) return null;                       // no measurement yet: allow, learn the speed from this run
        var secs = need / 1048576.0 / _s.LastMBps * 1.15 + 180;  // copy + 15% + shutdown/restart overhead
        if (now.AddSeconds(secs) > close) return $"would need about {TimeSpan.FromSeconds(secs):h\\:mm} h but the window closes at {_s.Schedule.WindowEnd} - left for the next run";
        return null;
    }

    // Only deletes OLD BACKUP folders (yyyyMMdd-HHmm with a verified marker) inside this VM's backup folder.
    void ApplyRetention(string vmDest, int keep, string src)
    {
        if (keep < 1) keep = 1;
        var old = Directory.GetDirectories(vmDest)
            .Where(d => Regex.IsMatch(Path.GetFileName(d), @"^\d{8}-\d{4}$") && File.Exists(Path.Combine(d, Marker)))
            .OrderByDescending(d => Path.GetFileName(d)).Skip(keep).ToList();
        foreach (var d in old)
        {
            if (Overlaps(src, d)) { _log.Log("  retention: refused to touch " + d); continue; }
            try { _log.Log("  retention: deleting old backup " + d); Directory.Delete(d, true); }
            catch (Exception ex) { _log.Log($"  retention: could not delete {d}: {ex.Message}"); }
        }
    }

    // ---------------- helpers ----------------

    bool HashOn(VmEntry e) => e.VerifyHash ?? _s.VerifyHash;
    static string Gb(long b) => (b / 1073741824.0).ToString("0.0");
    static string Sanitize(string n) => string.Concat(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\') + "\\";
    public static bool Overlaps(string a, string b)
    {
        var x = Norm(a); var y = Norm(b);
        return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
    }

    public static long DirSize(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeToCaller, out ulong total, out ulong totalFree);

    public static long FreeBytes(string path) => DiskSpace(path, out var free, out _) ? free : -1;

    /// <summary>Free and total bytes for the volume holding path (walks up to the first folder that exists).</summary>
    public static bool DiskSpace(string path, out long free, out long total)
    {
        free = total = -1;
        var probe = path;
        try { while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe)) probe = Path.GetDirectoryName(probe) ?? ""; }
        catch { return false; }
        if (string.IsNullOrEmpty(probe)) return false;
        if (!GetDiskFreeSpaceEx(probe, out var f, out var t, out _)) return false;
        free = (long)f; total = (long)t; return true;
    }

    public static long HeadroomFor(long need, int pct) => Math.Max(1L << 30, need / 100 * pct);
}



















