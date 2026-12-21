using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Text;

namespace WhiteCoatFoundry.VmBackup;

public static class Mailer
{
    /// <summary>Optional, off by default. Sends only when there is a failure (or unreviewed VMs alongside one).</summary>
    public static void SendIfNeeded(AppSettings s, RunLogger log, RunSummary sum)
    {
        var m = s.Email;
        if (!m.Enabled || sum.Failures == 0) return;
        try
        {
            var body = new StringBuilder();
            body.AppendLine($"White Coat Foundry VM Backup on {Environment.MachineName}: {sum.Failures} failure(s).\n");
            foreach (var r in sum.Results) body.AppendLine($"{r.Status,-8} {r.Name}: {r.Message}");
            if (sum.Unreviewed.Count > 0) { body.AppendLine("\nVMs waiting for your decision:"); foreach (var u in sum.Unreviewed) body.AppendLine(" - " + u); }
            body.AppendLine("\nLog: " + log.Path);

            using var c = new SmtpClient(m.SmtpHost, m.Port)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(m.User, Secret.Unprotect(m.PasswordEnc))
            };
            c.Send(new MailMessage(string.IsNullOrWhiteSpace(m.From) ? m.User : m.From, m.To,
                $"[VM Backup] FAILURE on {Environment.MachineName}", body.ToString()));
            log.Log("Alert email sent.");
        }
        catch (Exception ex) { log.Log("Could not send alert email: " + ex.Message); }
    }
}

public static class Scheduler
{
    public const string TaskName = "WhiteCoatFoundry VM Backup";

    public static (bool Ok, string Message) Create(string day, string time)
    {
        var exe = Environment.ProcessPath!;
        bool daily = day.Equals("DAILY", StringComparison.OrdinalIgnoreCase);
        var a = new List<string> { "/Create", "/F", "/TN", TaskName, "/SC", daily ? "DAILY" : "WEEKLY" };
        if (!daily) { a.Add("/D"); a.Add(day); }
        a.AddRange(new[] { "/ST", time, "/RU", "SYSTEM", "/RL", "HIGHEST", "/TR", $"\"{exe}\" --run" });
        return Run(a.ToArray());
    }

    public static (bool Ok, string Message) Remove() => Run("/Delete", "/F", "/TN", TaskName);

    static (bool, string) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode == 0, o.Trim() + (p.ExitCode != 0 ? "\n(Run this app as Administrator to manage the schedule.)" : ""));
    }
}
