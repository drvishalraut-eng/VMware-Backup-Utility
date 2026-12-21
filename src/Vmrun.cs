using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace WhiteCoatFoundry.VmBackup;

public class Vmrun
{
    readonly AppSettings _s;
    readonly RunLogger _log;
    public Vmrun(AppSettings s, RunLogger log) { _s = s; _log = log; }

    public (int Code, string Output) Exec(IEnumerable<string> cmd, int timeoutSec = 120, bool quiet = false, bool? local = null)
    {
        var cmdList = cmd.ToList();
        // VMs of the "My Computer" library are plain paths and are driven in local Workstation mode (-T ws); "[datastore] x/x.vmx" ids are shared VMs
        bool isLocal = local ?? cmdList.Skip(1).Any(a => a.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("["));
        // When the shared-VM connection of vmrun is not usable (Workstation 15 answers "operation not supported"), shared VMs are driven
        // through local mode with their file path: the Workstation sharing service accepts that.
        if (local != false && !isLocal && !SharedUsable && cmdList.Skip(1).Any(a => a.StartsWith("[")))
        {
            cmdList = cmdList.Select((a, i) => i > 0 && a.StartsWith("[") ? ToFsPath(a) : a).ToList();
            isLocal = true;
        }
        var psi = new ProcessStartInfo(_s.VmrunPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        var shown = new List<string>();
        void Add(string a, string? mask = null) { psi.ArgumentList.Add(a); shown.Add(mask ?? a); }
        if (isLocal) { Add("-T"); Add("ws"); }
        else
        {
            Add("-T"); Add("ws-shared"); Add("-h"); Add(_s.HostUrl);
            if (!string.IsNullOrEmpty(_s.HostUser))
            {
                Add("-u"); Add(_s.HostUser);
                Add("-p"); Add(Secret.Unprotect(_s.HostPasswordEnc), "********");
            }
        }
        int skip = isLocal ? 2 : 4;
        foreach (var c in cmdList) Add(c, c.Contains(' ') ? $"\"{c}\"" : c);
        if (!quiet) _log.Log("vmrun " + string.Join(' ', shown.Skip(skip)));

        using var p = new Process { StartInfo = psi };
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        try { p.Start(); }
        catch (Exception ex) { return (-1, "cannot start vmrun: " + ex.Message); }
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutSec * 1000))
        {
            try { p.Kill(true); } catch { }
            return (-2, "vmrun timed out after " + timeoutSec + "s");
        }
        p.WaitForExit();
        return (p.ExitCode, sb.ToString().Trim());
    }

    static IEnumerable<string> ParseVmx(string output) =>
        output.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase));

    static DateTime _sharedDownUntil = DateTime.MinValue;
    string? _sharedNote;
    /// <summary>Why the shared-VM host could not be used (null when it works or is switched off).</summary>
    public string? SharedProblem => _sharedNote;

    bool SharedUsable => _s.UseSharedHost && DateTime.Now >= _sharedDownUntil;

    List<string>? TryShared(string verb)
    {
        if (!SharedUsable) return null;
        var (c, o) = Exec(new[] { verb }, 20, quiet: true, local: false);
        if (c != 0)
        {
            _sharedNote = $"shared VM host not reachable (exit {c}): " + (string.IsNullOrWhiteSpace(o) ? "no answer" : o.Replace("\r", "").Replace("\n", " | "));
            _sharedDownUntil = DateTime.Now.AddMinutes(o.Contains("not supported", StringComparison.OrdinalIgnoreCase) ? 720 : 10);     // do not wait 20 s on every call; "not supported" will not fix itself
            _log.Log("vmrun " + verb + " (shared): " + _sharedNote + "  - using local Workstation VMs only for the next 10 minutes");
            return null;
        }
        return ParseVmx(o).ToList();
    }

    /// <summary>Running VMs: shared ones (if the host answers) plus the ones of the local Workstation library.</summary>
    public List<string> ListRunning()
    {
        var all = new List<string>();
        var shared = TryShared("list"); if (shared != null) all.AddRange(shared);
        var (c, o) = Exec(new[] { "list" }, 40, quiet: true, local: true);
        if (c != 0)
        {
            if (shared == null) throw new InvalidOperationException($"vmrun list failed (exit {c}): " + (string.IsNullOrWhiteSpace(o) ? "no output" : o) + (_sharedNote != null ? "  |  " + _sharedNote : ""));
            _log.Log($"vmrun -T ws list failed (exit {c}): {o}");
        }
        else all.AddRange(ParseVmx(o));
        if (shared == null && _s.UseSharedHost)
            try { foreach (var id in HostdInventory(_s.Datastores)) if (id.StartsWith("[") && ProbeRunning(id)) all.Add(id); }
            catch (Exception ex) { _log.Log("could not check shared VMs: " + ex.Message); }
        var l = all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (l.Count == 0 && !o.Contains("Total running VMs: 0")) _log.Log("vmrun list returned no .vmx lines. Raw answer: " + (string.IsNullOrWhiteSpace(o) ? "(empty)" : o.Replace("\r", "").Replace("\n", " | ")));
        return l;
    }

    /// <summary>Registered VMs: shared ones plus every VM in Workstation's own library (its inventory file, read for all user profiles).</summary>
    public List<string> ListRegistered()
    {
        var all = new List<string>();
        var shared = TryShared("listRegisteredVM"); if (shared != null) all.AddRange(shared);
        try { all.AddRange(LocalInventory()); } catch (Exception ex) { _log.Log("could not read Workstation inventory: " + ex.Message); }
        try
        {
            var h = HostdInventory(_s.Datastores);
            var fresh = h.Where(x => !all.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
            if (fresh.Count > 0) _log.Log($"{fresh.Count} shared VM(s) read from the sharing service files (hostd\\vmInventory.xml)" + (_sharedNote != null ? ", but the sharing service itself did not answer, so they cannot be stopped or started until the connection works" : ""));
            all.AddRange(h);
        }
        catch (Exception ex) { _log.Log("could not read hostd inventory: " + ex.Message); }
        return all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>"[standard] folder/name.vmx" to the real file path, using the service datastores and the settings.</summary>
    public string ToFsPath(string id)
    {
        var m = System.Text.RegularExpressions.Regex.Match(id, @"^\[(?<ds>[^\]]+)\]\s*(?<rel>.+)$");
        if (!m.Success) return id;
        Dictionary<string, string> ds; try { ds = HostdDatastores(); } catch { ds = new(StringComparer.OrdinalIgnoreCase); }
        if (!ds.TryGetValue(m.Groups["ds"].Value, out var root) && !_s.Datastores.TryGetValue(m.Groups["ds"].Value, out root)) return id;
        return Path.Combine(root, m.Groups["rel"].Value.Replace(@"/", @"\"));
    }

    /// <summary>True when a VM that the "My Computer" list cannot show (a shared VM) is powered on: asks vmrun about its tools state, which fails for a VM that is off.</summary>
    bool ProbeRunning(string id)
    {
        var (c, o) = Exec(new[] { "checkToolsState", id }, 20, quiet: true);
        if (c == -2) return true;              // no answer in time: assume it is running (never copy a possibly running VM)
        if (c != 0 || o.Contains("not powered on", StringComparison.OrdinalIgnoreCase) || o.Contains("Error", StringComparison.OrdinalIgnoreCase)) return false;
        if (o.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            // "unknown" is what a VM that is off can answer too: ask Windows whether a VM process holds the file, and only if that fails look at .lck folders
            var pid = VmDiag.ProcessFor(VmDiag.VmxProcesses(), ToFsPath(id));
            if (pid != null) return pid.Length > 0;
            try { var dir = Path.GetDirectoryName(ToFsPath(id)); return dir != null && Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir, "*.lck", SearchOption.AllDirectories).Any(); }
            catch { return true; }
        }
        return true;
    }

    static string HostdDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VMware", "hostd");

    /// <summary>Datastore name to folder, as the sharing service itself keeps it (hostd\datastores.xml).</summary>
    public static Dictionary<string, string> HostdDatastores()
    {
        var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var f = Path.Combine(HostdDir, "datastores.xml");
        if (!File.Exists(f)) return res;
        var doc = System.Xml.Linq.XDocument.Load(f);
        foreach (var e in doc.Descendants("LocalDatastores").SelectMany(x => x.Elements()).Where(x => x.Name.LocalName == "e"))
        {
            var n = e.Element("name")?.Value; var p = e.Element("path")?.Value;
            if (!string.IsNullOrWhiteSpace(n) && !string.IsNullOrWhiteSpace(p)) res[n.Trim()] = p.Trim();
        }
        return res;
    }

    /// <summary>Shared VMs from hostd\vmInventory.xml, written as "[datastore] folder/name.vmx" (the form vmrun wants for shared VMs).</summary>
    public static List<string> HostdInventory(Dictionary<string, string> datastores)
    {
        var res = new List<string>();
        var f = Path.Combine(HostdDir, "vmInventory.xml");
        if (!File.Exists(f)) return res;
        var ds = HostdDatastores();
        foreach (var kv in datastores) ds.TryAdd(kv.Key, kv.Value);
        foreach (var x in System.Xml.Linq.XDocument.Load(f).Descendants("vmxCfgPath"))
        {
            var p = x.Value.Trim(); if (p.Length == 0) continue;
            var hit = ds.OrderByDescending(k => k.Value.Length).FirstOrDefault(k => p.StartsWith(k.Value.TrimEnd(Path.DirectorySeparatorChar) + @"\", StringComparison.OrdinalIgnoreCase));
            if (hit.Key != null) res.Add($"[{hit.Key}] " + p.Substring(hit.Value.TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace(@"\", "/"));
            else if (!p.StartsWith("[")) res.Add(p);
        }
        return res;
    }

    /// <summary>VMs listed in %APPDATA%\VMware\inventory.vmls of every profile (My Computer library).</summary>
    public static List<string> LocalInventory()
    {
        var res = new List<string>();
        var files = new List<string>();
        var own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VMware", "inventory.vmls");
        if (File.Exists(own)) files.Add(own);
        try
        {
            var users = Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\", "Users");
            foreach (var u in Directory.GetDirectories(users))
            {
                var f = Path.Combine(u, "AppData", "Roaming", "VMware", "inventory.vmls");
                if (File.Exists(f) && !files.Contains(f, StringComparer.OrdinalIgnoreCase)) files.Add(f);
            }
        }
        catch { }
        foreach (var f in files)
            try
            {
                foreach (var line in File.ReadAllLines(f))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*vmlist\d+\.config\s*=\s*""(?<p>[^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    var p = m.Groups["p"].Value.Replace(@"\\", @"\");
                    if (p.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(p) && !p.StartsWith("[")) res.Add(p);
                }
            }
            catch { }
        return res;
    }
    public bool IsRunning(string id)
    {
        if (id.StartsWith("[") && !SharedUsable) return ProbeRunning(id);     // one quick question instead of listing everything
        return ListRunning().Any(r => string.Equals(r, id, StringComparison.OrdinalIgnoreCase));
    }

    public string ToolsState(string id)
    {
        var (c, o) = Exec(new[] { "checkToolsState", id }, 30, quiet: true);
        return c == 0 ? o.Trim() : "unknown";
    }

    public string? GuestIp(string id)
    {
        var (c, o) = Exec(new[] { "getGuestIPAddress", id }, 30, quiet: true);
        if (c != 0) return null;
        var ip = o.Trim();
        return System.Net.IPAddress.TryParse(ip, out _) ? ip : null;
    }

    /// <summary>Waits until the guest answers ping (or a TCP port if configured).</summary>
    public bool WaitForGuest(VmEntry e, int waitSec)
    {
        var deadline = DateTime.Now.AddSeconds(waitSec);
        string? host = string.IsNullOrWhiteSpace(e.ProbeHost) ? null : e.ProbeHost;
        while (DateTime.Now < deadline)
        {
            host ??= GuestIp(e.Id);
            if (host != null && Probe(host, e.ProbePort))
            {
                _log.Log($"  guest answered at {host}" + (e.ProbePort > 0 ? $":{e.ProbePort}" : " (ping)"));
                return true;
            }
            Thread.Sleep(5000);
        }
        return false;
    }

    /// <summary>True while the address answers a ping.</summary>
    public bool PingAnswers(string host) => Probe(host, 0);

    static bool Probe(string host, int port)
    {
        try
        {
            if (port > 0)
            {
                using var t = new TcpClient();
                return t.ConnectAsync(host, port).Wait(3000) && t.Connected;
            }
            using var ping = new Ping();
            return ping.Send(host, 3000).Status == IPStatus.Success;
        }
        catch { return false; }
    }
}



















