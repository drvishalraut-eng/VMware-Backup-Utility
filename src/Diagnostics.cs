using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WhiteCoatFoundry.VmBackup;

/// <summary>
/// Builds one zip with everything needed to work out why VMs are not listed: recent logs, the raw output of
/// several vmrun variants, VMware services/ports/datastore files, the settings (passwords removed) and system info.
/// It only reads and runs list commands. It never starts, stops or changes a VM.
/// </summary>
public static class LogDump
{
    static string Raw(string exe, IEnumerable<string> args, int timeoutSec, string? secret = null)
    {
        var list = args.ToList();
        string Mask(string t) => string.IsNullOrEmpty(secret) ? t : t.Replace(secret, "********");
        var sb = new StringBuilder();
        sb.AppendLine("> " + Path.GetFileName(exe) + " " + Mask(string.Join(' ', list.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))));
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in list) psi.ArgumentList.Add(a);
        var sw = Stopwatch.StartNew();
        try
        {
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch { } sb.AppendLine($"TIMED OUT after {timeoutSec}s (process stopped)"); }
            else { p.WaitForExit(); sb.AppendLine($"exit code {p.ExitCode}, {sw.Elapsed.TotalSeconds:0.0}s"); }
            string so = o.Wait(3000) ? o.Result : "(not read)", se = e.Wait(3000) ? e.Result : "(not read)";
            sb.AppendLine("--- stdout ---"); sb.AppendLine(string.IsNullOrWhiteSpace(so) ? "(empty)" : Mask(so.TrimEnd()));
            sb.AppendLine("--- stderr ---"); sb.AppendLine(string.IsNullOrWhiteSpace(se) ? "(empty)" : Mask(se.TrimEnd()));
        }
        catch (Exception ex) { sb.AppendLine("COULD NOT RUN: " + ex.Message); }
        sb.AppendLine();
        return sb.ToString();
    }

    static string Safe(Func<string> f) { try { return f(); } catch (Exception ex) { return "(failed: " + ex.Message + ")"; } }

    static string Ps(string script) => Raw("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script }, 30);

    static bool PortOpen(string host, int port)
    {
        try { using var t = new TcpClient(); return t.ConnectAsync(host, port).Wait(2500) && t.Connected; } catch { return false; }
    }

    static string Tail(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > bytes) fs.Seek(-bytes, SeekOrigin.End);
        using var r = new StreamReader(fs, Encoding.UTF8);
        return (fs.Length > bytes ? "[...older part cut...]\n" : "") + r.ReadToEnd();
    }

    static string SystemInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Created        : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"App            : {Brand.Product} {typeof(LogDump).Assembly.GetName().Version}");
        sb.AppendLine($"Exe            : {Environment.ProcessPath}");
        sb.AppendLine($"Settings file  : {AppSettings.FilePath} (exists: {File.Exists(AppSettings.FilePath)})");
        sb.AppendLine($"OS             : {Environment.OSVersion} ({System.Runtime.InteropServices.RuntimeInformation.OSDescription})");
        sb.AppendLine($"64-bit OS/proc : {Environment.Is64BitOperatingSystem}/{Environment.Is64BitProcess}");
        sb.AppendLine($".NET           : {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Machine / user : {Environment.MachineName} / {Environment.UserDomainName}\\{Environment.UserName}");
        bool admin = false; try { using var id = System.Security.Principal.WindowsIdentity.GetCurrent(); admin = new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); } catch { }
        sb.AppendLine($"Administrator  : {admin}");
        sb.AppendLine($"Culture        : {System.Globalization.CultureInfo.CurrentCulture.Name}");
        sb.AppendLine($"Tray autostart : {Autostart.IsOn()}");
        return sb.ToString();
    }

    static string RedactedSettings(AppSettings s)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
                foreach (var k in o.Select(kv => kv.Key).ToList())
                {
                    if (k.Contains("pass", StringComparison.OrdinalIgnoreCase) || k.Contains("secret", StringComparison.OrdinalIgnoreCase)) o[k] = string.IsNullOrEmpty(o[k]?.ToString()) ? "(empty)" : "(removed)";
                    else Walk(o[k]);
                }
            else if (n is JsonArray a) foreach (var x in a) Walk(x);
        }
        Walk(node);
        return node!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    static string VmrunTests(AppSettings s)
    {
        var sb = new StringBuilder();
        var exe = s.VmrunPath;
        sb.AppendLine($"Configured vmrun : {exe}");
        sb.AppendLine($"Exists           : {File.Exists(exe)}");
        if (File.Exists(exe)) sb.AppendLine("File version     : " + Safe(() => FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "?"));
        sb.AppendLine($"Host URL         : {s.HostUrl}");
        sb.AppendLine($"Host user        : {(string.IsNullOrEmpty(s.HostUser) ? "(none)" : s.HostUser)}");
        var pw = Secret.Unprotect(s.HostPasswordEnc);
        sb.AppendLine($"Host password    : {(string.IsNullOrEmpty(s.HostPasswordEnc) ? "(none stored)" : pw.Length == 0 ? "(stored but cannot be decrypted on this machine)" : "(stored, hidden)")}");
        sb.AppendLine();
        sb.AppendLine("Other vmrun.exe copies on this machine:");
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            foreach (var sub in new[] { @"VMware\VMware Workstation", @"VMware\VMware VIX", @"VMware\VMware Player" })
            { var f = Path.Combine(root, sub, "vmrun.exe"); sb.AppendLine($"  {f}  ->  {(File.Exists(f) ? "FOUND" : "no")}"); }
        sb.AppendLine();
        if (!File.Exists(exe)) { sb.AppendLine("vmrun.exe is not at the configured path, so no vmrun tests were run."); return sb.ToString(); }

        string[] auth = string.IsNullOrEmpty(s.HostUser) ? Array.Empty<string>() : new[] { "-u", s.HostUser, "-p", pw };
        IEnumerable<string> Shared(string url, bool withAuth, string cmd) => new[] { "-T", "ws-shared", "-h", url }.Concat(withAuth ? auth : Array.Empty<string>()).Append(cmd);

        sb.AppendLine("==== 1. Exactly what the app runs: running VMs ====");
        sb.Append(Raw(exe, Shared(s.HostUrl, true, "list"), 25, pw));
        sb.AppendLine("==== 2. Exactly what the app runs: registered VMs ====");
        sb.Append(Raw(exe, Shared(s.HostUrl, true, "listRegisteredVM"), 25, pw));
        if (auth.Length > 0)
        {
            sb.AppendLine("==== 3. Same as 1 but WITHOUT the saved login ====");
            sb.Append(Raw(exe, Shared(s.HostUrl, false, "list"), 25, pw));
        }
        foreach (var u in new[] { "https://localhost:443/sdk", "https://127.0.0.1:443/sdk", "https://localhost:8333/sdk" }.Where(u => !u.Equals(s.HostUrl, StringComparison.OrdinalIgnoreCase)))
        {
            sb.AppendLine($"==== Other host URL: {u} (running VMs, saved login) ====");
            sb.Append(Raw(exe, Shared(u, true, "list"), 25, pw));
        }
        sb.AppendLine("==== Local Workstation mode (no shared host): running VMs ====");
        sb.Append(Raw(exe, new[] { "-T", "ws", "list" }, 25));
        sb.AppendLine("==== vmrun with no arguments (version and usage) ====");
        sb.Append(Raw(exe, Array.Empty<string>(), 15));
        return sb.ToString();
    }

    static string VmwareEnvironment(AppSettings s)
    {
        var sb = new StringBuilder();
        sb.AppendLine("==== VMware services ====");
        sb.AppendLine(Ps("Get-Service | Where-Object { $_.Name -match '^VM(ware|Auth|net)|vmware|vmnat|vmx' -or $_.DisplayName -match 'VMware' } | Format-Table Name,Status,StartType,DisplayName -AutoSize | Out-String -Width 220"));
        sb.AppendLine("==== VMware processes ====");
        sb.AppendLine(Ps("Get-Process | Where-Object { $_.ProcessName -match 'vm' } | Sort-Object ProcessName | Format-Table Id,ProcessName,Path -AutoSize | Out-String -Width 260"));
        sb.AppendLine("==== Listening ports of interest ====");
        sb.AppendLine(Ps("Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -in 443,902,8307,8333,8222,8223 } | Sort-Object LocalPort | Format-Table LocalAddress,LocalPort,OwningProcess -AutoSize | Out-String -Width 200"));
        sb.AppendLine("Connect tests from this app: " + string.Join(", ", new[] { 443, 902, 8333 }.Select(p => $"localhost:{p}={(PortOpen("localhost", p) ? "open" : "closed")}")));
        sb.AppendLine();
        sb.AppendLine("==== Datastore folders used to turn [standard] name/name.vmx into a file path ====");
        foreach (var kv in s.Datastores)
        {
            sb.AppendLine($"[{kv.Key}] -> {kv.Value}   exists: {Directory.Exists(kv.Value)}");
            sb.AppendLine(Safe(() =>
            {
                if (!Directory.Exists(kv.Value)) return "   (folder missing: fix Datastores in settings.json)";
                var dirs = Directory.GetDirectories(kv.Value).Take(40).Select(d => "   " + Path.GetFileName(d));
                var vmx = Directory.EnumerateFiles(kv.Value, "*.vmx", SearchOption.AllDirectories).Take(40).Select(f => "   vmx: " + f);
                return string.Join(Environment.NewLine, dirs.Concat(vmx));
            }));
        }
        sb.AppendLine();
        var pd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VMware", "VMware Workstation");
        sb.AppendLine($"==== {pd} ====");
        sb.AppendLine(Safe(() => Directory.Exists(pd) ? string.Join(Environment.NewLine, Directory.EnumerateFileSystemEntries(pd).Take(60).Select(f => "   " + Path.GetFileName(f))) : "(folder does not exist)"));
        var inv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VMware", "inventory.vmls");
        sb.AppendLine($"---- {inv} ----"); sb.AppendLine(Safe(() => File.Exists(inv) ? Tail(inv, 12000) : "(not found)"));
        sb.AppendLine("VMs the app finds in the local library: " + Safe(() => string.Join(" ; ", Vmrun.LocalInventory())));
        foreach (var rel in new[] { @"hostd\datastores.xml", @"hostd\vmInventory.xml", @"hostd\vmAutoStart.xml" })
        {
            var f = Path.Combine(pd, rel);
            sb.AppendLine($"---- {f} ----");
            sb.AppendLine(Safe(() => File.Exists(f) ? Tail(f, 12000) : "(not found)"));
        }
        return sb.ToString();
    }

    /// <summary>Creates the zip and returns its path.</summary>
    public static string Create(AppSettings s)
    {
        string name = $"WCF-log-dump-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        string path = Path.Combine(AppSettings.BaseDir, name);
        try { using var t = File.Create(path); } catch { path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), name); }
        using (var fs = new FileStream(path, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string entry, string text) { var e = zip.CreateEntry(entry, CompressionLevel.Optimal); using var w = new StreamWriter(e.Open(), new UTF8Encoding(false)); w.Write(text); }
            Add("00-README.txt", "White Coat Foundry VM Backup - log dump\r\n\r\nWhat is inside:\r\n  system.txt            the PC, Windows, .NET and who ran the app\r\n  settings.json         your settings. Passwords are removed.\r\n  vmrun-tests.txt       the raw answers of vmrun to the list commands (nothing is started or stopped)\r\n  vm-status.txt         for each VM: what vmrun, the lock files, the VM process and a ping say, and what the app decided\r\n  vmware.txt            VMware services, ports, datastore folders and VMware's own inventory files\r\n  logs\\                 the most recent run logs\r\n\r\nThe dump contains VM names, folder paths and the user name of the PC. It contains no passwords.\r\n");
            Add("system.txt", Safe(SystemInfo));
            Add("settings.json", Safe(() => RedactedSettings(s)));
            Add("vmrun-tests.txt", Safe(() => VmrunTests(s)));
            Add("vmware.txt", Safe(() => VmwareEnvironment(s)));
            Add("vm-status.txt", Safe(() => VmDiag.Report(VmDiag.Collect(s, s.Vms.Where(v => !v.Missing).ToList()))));
            try
            {
                if (Directory.Exists(AppSettings.LogDir))
                    foreach (var f in new DirectoryInfo(AppSettings.LogDir).GetFiles("*.log").OrderByDescending(x => x.LastWriteTime).Take(15))
                        Add("logs/" + f.Name, Safe(() => Tail(f.FullName, 200_000)));
                else Add("logs/none.txt", "No logs folder yet.");
            }
            catch (Exception ex) { Add("logs/error.txt", ex.Message); }
        }
        return path;
    }

    /// <summary>For the buttons: builds the zip in the background, then shows it in Explorer.</summary>
    public static async Task RunUi(Form? owner, AppSettings s, FlatButton? button = null)
    {
        var old = button?.Text;
        if (button != null) { button.Enabled = false; button.Text = "Collecting..."; }
        try
        {
            var path = await Task.Run(() => Create(s));
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
            MessageBox.Show(owner, $"The log dump is ready:\n\n{path}\n\nSend that one file. It contains no passwords.", Brand.Product, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(owner, "Could not create the log dump: " + ex.Message, Brand.Product, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { if (button != null && !button.IsDisposed) { button.Enabled = true; button.Text = old ?? button.Text; } }
    }
}




