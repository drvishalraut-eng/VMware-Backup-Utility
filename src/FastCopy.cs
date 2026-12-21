using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace WhiteCoatFoundry.VmBackup;

/// <summary>
/// The copy engine: one read pass over the source, overlapped with the writes (a reader thread feeds a writer through a few big
/// buffers), small files in parallel, and the checksum of the big disk files computed from the very bytes being read, so the
/// source is never read a second time. Never deletes or changes anything in the source.
/// </summary>
public sealed class FastCopier
{
    public sealed record Result(bool Ok, List<string> Errors, Dictionary<string, string> Hashes, int Files, long Bytes);

    const int Block = 4 << 20;                 // 4 MB per read/write
    const long SmallFile = 64L << 20;          // below this, files are copied several at a time
    readonly ManualResetEventSlim _gate = new(true);
    long _copied;

    /// <summary>Bytes written so far (rolled back for a file that is retried).</summary>
    public long Copied => Interlocked.Read(ref _copied);
    public void SetPaused(bool pause) { if (pause) _gate.Reset(); else _gate.Set(); }

    public Result Run(string src, string dst, Func<string, bool> wantHash, bool crc, Action<string> log, string? copyLog = null)
    {
        src = src.TrimEnd('\\'); dst = dst.TrimEnd('\\');
        var errors = new ConcurrentBag<string>();
        var hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileInfo>();
        StreamWriter? cl = null;
        if (copyLog != null) { Directory.CreateDirectory(Path.GetDirectoryName(copyLog)!); cl = new StreamWriter(new FileStream(copyLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true }; }
        void CL(string m) { if (cl == null) return; lock (cl) cl.WriteLine($"{DateTime.Now:HH:mm:ss}  {m}"); }

        try
        {
            // walk the tree (junctions and symlinks are not followed, as before)
            void Walk(string dir)
            {
                Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, dir)));
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles()) files.Add(f);
                foreach (var d in new DirectoryInfo(dir).EnumerateDirectories())
                    if ((d.Attributes & FileAttributes.ReparsePoint) == 0) Walk(d.FullName);
            }
            Walk(src);
            long total = files.Sum(f => f.Length);
            log($"  copy engine: {files.Count} files, {total / 1048576.0 / 1024:0.0} GB, 4 MB blocks, read and write overlapped" + (files.Any(f => wantHash(Path.GetRelativePath(src, f.FullName))) ? $", {(crc ? "CRC32" : "SHA-256")} of the disk files computed while reading" : ""));

            void One(FileInfo f)
            {
                var rel = Path.GetRelativePath(src, f.FullName);
                var target = Path.Combine(dst, rel);
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    long added = 0;
                    try
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var h = CopyFile(f, target, wantHash(rel), crc, ref added);
                        if (h != null) hashes[rel] = h;
                        var mbps = f.Length / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        CL($"{rel}  {f.Length} bytes  {mbps:0} MB/s" + (h != null ? "  hash " + h[..Math.Min(16, h.Length)] : ""));
                        if (f.Length >= (512L << 20)) log($"  copied {rel} ({f.Length / 1073741824.0:0.0} GB) at {mbps:0} MB/s");
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Interlocked.Add(ref _copied, -added);
                        CL($"{rel}  attempt {attempt} failed: {ex.Message}");
                        if (attempt == 3) { errors.Add($"{rel}: {ex.Message}"); return; }
                        Thread.Sleep(5000);
                    }
                }
            }

            // big files one at a time (each already uses read/write overlap), small ones four at a time
            foreach (var f in files.Where(f => f.Length >= SmallFile).OrderByDescending(f => f.Length)) { One(f); if (!errors.IsEmpty) break; }
            if (errors.IsEmpty) Parallel.ForEach(files.Where(f => f.Length < SmallFile), new ParallelOptions { MaxDegreeOfParallelism = 4 }, One);
            return new Result(errors.IsEmpty, errors.ToList(), hashes.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase), files.Count, Copied);
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            return new Result(false, errors.ToList(), hashes.ToDictionary(k => k.Key, v => v.Value), files.Count, Copied);
        }
        finally { cl?.Dispose(); }
    }

    /// <summary>Copies one file; returns its checksum when asked for one.</summary>
    string? CopyFile(FileInfo f, string target, bool hash, bool crc, ref long added)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var sfs = new FileStream(f.FullName, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 0, Options = FileOptions.SequentialScan });
        using var dfs = new FileStream(target, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.SequentialScan, PreallocationSize = f.Length });

        IncrementalHash? sha = hash && !crc ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var crc32 = hash && crc ? new System.IO.Hashing.Crc32() : null;
        long local = 0;

        if (f.Length <= Block)
        {
            var buf = ArrayPool<byte>.Shared.Rent(Block);
            try
            {
                int n;
                while ((n = sfs.Read(buf, 0, Block)) > 0)
                {
                    _gate.Wait();
                    sha?.AppendData(buf, 0, n); crc32?.Append(buf.AsSpan(0, n));
                    dfs.Write(buf, 0, n); Interlocked.Add(ref _copied, n); local += n;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buf); added = local; }
        }
        else
        {
            using var cts = new CancellationTokenSource();
            using var queue = new BlockingCollection<(byte[] Buf, int N)>(6);
            Exception? readError = null;
            var reader = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var buf = ArrayPool<byte>.Shared.Rent(Block);
                        int n = sfs.Read(buf, 0, Block);
                        if (n <= 0) { ArrayPool<byte>.Shared.Return(buf); break; }
                        sha?.AppendData(buf, 0, n); crc32?.Append(buf.AsSpan(0, n));
                        try { queue.Add((buf, n), cts.Token); } catch (OperationCanceledException) { ArrayPool<byte>.Shared.Return(buf); break; }
                    }
                }
                catch (Exception ex) { readError = ex; }
                finally { queue.CompleteAdding(); }
            }) { IsBackground = true, Name = "copy-read" };
            reader.Start();
            try
            {
                foreach (var (buf, n) in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        _gate.Wait();
                        dfs.Write(buf, 0, n); Interlocked.Add(ref _copied, n); local += n;
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf); }
                }
            }
            catch { cts.Cancel(); foreach (var (b, _) in queue.GetConsumingEnumerable()) ArrayPool<byte>.Shared.Return(b); throw; }
            finally { added = local; reader.Join(); }
            if (readError != null) throw new IOException("read error: " + readError.Message, readError);
        }
        dfs.Flush(true);
        dfs.Dispose();
        File.SetCreationTimeUtc(target, f.CreationTimeUtc);
        File.SetLastWriteTimeUtc(target, f.LastWriteTimeUtc);
        try { File.SetAttributes(target, f.Attributes); } catch { }
        if (local != f.Length) throw new IOException($"copied {local} bytes but the source has {f.Length}");
        if (sha != null) return Convert.ToHexString(sha.GetHashAndReset());
        if (crc32 != null) return Convert.ToHexString(crc32.GetCurrentHash());
        return null;
    }
}
