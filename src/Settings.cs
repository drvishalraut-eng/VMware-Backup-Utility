using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhiteCoatFoundry.VmBackup;

public enum VmState { New, Protected, Ignored }

public class VmEntry
{
    public string Id { get; set; } = "";            // exactly as vmrun lists it, e.g. "[standard] web01/web01.vmx"
    public string Name { get; set; } = "";
    public string FsVmx { get; set; } = "";          // resolved filesystem path of the .vmx
    public VmState State { get; set; } = VmState.New;
    public bool FirstBackupDone { get; set; }        // "back up once, then ask" for New VMs
    public int Order { get; set; } = 100;            // lower runs first
    public int? Retention { get; set; }              // null = use global
    public bool? VerifyHash { get; set; }            // null = use global
    public string ProbeHost { get; set; } = "";      // optional override of guest IP
    public int ProbePort { get; set; }               // 0 = ping, else TCP port (e.g. 22)
    public DateTime? Expires { get; set; }           // Protected VMs flip to Ignored after this date
    public DateTime FirstSeen { get; set; } = DateTime.Now;
    public DateTime? LastSeen { get; set; }
    public DateTime? LastBackup { get; set; }
    public string Notes { get; set; } = "";
    public bool Unregistered { get; set; }           // found by disk scan, not known to VMware: Id is the .vmx path, never stopped/started
    [JsonIgnore] public bool Missing { get; set; }
    [JsonIgnore] public bool Running { get; set; }
}

public class EmailSettings
{
    public bool Enabled { get; set; }                // off by default
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public string User { get; set; } = "";
    public string PasswordEnc { get; set; } = "";    // Gmail App Password, DPAPI-protected
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

public class ScheduleSettings
{
    public bool Enabled { get; set; }                // a recurring job was created from the app
    public string Day { get; set; } = "SUN";         // SUN..SAT, or DAILY
    public string Time { get; set; } = "02:00";      // when the job starts
    public bool WindowEnabled { get; set; }          // only start VMs that can finish inside the window
    public string WindowEnd { get; set; } = "06:00";
    public bool UseWatcher { get; set; }             // the tray watcher starts this schedule (runs while someone is logged in)
    public DateTime? LastRun { get; set; }           // last scheduled/watcher run that actually processed a VM
}

/// <summary>The last destination disk check, kept so the wizard does not repeat the slow test and the tray can redo it weekly.</summary>
public class DiskCheckInfo
{
    public string Dest { get; set; } = "";
    public DateTime When { get; set; }
    public string Level { get; set; } = "Good";
    public string Summary { get; set; } = "";
    public List<string> Details { get; set; } = new();
}

/// <summary>Tray, start-with-Windows and notification preferences.</summary>
public class TraySettings
{
    public bool StartWithWindows { get; set; }       // HKCU Run entry, opens straight into the tray
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; }            // the close button hides to the tray (always on while the watcher is in use)
    public bool WatchNewVms { get; set; } = true;    // notify when VMware lists a VM the app has not seen
    public string NotifyLevel { get; set; } = "talkative";   // quiet (failures) / normal / talkative (every step)
}

public class AppSettings
{
    public string VmrunPath { get; set; } = @"C:\Program Files (x86)\VMware\VMware Workstation\vmrun.exe";
    public string HostUrl { get; set; } = "https://localhost:443/sdk";
    public string HostUser { get; set; } = "";
    public string HostPasswordEnc { get; set; } = "";
    public Dictionary<string, string> Datastores { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["standard"] = @"C:\ProgramData\VMware\VMware Workstation\Shared VMs"
    };
    public string Destination { get; set; } = "";
    public int ShutdownTimeoutSec { get; set; } = 300;
    public bool AllowHardStop { get; set; }          // off by default
    public bool VerifyHash { get; set; }             // off by default (extends downtime)
    public string ThemeChoice { get; set; } = "auto";   // auto = follow Windows, or day / night
    public string UiMode { get; set; } = "wizard";      // wizard or advanced
    public bool ShutdownAllFirst { get; set; } = true;  // stop every VM in order (each confirmed down by ping), copy all, then start them again in reverse order
    public bool RestartAfter { get; set; } = true;      // turn VMs that were running back on after backup
    public string ChecksumKind { get; set; } = "sha256"; // used when VerifyHash is on: crc32 or sha256
    public double LastMBps { get; set; }                // measured copy speed, used to fit the allowed window
    public List<string> ScanRoots { get; set; } = new();
    public List<string> ExcludedPaths { get; set; } = new();
    public int RetentionCount { get; set; } = 3;
    public int BootWaitSec { get; set; } = 600;
    public int FreeSpaceHeadroomPct { get; set; } = 5;
    public List<string> TempNamePatterns { get; set; } = new() { "tmp-*", "temp-*", "test-*", "scratch*", "lab-*", "*-old", "*-copy" };
    public List<VmEntry> Vms { get; set; } = new();
    public EmailSettings Email { get; set; } = new();
    public ScheduleSettings Schedule { get; set; } = new();
    public TraySettings Tray { get; set; } = new();
    public DiskCheckInfo? DiskCheck { get; set; }
    public List<DriveRecord> Drives { get; set; } = new();   // every physical drive, last health read and speed test
    public int DiskCheckDays { get; set; } = 7;      // the disk check is repeated automatically this often (tray) and reused until then (wizard)
    public string CopyEngine { get; set; } = "fast";     // "fast" (built-in, hashes while copying) or "robocopy"
    public bool UseSharedHost { get; set; } = true;   // also ask the Workstation Server (shared VMs); if it does not answer, only local library VMs are used

    static AppSettings? _shared;
    static readonly object SaveLock = new();
    /// <summary>One instance shared by the windows, the tray and the watcher, so nobody saves a stale copy over another.</summary>
    public static AppSettings Shared => _shared ??= Load();

    // ---- persistence (portable: next to the exe) ----
    public static string BaseDir => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    public static string FilePath => Path.Combine(BaseDir, "settings.json");
    public static string LogDir => Path.Combine(BaseDir, "logs");

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Opt) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            // Keep the broken file, start fresh rather than crash.
            try { File.Copy(FilePath, FilePath + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss")); } catch { }
            Console.Error.WriteLine("settings.json unreadable: " + ex.Message);
        }
        return new AppSettings();
    }

    public void Save()
    {
        lock (SaveLock)
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opt));
            File.Move(tmp, FilePath, true);
        }
    }
}

/// <summary>DPAPI, machine scope: works for the GUI user and for a SYSTEM scheduled task alike.</summary>
public static class Secret
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WhiteCoatFoundry.VmBackup");
    public static string Protect(string plain) =>
        string.IsNullOrEmpty(plain) ? "" :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine));
    public static string Unprotect(string enc)
    {
        if (string.IsNullOrEmpty(enc)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(enc), Entropy, DataProtectionScope.LocalMachine)); }
        catch { return ""; }
    }
}







