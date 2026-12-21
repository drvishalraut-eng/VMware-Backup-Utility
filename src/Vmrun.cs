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

    public (int Code, string Output) Exec(IEnumerable<string> cmd, int timeoutSec = 120, bool quiet = false)
    {
        var psi = new ProcessStartInfo(_s.VmrunPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        var shown = new List<string>();
        void Add(string a, string? mask = null) { psi.ArgumentList.Add(a); shown.Add(mask ?? a); }
        Add("-T"); Add("ws-shared"); Add("-h"); Add(_s.HostUrl);
        if (!string.IsNullOrEmpty(_s.HostUser))
        {
            Add("-u"); Add(_s.HostUser);
            Add("-p"); Add(Secret.Unprotect(_s.HostPasswordEnc), "********");
        }
        foreach (var c in cmd) Add(c, c.Contains(' ') ? $"\"{c}\"" : c);
        if (!quiet) _log.Log("vmrun " + string.Join(' ', shown.Skip(4)));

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

    public List<string> ListRunning()
    {
        var (c, o) = Exec(new[] { "list" }, 60, quiet: true);
        if (c != 0) throw new InvalidOperationException($"vmrun list failed (exit {c}): " + (string.IsNullOrWhiteSpace(o) ? "no output" : o));
        var l = ParseVmx(o).ToList();
        if (l.Count == 0 && !o.Contains("Total running VMs: 0")) _log.Log("vmrun list returned no .vmx lines. Raw answer: " + (string.IsNullOrWhiteSpace(o) ? "(empty)" : o.Replace("\r", "").Replace("\n", " | ")));
        return l;
    }

    public List<string> ListRegistered()
    {
        var (c, o) = Exec(new[] { "listRegisteredVM" }, 60, quiet: true);
        if (c != 0) { _log.Log($"vmrun listRegisteredVM not usable (exit {c}): " + (string.IsNullOrWhiteSpace(o) ? "no output" : o.Replace("\r", "").Replace("\n", " | "))); return new List<string>(); }   // optional: not every build supports it
        var l = ParseVmx(o).ToList();
        if (l.Count == 0 && !o.Contains("Total registered VMs: 0")) _log.Log("vmrun listRegisteredVM returned no .vmx lines. Raw answer: " + (string.IsNullOrWhiteSpace(o) ? "(empty)" : o.Replace("\r", "").Replace("\n", " | ")));
        return l;
    }

    public bool IsRunning(string id) =>
        ListRunning().Any(r => string.Equals(r, id, StringComparison.OrdinalIgnoreCase));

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



