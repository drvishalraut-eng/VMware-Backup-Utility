using System.Diagnostics;
using System.Text.Json;

namespace WhiteCoatFoundry.VmBackup;

/// <summary>Free-space verdict for a destination against a set of VMs. Shared by the wizard and the advanced window.</summary>
public static class SpaceCheck
{
    static string Gb(long b) => (b / 1073741824.0).ToString("0.0") + " GB";

    public static (string Text, Role Level, bool Blocked) Evaluate(string dest, IReadOnlyList<VmEntry> picked, int keep, int headroomPct, Dictionary<string, long> sizes)
    {
        dest = dest.Trim();
        if (dest.Length == 0) return ("Choose a destination to check free space.", Role.Muted, false);
        bool ok = BackupEngine.DiskSpace(dest, out var free, out var total);
        long need = 0; int unknown = 0; bool overlap = false;
        foreach (var v in picked)
        {
            if (!File.Exists(v.FsVmx)) { unknown++; continue; }
            var dir = Path.GetDirectoryName(v.FsVmx)!;
            try { if (BackupEngine.Overlaps(dir, dest)) overlap = true; } catch { }
            long sz; bool hit; lock (sizes) hit = sizes.TryGetValue(dir, out sz);
            if (!hit) { sz = BackupEngine.DirSize(dir); lock (sizes) sizes[dir] = sz; }
            need += sz;
        }
        if (!ok) return ("Can't read free space for this location (folder or share not reachable). Free-space checks will be skipped.", Role.Warn, false);
        var head = BackupEngine.HeadroomFor(need, headroomPct);
        var line = $"{Gb(free)} free of {Gb(total)}.";
        if (picked.Count == 0) return (line + " Tick VMs to see whether they fit.", Role.Muted, false);
        line += $" Selected VMs need {Gb(need)} (+{Gb(head)} headroom).";
        if (need > 0)
        {
            var copies = Math.Floor((double)free / need);
            line += copies > 99 ? $" Plenty of room; you keep {keep}." : $" Room for about {copies} full cop{(copies == 1 ? "y" : "ies")}; you keep {keep}.";
        }
        if (unknown > 0) line += $" {unknown} VM(s) not found on disk, not counted.";
        if (overlap) return (line + " Destination is inside a VM folder - refused.", Role.Bad, true);
        if (free >= need + head)
            return free >= need * keep + head ? (line + " OK.", Role.Good, false)
                : (line + " This run fits, but not all retained copies at once - old ones are removed only after a new one verifies.", Role.Warn, false);
        if (free >= need) return (line + " Tight: below the safety headroom, so some VMs may be skipped.", Role.Warn, false);
        return (line + " NOT ENOUGH SPACE: VMs that don't fit will be skipped.", Role.Bad, false);
    }
}

public record HealthResult(Role Level, string Summary, List<string> Details);

public static class DiskCheckCache
{
    static bool Same(string a, string b) => string.Equals(a.Trim().TrimEnd('\\'), b.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The stored check for this destination, if it is younger than DiskCheckDays.</summary>
    public static bool TryFresh(AppSettings s, string dest, out HealthResult result, out DateTime when)
    {
        result = null!; when = default;
        var c = s.DiskCheck;
        if (c == null || !Same(c.Dest, dest) || (DateTime.Now - c.When).TotalDays >= Math.Max(1, s.DiskCheckDays)) return false;
        result = new HealthResult(Enum.TryParse<Role>(c.Level, out var l) ? l : Role.Good, c.Summary, c.Details); when = c.When;
        return true;
    }

    public static bool Due(AppSettings s) =>
        !string.IsNullOrWhiteSpace(s.Destination) && !TryFresh(s, s.Destination, out _, out _);

    /// <summary>Runs the slow check and remembers the answer (not when the destination could not be reached at all).</summary>
    public static HealthResult RunAndStore(AppSettings s, string dest)
    {
        var r = DiskHealth.Check(dest);
        if (!r.Summary.StartsWith("Destination not reachable"))
        {
            s.DiskCheck = new DiskCheckInfo { Dest = dest.Trim(), When = DateTime.Now, Level = r.Level.ToString(), Summary = r.Summary, Details = r.Details };
            try { s.Save(); } catch { }
        }
        return r;
    }

    public static string Ago(DateTime when)
    {
        var d = DateTime.Now - when;
        return d.TotalMinutes < 2 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago" : d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : $"{(int)d.TotalDays} day(s) ago";
    }
}

/// <summary>Small, read-mostly health check of the backup destination: SMART-style data from Windows plus a write/read test.</summary>
public static class DiskHealth
{
    public static HealthResult Check(string dest)
    {
        var details = new List<string>(); var level = Role.Good; string? headline = null;
        void Worse(Role r, string? h = null) { if (r > level && r != Role.Muted && r != Role.Accent) { level = r; if (h != null) headline = h; } }

        dest = dest.Trim();
        string? dir = dest;
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(dir)) return new(Role.Warn, "Destination not reachable yet", new() { "The folder or drive could not be found, so nothing could be checked." });

        // ---- SMART-style health from Windows storage (local drives only)
        if (dest.StartsWith(@"\\")) details.Add("Network share: drive health (SMART) is not visible from here - speed test only.");
        else
        {
            var letter = Path.GetPathRoot(Path.GetFullPath(dir))?[..1];
            var smart = letter == null ? null : ReadSmart(letter);
            if (smart == null) details.Add("Drive health data is not exposed for this disk (common for RAID controllers and virtual disks) - speed test only.");
            else
            {
                var s = smart;
                details.Add($"{s.Name} ({s.Media}) - Windows reports: {s.Health}");
                if (!s.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase)) Worse(Role.Bad, "Windows reports this disk is not healthy");
                if (s.Wear is int w) { details.Add($"Wear: {w}%"); if (w >= 90) Worse(Role.Bad, "SSD wear is very high"); else if (w >= 80) Worse(Role.Warn, "SSD wear is high"); }
                if (s.Temp is int t && t > 0) { details.Add($"Temperature: {t} C"); if (t >= 70) Worse(Role.Bad, "Disk is overheating"); else if (t >= 60) Worse(Role.Warn, "Disk is running hot"); }
                if (s.ReadErr is long re && re > 0) { details.Add($"Uncorrected read errors: {re}"); Worse(Role.Bad, "Disk has uncorrected read errors"); }
                if (s.WriteErr is long we && we > 0) { details.Add($"Uncorrected write errors: {we}"); Worse(Role.Bad, "Disk has uncorrected write errors"); }
                if (s.Hours is long hrs && hrs > 0) details.Add($"Powered on for {hrs / 24} days");
            }
        }

        // ---- write / read back test with a temporary file in the destination (deleted afterwards)
        try
        {
            if (BackupEngine.DiskSpace(dir, out var free, out _) && free < (1L << 30)) details.Add("Less than 1 GB free - speed test skipped.");
            else
            {
                var (w, r, ok) = SpeedTest(dir);
                details.Add($"Write {w:0} MB/s, read-back {r:0} MB/s, data {(ok ? "matched" : "DID NOT MATCH")}");
                if (!ok) Worse(Role.Bad, "Data read back differently from what was written");
                else if (w < 20) Worse(Role.Warn, "This destination is slow");
            }
        }
        catch (Exception ex) { details.Add("Speed test could not run: " + ex.Message); Worse(Role.Warn, "Could not write a test file to the destination"); }

        var summary = headline ?? (level == Role.Good ? "Looks healthy" : "Check the details");
        return new(level, summary, details);
    }

    public static (double W, double R, bool Ok) SpeedTest(string dir)
    {
        const int mb = 192;
        var path = Path.Combine(dir, ".wcf-speedtest-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        var buf = new byte[1 << 20]; new Random(42).NextBytes(buf);
        try
        {
            var sw = Stopwatch.StartNew();
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.WriteThrough))
            { for (int i = 0; i < mb; i++) fs.Write(buf, 0, buf.Length); fs.Flush(true); }
            double w = mb / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            sw.Restart(); bool ok = true; var rb = new byte[1 << 20];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1 << 20, FileOptions.SequentialScan))
                for (int i = 0; i < mb && ok; i++) { int got = 0; while (got < rb.Length) { int n = fs.Read(rb, got, rb.Length - got); if (n <= 0) break; got += n; } ok = got == rb.Length && rb.AsSpan().SequenceEqual(buf); }
            return (w, mb / Math.Max(0.001, sw.Elapsed.TotalSeconds), ok);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    record Smart(string Name, string Media, string Health, int? Wear, int? Temp, long? ReadErr, long? WriteErr, long? Hours);

    static Smart? ReadSmart(string letter)
    {
        const string ps = "$ErrorActionPreference='SilentlyContinue';$d=Get-Partition -DriveLetter {L} | Get-Disk | Get-PhysicalDisk | Select-Object -First 1;if(-not $d){return};$r=$d | Get-StorageReliabilityCounter;[pscustomobject]@{Name=$d.FriendlyName;Media=[string]$d.MediaType;Health=[string]$d.HealthStatus;Wear=$r.Wear;Temp=$r.Temperature;ReadErr=$r.ReadErrorsUncorrected;WriteErr=$r.WriteErrorsUncorrected;Hours=$r.PowerOnHours}|ConvertTo-Json -Compress";
        try
        {
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", ps.Replace("{L}", letter) }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var task = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(25000)) { try { p.Kill(true); } catch { } return null; }
            var json = task.Result.Trim(); if (json.Length == 0) return null;
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            int? I(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            long? L(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            return new Smart(S("Name"), S("Media"), S("Health"), I("Wear"), I("Temp"), L("ReadErr"), L("WriteErr"), L("Hours"));
        }
        catch { return null; }
    }
}

/// <summary>Finds .vmx files that VMware does not list, skipping excluded locations.</summary>
public static class DiskScan
{
    static readonly string[] AlwaysSkip = { "$Recycle.Bin", "System Volume Information", "Windows", "Program Files", "Program Files (x86)", "ProgramData\\Microsoft", "node_modules" };

    public static List<string> Find(IEnumerable<string> roots, IEnumerable<string> excluded, CancellationToken ct, Action<string>? progress = null)
    {
        var ex = excluded.Select(x => x.TrimEnd('\\')).Where(x => x.Length > 0).ToList();
        var found = new List<string>();
        void Walk(string dir, int depth)
        {
            if (ct.IsCancellationRequested || depth > 12) return;
            if (ex.Any(x => dir.Equals(x, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase))) return;
            progress?.Invoke(dir);
            try
            {
                var vmx = Directory.GetFiles(dir, "*.vmx");
                if (vmx.Length > 0) { found.AddRange(vmx); return; }          // a VM folder: do not look inside it
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (AlwaysSkip.Any(s => !s.Contains('\\') && name.Equals(s, StringComparison.OrdinalIgnoreCase))) continue;
                    try { if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                    Walk(sub, depth + 1);
                }
            }
            catch { }
        }
        foreach (var r in roots) if (Directory.Exists(r)) Walk(r.TrimEnd('\\') + "\\", 0);
        return found;
    }
}


