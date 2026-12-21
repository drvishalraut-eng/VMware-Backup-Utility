namespace WhiteCoatFoundry.VmBackup;

/// <summary>Owns the app's lifetime so the wizard and the advanced window can hand over to each other.</summary>
public class Shell : ApplicationContext
{
    static Shell? _me;

    public static void Start(string? force = null)
    {
        var mode = force ?? AppSettings.Load().UiMode;
        _me = new Shell();
        _me.Open(mode == "advanced" ? new MainForm() : new WizardForm());
        Application.Run(_me);
    }

    void Open(Form f)
    {
        f.FormClosed += (_, _) => { if (Application.OpenForms.Count == 0) ExitThread(); };
        f.Show();
    }

    /// <summary>Opens the other interface, remembers the choice, and closes the current window.</summary>
    public static void Switch(Form current, string mode)
    {
        try { var s = AppSettings.Load(); s.UiMode = mode; s.ThemeChoice = Theme.Night ? "night" : "day"; s.Save(); } catch { }
        Form next = mode == "advanced" ? new MainForm() : new WizardForm();
        if (_me != null) { _me.Open(next); next.Location = current.Location; }
        current.Close();
    }
}
