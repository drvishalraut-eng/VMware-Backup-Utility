namespace WhiteCoatFoundry.VmBackup;

public class RunLogger : IDisposable
{
    readonly StreamWriter _w;
    readonly object _lock = new();
    public string Path { get; }
    public event Action<string>? Line;

    public RunLogger(string tag = "run")
    {
        Directory.CreateDirectory(AppSettings.LogDir);
        Path = System.IO.Path.Combine(AppSettings.LogDir, $"{tag}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        _w = new StreamWriter(new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    public void Log(string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}";
        lock (_lock) { _w.WriteLine(line); }
        try { Console.WriteLine(line); } catch { }
        Line?.Invoke(line);
    }

    public void Dispose() => _w.Dispose();
}
