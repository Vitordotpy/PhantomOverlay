using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhantomOverlay.DiskMark;

/// <summary>Resultado de uma execução completa.</summary>
public sealed class DmRun
{
    public DateTime At { get; init; } = DateTime.Now;
    public required DmOptions Options { get; init; }
    public required string ProfileName { get; init; }
    public List<DmResult> Results { get; } = new();
    /// <summary>E/S direta (sem cache do sistema) garantida.</summary>
    public bool DirectIo { get; set; } = true;
    public string? Note { get; set; }
    public bool Cancelled { get; set; }
}

/// <summary>
/// Benchmark de disco no estilo CrystalDiskMark, com fila real: cada thread abre o arquivo com E/S sem cache
/// (Windows: FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED | WRITE_THROUGH; Linux: O_DIRECT quando o sistema de
/// arquivos aceita) e mantém Q requisições assíncronas pendentes ao mesmo tempo. Buffers alinhados em 4 KiB.
/// Cada passada dura MeasureSeconds; fica a melhor passada (como o CrystalDiskMark). O arquivo temporário é sempre
/// apagado: DeleteOnClose + exclusão no fim + limpeza de sobras na próxima abertura (se o app cair no meio).
/// </summary>
public static class DiskMarkRunner
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int Align = 4096;
    private const int PrepBlock = 1 << 20;

    public static readonly long[] Sizes =
    {
        16L << 20, 32L << 20, 64L << 20, 128L << 20, 256L << 20, 512L << 20,
        1L << 30, 2L << 30, 4L << 30, 8L << 30, 16L << 30, 32L << 30, 64L << 30,
    };

    public static string SizeText(long b) => b >= 1L << 30 ? $"{b >> 30} GiB" : $"{b >> 20} MiB";

    private static string PendingFile => Path.Combine(AppSettings.Folder, "diskmark-pending.txt");

    // ======================= Sobras de execuções interrompidas =======================

    /// <summary>Apaga arquivos de teste que ficaram para trás (app fechado à força no meio do teste). Chame na abertura.</summary>
    public static int CleanupLeftovers()
    {
        int removed = 0;
        try
        {
            if (!File.Exists(PendingFile)) return 0;
            var keep = new List<string>();
            foreach (var line in File.ReadAllLines(PendingFile))
            {
                var parts = line.Split('|', 2);
                if (parts.Length != 2) continue;
                // Pertence a outro processo ainda vivo (outra instância testando agora)? Deixa.
                if (int.TryParse(parts[0], out int pid) && pid != Environment.ProcessId && ProcessAlive(pid)) { keep.Add(line); continue; }
                try
                {
                    if (File.Exists(parts[1])) { File.Delete(parts[1]); removed++; }
                    string? d = Path.GetDirectoryName(parts[1]);
                    if (d != null && Path.GetFileName(d) == TempDirName && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
                        Directory.Delete(d);
                }
                catch { keep.Add(line); }
            }
            if (keep.Count == 0) File.Delete(PendingFile); else File.WriteAllLines(PendingFile, keep);
        }
        catch { }
        return removed;
    }

    private static bool ProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    private static void Register(string path)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.AppendAllLines(PendingFile, new[] { $"{Environment.ProcessId}|{path}" });
        }
        catch { }
    }

    private static void Unregister(string path)
    {
        try
        {
            if (!File.Exists(PendingFile)) return;
            var rest = File.ReadAllLines(PendingFile).Where(l => !l.EndsWith("|" + path, StringComparison.OrdinalIgnoreCase)).ToList();
            if (rest.Count == 0) File.Delete(PendingFile); else File.WriteAllLines(PendingFile, rest);
        }
        catch { }
    }

    // ======================= Avisos antes de testar =======================

    /// <summary>Avisos (bateria, disco quase cheio, tamanho maior que o espaço livre). Blocking = impede o teste.</summary>
    public static List<(string Text, bool Blocking)> Check(string folder, long sizeBytes)
    {
        var list = new List<(string, bool)>();
        if (OnBattery()) list.Add((L.T("O notebook está na bateria: o sistema pode reduzir o desempenho do disco. Ligue na tomada para um resultado confiável."), false));
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                list.Add((L.T("A pasta de destino não existe."), true));
                return list;
            }
            var di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder)) ?? folder);
            if (OperatingSystem.IsLinux()) di = new DriveInfo(MountOf(folder));
            long free = di.AvailableFreeSpace, total = di.TotalSize;
            if (sizeBytes + (64L << 20) > free)
                list.Add((L.F("O tamanho do teste ({0}) é maior que o espaço livre ({1}). Escolha um tamanho menor.", SizeText(sizeBytes), FormatGb(free)), true));
            else if (total > 0 && (free < total * 0.10 || free - sizeBytes < (2L << 30)))
                list.Add((L.F("A unidade está quase cheia ({0} livres): SSDs ficam mais lentos com pouco espaço e o resultado pode sair abaixo do normal.", FormatGb(free)), false));
            if (di.DriveType == DriveType.Network) list.Add((L.T("A pasta fica numa unidade de rede: o resultado mede a rede, não o disco."), false));
        }
        catch (Exception ex) { list.Add((L.F("Não foi possível conferir o espaço livre: {0}", ex.Message), false)); }
        return list;
    }

    private static string FormatGb(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.#} GiB" : $"{b >> 20} MiB";

    private static string MountOf(string folder)
    {
        string full = Path.GetFullPath(folder);
        string best = "/";
        try
        {
            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var p = line.Split(' ');
                if (p.Length < 2) continue;
                string m = p[1].Replace("\\040", " ");
                if ((full == m || full.StartsWith(m.TrimEnd('/') + "/")) && m.Length > best.Length) best = m;
            }
        }
        catch { }
        return best;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    public static bool OnBattery()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return GetSystemPowerStatus(out var s) && s.ACLineStatus == 0 && (s.BatteryFlag & 128) == 0;
            if (OperatingSystem.IsLinux() && Directory.Exists("/sys/class/power_supply"))
                foreach (var d in Directory.GetDirectories("/sys/class/power_supply"))
                {
                    string type = TryRead(Path.Combine(d, "type"));
                    if (type == "Mains" && TryRead(Path.Combine(d, "online")) == "1") return false;
                    if (type == "Battery" && TryRead(Path.Combine(d, "status")) == "Discharging") return true;
                }
        }
        catch { }
        return false;
    }

    private static string TryRead(string p) { try { return File.ReadAllText(p).Trim(); } catch { return ""; } }

    // ======================= Execução =======================

    public static async Task<DmRun> RunAsync(DmOptions opt, DmProfile profile, IReadOnlyList<DmTest> tests,
                                             IProgress<DmProgress>? progress, Action<DmResult>? onResult, CancellationToken ct)
    {
        var run = new DmRun { Options = opt, ProfileName = profile.Name };
        long size = Math.Max(16L << 20, opt.SizeBytes / PrepBlock * PrepBlock);
        var blocking = Check(opt.Folder, size).Where(w => w.Blocking).ToList();
        if (blocking.Count > 0) throw new IOException(blocking[0].Text);

        // Na raiz da unidade (C:\, /) usuários comuns não podem criar arquivos: usa uma pasta própria, apagada no final.
        string dir = opt.Folder;
        bool ownDir = false;
        if (Path.GetPathRoot(Path.GetFullPath(dir)) is string root && Path.GetFullPath(dir).TrimEnd('\\', '/') == root.TrimEnd('\\', '/'))
        {
            dir = Path.Combine(dir, TempDirName);
            ownDir = !Directory.Exists(dir);
            Directory.CreateDirectory(dir);
        }
        string path = Path.Combine(dir, $"PhantomOverlay-DiskMark-{Environment.ProcessId}.tmp");
        Register(path);

        int minWorkers = 0, minIo = 0;
        bool poolChanged = false;
        if (!OperatingSystem.IsWindows())
        {
            // Sem E/S assíncrona do kernel: a fila é emulada com chamadas simultâneas, uma por thread do pool.
            ThreadPool.GetMinThreads(out minWorkers, out minIo);
            int need = tests.Max(t => t.Queue * t.Threads) + 8;
            if (need > minWorkers) { ThreadPool.SetMinThreads(need, minIo); poolChanged = true; }
        }

        SafeFileHandle? keeper = null;
        try
        {
            // 1) Arquivo de teste (DeleteOnClose: some mesmo se o processo morrer com o handle aberto)
            var keepOpts = FileOptions.WriteThrough | NoBuffering | FileOptions.DeleteOnClose;
            try
            {
                keeper = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, keepOpts, size);
            }
            catch (IOException) when (!OperatingSystem.IsWindows())
            {
                // Sistema de arquivos sem O_DIRECT (tmpfs, alguns FUSE): segue com cache e avisa
                keeper = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
                                         FileOptions.WriteThrough | FileOptions.DeleteOnClose, size);
                run.DirectIo = false;
            }
            // Linux: o .NET não traduz FILE_FLAG_NO_BUFFERING para O_DIRECT; liga à parte (e confere).
            if (OperatingSystem.IsLinux() && run.DirectIo && !(LinuxFs.SetDirect(keeper, true) && LinuxDirect(keeper))) run.DirectIo = false;

            using (var prep = new AlignedBuffer(PrepBlock))
            {
                Fill(prep.GetSpan(), opt.ZeroFill, 1);
                for (long off = 0; off < size; off += PrepBlock)
                {
                    ct.ThrowIfCancellationRequested();
                    await RandomAccess.WriteAsync(keeper, prep.Memory, off, ct);
                    progress?.Report(new DmProgress(L.T("Preparando o arquivo de teste"), 0.03 * off / size));
                }
            }
            RandomAccess.FlushToDisk(keeper);
            if (!run.DirectIo) DropCache(keeper);

            // 2) Testes: todas as leituras e depois todas as escritas (a escrita enche o cache SLC e atrapalharia a leitura)
            var order = new List<(int Index, bool Write)>();
            if (opt.Read) order.AddRange(tests.Select((_, k) => (k, false)));
            if (opt.Write) order.AddRange(tests.Select((_, k) => (k, true)));
            var results = tests.Select(t => new DmResult { Test = t }).ToList();
            run.Results.AddRange(results);
            int passes = Math.Clamp(opt.Passes, 1, 9);
            double totalUnits = order.Count * passes;
            int unit = 0;

            for (int i = 0; i < order.Count; i++)
            {
                var (index, write) = order[i];
                var test = tests[index];
                var res = results[index];
                if (i > 0 && opt.IntervalSeconds > 0)
                {
                    progress?.Report(new DmProgress(L.F("Intervalo ({0:0} s)", opt.IntervalSeconds), 0.03 + 0.97 * unit / totalUnits));
                    await Task.Delay(TimeSpan.FromSeconds(opt.IntervalSeconds), ct);
                }
                DmMeasure? best = null;
                for (int p = 1; p <= passes; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    string phase = L.F(write ? "{0} · escrita · passada {1}/{2}" : "{0} · leitura · passada {1}/{2}", test.Full, p, passes);
                    int u = unit;
                    var m = await Measure(path, test, write, size, opt.MeasureSeconds, opt.ZeroFill, run.DirectIo,
                                          f => progress?.Report(new DmProgress(phase, 0.03 + 0.97 * (u + f) / totalUnits, test, write, p)), ct);
                    unit++;
                    if (best == null || m.BytesPerSec > best.BytesPerSec) best = m;
                    if (write) res.Write = best; else res.Read = best;
                    onResult?.Invoke(res);
                    if (!run.DirectIo) DropCache(keeper);
                }
            }
            progress?.Report(new DmProgress(L.T("Concluído"), 1));
            if (!run.DirectIo)
                run.Note = L.T("O sistema de arquivos não aceitou E/S direta (O_DIRECT): o cache do sistema pode inflar a leitura. Para um resultado limpo, rode como root após \"sync; echo 3 > /proc/sys/vm/drop_caches\" ou teste em ext4/xfs.");
            if (!OperatingSystem.IsWindows() && run.Note == null)
                run.Note = L.T("Linux: fila emulada com requisições simultâneas (O_DIRECT ativo).");
            return run;
        }
        catch (OperationCanceledException)
        {
            run.Cancelled = true;
            return run;
        }
        finally
        {
            keeper?.Dispose();
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            if (!File.Exists(path)) Unregister(path);
            if (ownDir) try { Directory.Delete(dir); } catch { }
            if (poolChanged) ThreadPool.SetMinThreads(minWorkers, minIo);
        }
    }

    public const string TempDirName = "PhantomOverlayDiskMark";

    private static void Fill(Span<byte> s, bool zero, int seed)
    {
        if (zero) s.Clear(); else new Random(seed).NextBytes(s);
    }

    /// <summary>Uma passada: Threads handles, cada um com Queue requisições pendentes, por "seconds" segundos.</summary>
    private static async Task<DmMeasure> Measure(string path, DmTest t, bool write, long size, double seconds, bool zero, bool direct,
                                                 Action<double> progress, CancellationToken ct)
    {
        var opts = FileOptions.Asynchronous | FileOptions.WriteThrough | (direct ? NoBuffering : 0);
        var handles = new SafeFileHandle[t.Threads];
        var buffers = new AlignedBuffer[t.Threads * t.Queue];
        try
        {
            for (int i = 0; i < handles.Length; i++)
            {
                handles[i] = File.OpenHandle(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read,
                                             FileShare.ReadWrite | FileShare.Delete, opts);
                if (direct && OperatingSystem.IsLinux()) LinuxFs.SetDirect(handles[i], true); // idem: O_DIRECT à parte
            }
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new AlignedBuffer(t.BlockBytes);
                Fill(buffers[i].GetSpan(), zero, 1000 + i);
            }

            long blocks = size / t.BlockBytes;
            long seqNext = -1;
            long totalOps = 0, totalTicks = 0;
            long start = Stopwatch.GetTimestamp();
            long stopAt = start + (long)(seconds * Stopwatch.Frequency);

            async Task Worker(SafeFileHandle h, Memory<byte> mem, int seed)
            {
                var rng = new Random(seed);
                long ops = 0, ticks = 0;
                while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < stopAt)
                {
                    long off = t.Sequential
                        ? (Interlocked.Increment(ref seqNext) % blocks) * t.BlockBytes
                        : rng.NextInt64(blocks) * t.BlockBytes;
                    long t0 = Stopwatch.GetTimestamp();
                    if (write) await RandomAccess.WriteAsync(h, mem, off);
                    else await RandomAccess.ReadAsync(h, mem, off);
                    ticks += Stopwatch.GetTimestamp() - t0;
                    ops++;
                }
                Interlocked.Add(ref totalOps, ops);
                Interlocked.Add(ref totalTicks, ticks);
            }

            var workers = new List<Task>(buffers.Length);
            for (int th = 0; th < t.Threads; th++)
                for (int q = 0; q < t.Queue; q++)
                {
                    int bi = th * t.Queue + q;
                    var h = handles[th];
                    var mem = buffers[bi].Memory;
                    workers.Add(Task.Run(() => Worker(h, mem, 7919 * (bi + 1) + (write ? 1 : 0))));
                }

            var all = Task.WhenAll(workers);
            while (await Task.WhenAny(all, Task.Delay(120)) != all)
                progress(Math.Min(1, (Stopwatch.GetTimestamp() - start) / (seconds * Stopwatch.Frequency)));
            await all;
            ct.ThrowIfCancellationRequested();

            double elapsed = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            double iops = totalOps / elapsed;
            double latUs = totalOps > 0 ? totalTicks * 1e6 / Stopwatch.Frequency / totalOps : 0;
            return new DmMeasure(iops * t.BlockBytes, iops, latUs);
        }
        finally
        {
            foreach (var h in handles) h?.Dispose();
            foreach (var b in buffers) ((IDisposable?)b)?.Dispose();
        }
    }

    // ======================= Linux: O_DIRECT e cache =======================

    /// <summary>Confere em /proc/self/fdinfo se o descritor ficou com O_DIRECT.</summary>
    private static bool LinuxDirect(SafeFileHandle h)
    {
        try
        {
            int fd = (int)h.DangerousGetHandle();
            foreach (var line in File.ReadLines($"/proc/self/fdinfo/{fd}"))
                if (line.StartsWith("flags:"))
                {
                    long flags = Convert.ToInt64(line[6..].Trim(), 8);
                    long oDirect = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x10000 : 0x4000;
                    return (flags & oDirect) != 0;
                }
        }
        catch { }
        return false;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_fadvise(int fd, long offset, long len, int advice);

    /// <summary>Linux sem O_DIRECT: pede ao kernel para descartar as páginas do arquivo em cache (POSIX_FADV_DONTNEED).</summary>
    private static void DropCache(SafeFileHandle h)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { posix_fadvise((int)h.DangerousGetHandle(), 0, 0, 4); } catch { }
    }

    /// <summary>Memória nativa alinhada em 4 KiB (exigência da E/S sem cache), exposta como Memory&lt;byte&gt;.</summary>
    private sealed unsafe class AlignedBuffer : MemoryManager<byte>
    {
        private byte* _p;
        private readonly int _len;

        public AlignedBuffer(int len)
        {
            _len = len;
            _p = (byte*)NativeMemory.AlignedAlloc((nuint)len, Align);
        }

        public override Span<byte> GetSpan() => new(_p, _len);
        public override MemoryHandle Pin(int elementIndex = 0) => new(_p + elementIndex);
        public override void Unpin() { }

        protected override void Dispose(bool disposing)
        {
            if (_p != null) { NativeMemory.AlignedFree(_p); _p = null; }
        }
    }
}
