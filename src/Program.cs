using System.Runtime.InteropServices;

namespace WhiteCoatFoundry.VmBackup;

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        bool run = args.Contains("--run"), dry = args.Contains("--dry-run"), listNew = args.Contains("--list-new");
        if (run || dry || listNew)
        {
            AttachConsole(-1);
            var s = AppSettings.Load();
            using var log = new RunLogger(listNew ? "list" : dry ? "dryrun" : "run");
            var eng = new BackupEngine(s, log);
            try
            {
                if (listNew)
                {
                    eng.Discover(); s.Save();
                    foreach (var v in s.Vms) log.Log($"{v.State,-9} {v.Name}  ({v.Id})");
                    return 0;
                }
                return eng.Run(dry, null, honorWindow: run).Failures == 0 ? 0 : 1;
            }
            catch (Exception ex) { log.Log("ERROR: " + ex.Message); return 2; }
        }
        ApplicationConfiguration.Initialize();
        var ti = Array.IndexOf(args, "--theme");
        if (ti >= 0 && ti + 1 < args.Length) { Theme.Forced = true; Theme.Mode = args[ti + 1].StartsWith("d", StringComparison.OrdinalIgnoreCase) ? ThemeMode.Day : ThemeMode.Night; }
        var xi = Array.IndexOf(args, "--transfer-png");
        if (xi >= 0 && xi + 1 < args.Length)
        {
            using var f = new TransferForm(null); f.LoadDemo(); f.Show();
            Application.DoEvents();
            var sb = new System.Text.StringBuilder();
            void Dump(Control c, int d) { sb.AppendLine(new string(' ', d * 2) + c.GetType().Name + " " + c.Bounds + " vis=" + c.Visible); foreach (Control ch in c.Controls) Dump(ch, d + 1); }
            Dump(f, 0); File.WriteAllText(args[xi + 1] + ".txt", sb.ToString());
            using var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); bmp.Save(args[xi + 1]); return 0;
        }
        var dc = Array.IndexOf(args, "--disk-check");   // test helper: print the destination health check to a text file
        if (dc >= 0 && dc + 2 < args.Length)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew(); var r = DiskHealth.Check(args[dc + 1]);
            File.WriteAllLines(args[dc + 2], new[] { $"{r.Level}: {r.Summary} ({sw.Elapsed.TotalSeconds:0.0}s)" }.Concat(r.Details)); return 0;
        }
        var lv = Array.IndexOf(args, "--transfer-live");   // test helper: real engine run, screenshots mid-copy, pause check
        if (lv >= 0 && lv + 2 < args.Length)
        {
            var s = AppSettings.Load();
            using var log = new RunLogger("live");
            var eng = new BackupEngine(s, log);
            using var f = new TransferForm(eng); log.Line += f.AddLog; f.Show();
            var report = new List<string>();
            void Pump(double secs) { var e = DateTime.Now.AddSeconds(secs); while (DateTime.Now < e) { Application.DoEvents(); Thread.Sleep(30); } }
            void Shot(string name) { using var b = new Bitmap(f.Width, f.Height); f.DrawToBitmap(b, new Rectangle(Point.Empty, b.Size)); b.Save(args[lv + 1] + name + ".png"); }
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { args[lv + 2] };
            var seen = new List<string>(); eng.Transfer += t => { if (seen.Count == 0 || seen[^1] != t.Phase) seen.Add(t.Phase); };
            var task = Task.Run(() => eng.Run(false, ids));
            long last = 0; bool paused = false, resumed = false; var start = DateTime.Now; int shots = 0;
            eng.Transfer += t =>
            {
                if (t.Phase == "Copy" && t.Copied > last) last = t.Copied;
            };
            while (!task.IsCompleted && (DateTime.Now - start).TotalMinutes < 8)
            {
                Pump(0.5);
                if (last > 200L << 20 && shots == 0) { Pump(1.5); Shot("-copy"); shots++; }
                if (shots == 1 && !paused) { eng.SetPaused(true); paused = true; Pump(1.5); var a = last; Pump(3); report.Add($"paused: copied {a >> 20} MB -> {last >> 20} MB after 3s (should be ~equal)"); Shot("-paused"); eng.SetPaused(false); resumed = true; }
            }
            task.Wait();
            Pump(1.2);
            f.Finish(task.Result); Pump(0.5); Shot("-done");
            report.Add("phases seen: " + string.Join(" > ", seen)); report.Add($"results: {string.Join("; ", task.Result.Results.Select(r => r.Name + " " + r.Status + " " + r.Message))}");
            report.Add($"resumed={resumed}");
            File.WriteAllLines(args[lv + 1] + "-report.txt", report); return 0;
        }
        var pi = Array.IndexOf(args, "--about-png");
        if (pi >= 0 && pi + 1 < args.Length)
        {
            using var f = new AboutForm(); f.Show();
            using var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); bmp.Save(args[pi + 1]); return 0;
        }
        var ui = Array.IndexOf(args, "--ui-png");
        if (ui >= 0 && ui + 1 < args.Length)
        {
            using var f = new MainForm(); f.Show();
            var end = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < end) { Application.DoEvents(); Thread.Sleep(50); }
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); bmp.Save(args[ui + 1]); return 0;
        }
        if (args.Contains("--about")) { Application.Run(new AboutForm()); return 0; }
        var wz = Array.IndexOf(args, "--wizard-png");   // test helper: render wizard page N to a PNG
        if (wz >= 0 && wz + 2 < args.Length)
        {
            using var f = new WizardForm(); f.Show();
            var end = DateTime.Now.AddSeconds(6);
            while (DateTime.Now < end) { Application.DoEvents(); Thread.Sleep(50); }
            if (args.Contains("--tick-first")) { }
            f.ShowPage(int.Parse(args[wz + 2]));
            end = DateTime.Now.AddSeconds(args.Length > wz + 3 && int.TryParse(args[wz + 3], out var w) ? w : 1); while (DateTime.Now < end) { Application.DoEvents(); Thread.Sleep(50); }
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size)); bmp.Save(args[wz + 1]); return 0;
        }
        Shell.Start(args.Contains("--advanced") ? "advanced" : args.Contains("--wizard") ? "wizard" : null);
        return 0;
    }
}
