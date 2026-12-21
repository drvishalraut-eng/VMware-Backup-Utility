namespace WhiteCoatFoundry.VmBackup;

/// <summary>Owns the app's lifetime: the two windows, the tray icon and the watcher.</summary>
public class Shell : ApplicationContext
{
    static Shell? _me;
    static Mutex? _trayMutex;
    static bool _resident;      // started with --tray: stays alive in the tray when every window is closed

    public static TrayService? Tray { get; private set; }
    /// <summary>Windows that may really close (Exit, switching views) instead of hiding to the tray.</summary>
    public static readonly HashSet<Form> Bypass = new();

    public static void Start(string? force = null, bool trayOnly = false)
    {
        var s = AppSettings.Shared;
        var mode = force ?? s.UiMode;
        _me = new Shell();
        _resident = trayOnly;
        if (trayOnly) { if (!EnsureTray()) return; }      // another copy already owns the tray
        else if (s.Schedule.UseWatcher) EnsureTray();
        if (!trayOnly) _me.Open(MakeWindow(mode));
        Application.Run(_me);
    }

    static Form MakeWindow(string mode) => mode == "advanced" ? new MainForm() : new WizardForm();

    void Open(Form f)
    {
        f.FormClosed += (_, _) => { Bypass.Remove(f); if (Application.OpenForms.Count == 0 && !_resident) ExitApp(); };
        f.Show();
    }

    /// <summary>Creates the tray icon once. Returns false if another copy of the app already owns it.</summary>
    public static bool EnsureTray()
    {
        if (Tray != null) return true;
        try
        {
            if (_trayMutex == null)
            {
                var m = new Mutex(true, @"Local\WhiteCoatFoundry.VmBackup.Tray", out bool created);
                if (!created) { m.Dispose(); return false; }
                _trayMutex = m;
            }
        }
        catch { }
        Tray = new TrayService();
        return true;
    }

    public static void SettingsChanged()
    {
        if (AppSettings.Shared.Schedule.UseWatcher || AppSettings.Shared.Tray.CloseToTray) EnsureTray();
    }

    /// <summary>Brings the main window back (from the tray), opening one if none exists.</summary>
    public static void ShowMain()
    {
        var f = Application.OpenForms.Cast<Form>().FirstOrDefault(x => x is WizardForm or global::WhiteCoatFoundry.VmBackup.MainForm);
        if (f == null) { f = MakeWindow(AppSettings.Shared.UiMode); _me?.Open(f); }
        if (!f.Visible) f.Show();
        if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
        f.Activate(); f.BringToFront();
    }

    static bool _exiting;
    public static void ExitApp()
    {
        if (_exiting) return;
        var running = BackupEngine.RunLocked();
        if (running && MessageBox.Show("A backup is running right now. Quitting leaves the VM being copied powered off until you start it.\n\nQuit anyway?", Brand.Product, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _exiting = true;
        foreach (Form f in Application.OpenForms.Cast<Form>().ToList()) { Bypass.Add(f); }
        foreach (Form f in Application.OpenForms.Cast<Form>().ToList()) f.Close();
        try { Tray?.Dispose(); } catch { }
        Tray = null;
        try { _trayMutex?.ReleaseMutex(); _trayMutex?.Dispose(); } catch { }
        _me?.ExitThread();
    }

    /// <summary>Opens the other interface, remembers the choice, and closes the current window.</summary>
    public static void Switch(Form current, string mode)
    {
        try { var s = AppSettings.Shared; s.UiMode = mode; s.ThemeChoice = Theme.Night ? "night" : "day"; s.Save(); } catch { }
        Form next = MakeWindow(mode);
        if (_me != null) { _me.Open(next); next.Location = current.Location; }
        Bypass.Add(current);
        current.Close();
    }
}




