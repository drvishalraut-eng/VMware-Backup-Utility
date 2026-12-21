using System.Diagnostics;
using System.Text.Json;

namespace WhiteCoatFoundry.VmBackup;

/// <summary>One physical drive as Windows reports it, plus when it was last checked and its last speed test.</summary>
public class DriveRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Media { get; set; } = "";
    public string Bus { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Letters { get; set; } = "";           // "C,D"
    public string Health { get; set; } = "";
    public string Operational { get; set; } = "";
    public int? Wear { get; set; }
    public int? Temp { get; set; }
    public long? ReadErr { get; set; }
    public long? WriteErr { get; set; }
    public long? Hours { get; set; }
    public DateTime CheckedAt { get; set; }
    public DateTime FirstSeen { get; set; }
    public double SpeedW { get; set; }
    public double SpeedR { get; set; }
    public bool SpeedOk { get; set; }
    public DateTime? SpeedAt { get; set; }
}

/// <summary>Drive health: read on demand from Windows storage, stored, and used to nudge before a backup.</summary>
public static class DriveHealthStore
{
    public static event Action? Changed;

    /// <summary>Good / Warn / Bad from the numbers; Muted when Windows does not expose health (RAID, virtual disks).</summary>
    public static (Role Level, string Text, string Note) Evaluate(DriveRecord d)
    {
        var notes = new List<string>(); var level = Role.Good; string? head = null;
        void Worse(Role r, string h) { if (r > level && r != Role.Muted) { level = r; head = h; } }
        bool known = d.Health.Length > 0 && !d.Health.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        if (known && !d.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase)) Worse(Role.Bad, d.Health);
        if (d.Operational.Length > 0 && !d.Operational.Equals("OK", StringComparison.OrdinalIgnoreCase)) { notes.Add(d.Operational); if (d.Operational.Contains("Fail", StringComparison.OrdinalIgnoreCase) || d.Operational.Contains("Lost", StringComparison.OrdinalIgnoreCase)) Worse(Role.Bad, "Operational: " + d.Operational); else Worse(Role.Warn, "Operational: " + d.Operational); }
        if (d.Wear is int w) { notes.Add($"wear {w}%"); if (w >= 90) Worse(Role.Bad, "Very worn"); else if (w >= 80) Worse(Role.Warn, "Worn"); }
        if (d.Temp is int t && t > 0) { notes.Add($"{t} C"); if (t >= 70) Worse(Role.Bad, "Overheating"); else if (t >= 60) Worse(Role.Warn, "Hot"); }
        if (d.ReadErr is long re && re > 0) { notes.Add($"{re} read errors"); Worse(Role.Bad, "Read errors"); }
        if (d.WriteErr is long we && we > 0) { notes.Add($"{we} write errors"); Worse(Role.Bad, "Write errors"); }
        if (!known && notes.Count == 0) return (Role.Muted, "Unknown", "health not exposed by this controller");
        if (!known) level = level == Role.Good ? Role.Muted : level;
        string text = level == Role.Good ? "Healthy" : level == Role.Warn ? "Caution" : level == Role.Bad ? "Problem" : "Unknown";
        return (level, text, string.Join(", ", notes) + (head != null && level != Role.Good ? (notes.Count > 0 ? " - " : "") + head : ""));
    }

    public static List<DriveRecord> All(AppSettings s) => s.Drives.OrderBy(d => d.Letters.Length == 0).ThenBy(d => d.Letters).ThenBy(d => d.Name).ToList();

    /// <summary>The drive record that holds this path (null for network shares or unknown letters).</summary>
    public static DriveRecord? For(AppSettings s, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\")) return null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path.Trim())); if (string.IsNullOrEmpty(root)) return null;
            var letter = root[..1].ToUpperInvariant();
            return s.Drives.FirstOrDefault(d => d.Letters.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(letter));
        }
        catch { return null; }
    }

    /// <summary>Drives never checked, or checked more than DiskCheckDays ago. With nothing stored yet, one entry says so.</summary>
    public static List<string> Overdue(AppSettings s)
    {
        if (s.Drives.Count == 0) return new() { "No drive has been checked yet" };
        var days = Math.Max(1, s.DiskCheckDays);
        return s.Drives.Where(d => (DateTime.Now - d.CheckedAt).TotalDays >= days)
            .Select(d => $"{d.Name}{(d.Letters.Length > 0 ? " (" + d.Letters.Replace(",", ":, ") + ":)" : "")} - " + (d.CheckedAt == default ? "never checked" : $"checked {Ago(d.CheckedAt)}")).ToList();
    }

    static string Plural(int n) => n == 1 ? "1 drive" : n + " drives";

    public static string Ago(DateTime when)
    {
        var d = DateTime.Now - when;
        return d.TotalMinutes < 2 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago" : d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : $"{(int)d.TotalDays} day(s) ago";
    }

    /// <summary>Short text for the home card, with its colour role.</summary>
    public static (string Text, Role Level) Summary(AppSettings s)
    {
        if (s.Drives.Count == 0) return ("Not checked yet. Open to scan your drives.", Role.Muted);
        int bad = 0, warn = 0, unk = 0;
        foreach (var d in s.Drives) { var l = Evaluate(d).Level; if (l == Role.Bad) bad++; else if (l == Role.Warn) warn++; else if (l == Role.Muted) unk++; }
        var oldest = s.Drives.Min(d => d.CheckedAt);
        var tail = $"last scan {Ago(oldest)}";
        var overdue = (DateTime.Now - oldest).TotalDays >= Math.Max(1, s.DiskCheckDays) ? " - due for a check" : "";
        if (bad > 0) return ($"{Plural(s.Drives.Count)}, {bad} with a problem. {tail}{overdue}", Role.Bad);
        if (warn > 0) return ($"{Plural(s.Drives.Count)}, {warn} need attention. {tail}{overdue}", Role.Warn);
        return ($"{Plural(s.Drives.Count)}, all fine{(unk > 0 ? $" ({unk} not reporting health)" : "")}. {tail}{overdue}", overdue.Length > 0 ? Role.Warn : Role.Good);
    }

    /// <summary>Reads every physical drive from Windows (takes a few seconds) and stores the answer.</summary>
    public static List<DriveRecord> Scan(AppSettings s)
    {
        const string ps = @"$ErrorActionPreference='SilentlyContinue';
$out=@(); foreach($d in Get-PhysicalDisk){ $r=$d | Get-StorageReliabilityCounter;
$l=(Get-Disk -Number $d.DeviceId | Get-Partition | Where-Object DriveLetter | ForEach-Object {[string]$_.DriveLetter}) -join ',';
$id=if($d.SerialNumber){([string]$d.SerialNumber).Trim()}else{[string]$d.UniqueId};
$out+=[pscustomobject]@{Id=$id;Name=[string]$d.FriendlyName;Media=[string]$d.MediaType;Bus=[string]$d.BusType;Size=[int64]$d.Size;Letters=$l;Health=[string]$d.HealthStatus;Op=(([string[]]$d.OperationalStatus) -join ',');Wear=$r.Wear;Temp=$r.Temperature;ReadErr=$r.ReadErrorsUncorrected;WriteErr=$r.WriteErrorsUncorrected;Hours=$r.PowerOnHours}};
ConvertTo-Json -InputObject @($out) -Compress";
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", ps }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var task = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(45000)) { try { p.Kill(true); } catch { } throw new TimeoutException("Windows did not answer the drive query in time."); }
        var json = task.Result.Trim();
        if (json.Length == 0) throw new InvalidOperationException("Windows returned no drive information.");
        using var doc = JsonDocument.Parse(json);
        var now = DateTime.Now; bool firstEver = s.Drives.Count == 0;
        var seen = new List<DriveRecord>();
        foreach (var e in doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement }.AsEnumerable())
        {
            string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int? I(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            long? L(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            var id = S("Id"); if (id.Length == 0) id = S("Name");
            var rec = s.Drives.FirstOrDefault(x => x.Id == id) ?? new DriveRecord { Id = id, FirstSeen = firstEver ? now.AddYears(-1) : now };
            rec.Name = S("Name"); rec.Media = S("Media"); rec.Bus = S("Bus"); rec.SizeBytes = L("Size") ?? 0; rec.Letters = S("Letters");
            rec.Health = S("Health"); rec.Operational = S("Op"); rec.Wear = I("Wear"); rec.Temp = I("Temp"); rec.ReadErr = L("ReadErr"); rec.WriteErr = L("WriteErr"); rec.Hours = L("Hours");
            rec.CheckedAt = now; seen.Add(rec);
        }
        if (seen.Count > 0) { s.Drives = seen; try { s.Save(); } catch { } }
        Changed?.Invoke();
        return seen;
    }

    /// <summary>Write and read-back speed test on one drive, on demand. The temporary file is deleted afterwards.</summary>
    public static (double W, double R, bool Ok) Speed(AppSettings s, DriveRecord d)
    {
        var letter = d.Letters.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? throw new InvalidOperationException("This drive has no drive letter, so there is nowhere to write the test file.");
        var sysLetter = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))?[..1] ?? "C";
        var dir = letter.Equals(sysLetter, StringComparison.OrdinalIgnoreCase) ? Path.GetTempPath() : letter + @":\";
        if (!Directory.Exists(dir)) throw new InvalidOperationException($"{letter}: is not reachable.");
        if (BackupEngine.DiskSpace(dir, out var free, out _) && free < (1L << 30)) throw new InvalidOperationException("Less than 1 GB free, so the speed test was skipped.");
        var r = DiskHealth.SpeedTest(dir);
        d.SpeedW = r.W; d.SpeedR = r.R; d.SpeedOk = r.Ok; d.SpeedAt = DateTime.Now;
        try { s.Save(); } catch { }
        Changed?.Invoke();
        return r;
    }

    /// <summary>
    /// Before a manual backup: if any drive is overdue, offer to check now. Returns false to cancel the run.
    /// If the backup drive then reports a problem, asks again before going on.
    /// </summary>
    public static bool Nudge(IWin32Window? owner, AppSettings s)
    {
        var over = Overdue(s);
        if (over.Count > 0)
        {
            var list = string.Join("\n", over.Take(8).Select(x => "  " + x));
            var ans = MessageBox.Show(owner, $"Drive health has not been checked in the last {Math.Max(1, s.DiskCheckDays)} days:\n\n{list}\n\nCheck the drives now? It takes a few seconds, and the backup starts right after.\n\nYes: check now.   No: skip the check.   Cancel: do not start.",
                Brand.Product, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (ans == DialogResult.Cancel) return false;
            if (ans == DialogResult.Yes)
            {
                try { var old = Cursor.Current; Cursor.Current = Cursors.WaitCursor; Scan(s); Cursor.Current = old; }
                catch (Exception ex) { if (MessageBox.Show(owner, "The drive check failed: " + ex.Message + "\n\nStart the backup anyway?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false; }
            }
        }
        var target = For(s, s.Destination);
        if (target != null)
        {
            var (lvl, text, note) = Evaluate(target);
            if (lvl == Role.Bad && MessageBox.Show(owner, $"The backup drive reports a problem:\n\n{target.Name}: {text}. {note}\n\nBacking up to a failing disk can lose the backup. Continue anyway?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        }
        return true;
    }
}




