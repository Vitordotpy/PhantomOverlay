using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PhantomOverlay;

public sealed record DiskBenchResult(string Drive, long FileMb, double SeqReadMBs, double SeqWriteMBs,
                                     double ReadIopsQ1, double WriteIopsQ1, double ReadLatencyUs, double WriteLatencyUs,
                                     double ReadIopsQ8, bool DirectIo = true)
{
    /// <summary>Nota só para a barra do histórico: sequencial pesa em cópia/carregamento, 4K em abrir programas e sistema.</summary>
    public double Score => (SeqReadMBs + SeqWriteMBs) / 2 + (ReadIopsQ1 + WriteIopsQ1) / 200.0 + ReadIopsQ8 / 2000.0;
}

/// <summary>
/// Benchmark de armazenamento no estilo CrystalDiskMark: leitura e escrita sequenciais (blocos de 1 MB) e acesso
/// aleatório de 4 KB (1 e 8 requisições em paralelo). Usa E/S sem cache (Windows: FILE_FLAG_NO_BUFFERING + WRITE_THROUGH;
/// Linux: O_DIRECT + O_SYNC) para medir o disco e não o cache do sistema. O arquivo de teste é criado numa pasta própria
/// da unidade (no Linux, numa pasta gravável pelo usuário no mesmo disco) e apagado no final.
/// </summary>
public static class DiskBench
{
    private const int FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const int Block = 1 << 20;     // 1 MB (sequencial)
    private const int Small = 4096;        // 4 KB (aleatório)
    private const double RandomSeconds = 4;

    /// <summary>Unidades que podem ser testadas (fixas e removíveis, prontas e com pelo menos 1,5 GB livres).</summary>
    public static List<(string Root, string Text)> Drives()
    {
        if (OperatingSystem.IsLinux()) return LinuxDrives();
        var list = new List<(string, string)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                if (d.TotalFreeSpace < 1536L << 20) continue;
                string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : $" {d.VolumeLabel}";
                list.Add((d.Name, $"{d.Name.TrimEnd('\\')}{label}"));
            }
            catch { }
        }
        return list;
    }

    public static unsafe DiskBenchResult Run(string driveRoot, long fileMb, Action<string, double> progress, CancellationToken ct)
    {
        long fileBytes = fileMb << 20;
        var di = new DriveInfo(driveRoot);
        long free = OperatingSystem.IsWindows() ? di.TotalFreeSpace : di.AvailableFreeSpace; // Linux: sem a reserva do root
        if (free < fileBytes + (512L << 20))
            throw new IOException(L.F("Pouco espaço livre em {0} (precisa de {1} MB).", driveRoot, fileMb + 512));

        // Linux: a raiz da montagem (/, /home...) costuma ser só do root; usa uma pasta do usuário no mesmo disco.
        string baseDir = driveRoot;
        if (OperatingSystem.IsLinux())
            baseDir = LinuxFs.WritableFolderOn(driveRoot)
                      ?? throw new IOException(L.F("Sem permissão para criar o arquivo de teste em {0}. Escolha outra unidade.", driveRoot));
        string dir = Path.Combine(baseDir, "PhantomOverlayBench");
        string path = Path.Combine(dir, "bench.tmp");
        Directory.CreateDirectory(dir);
        bool direct = true;

        void* seqMem = NativeMemory.AlignedAlloc((nuint)Block, 4096);
        try
        {
            var seq = new Span<byte>(seqMem, Block);
            new Random(42).NextBytes(seq); // dados incompressíveis (não deixam o controlador "trapacear")

            using var h = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                                          FileOptions.WriteThrough | (FileOptions)FILE_FLAG_NO_BUFFERING, fileBytes);
            if (OperatingSystem.IsLinux())
            {
                // O .NET ignora o NO_BUFFERING no Linux: liga o O_DIRECT à parte e confere com uma escrita de verdade
                // (alguns sistemas de arquivos aceitam a flag e recusam a E/S).
                direct = LinuxFs.SetDirect(h, true);
                if (direct)
                {
                    try { RandomAccess.Write(h, seq, 0); }
                    catch (IOException) { LinuxFs.SetDirect(h, false); direct = false; }
                }
            }

            // ---------- Sequencial: escrita ----------
            var sw = Stopwatch.StartNew();
            for (long off = 0; off < fileBytes; off += Block)
            {
                ct.ThrowIfCancellationRequested();
                RandomAccess.Write(h, seq, off);
                progress(L.T("Escrita sequencial (1 MB)"), 0.00 + 0.25 * off / fileBytes);
            }
            double seqWrite = fileMb / sw.Elapsed.TotalSeconds;
            if (!direct) LinuxFs.DropCache(h); // sem O_DIRECT: a leitura viria do cache

            // ---------- Sequencial: leitura ----------
            sw.Restart();
            for (long off = 0; off < fileBytes; off += Block)
            {
                ct.ThrowIfCancellationRequested();
                RandomAccess.Read(h, seq, off);
                progress(L.T("Leitura sequencial (1 MB)"), 0.25 + 0.25 * off / fileBytes);
            }
            double seqRead = fileMb / sw.Elapsed.TotalSeconds;

            long slots = fileBytes / Small;

            // ---------- 4 KB aleatório, 1 requisição por vez: leitura ----------
            var small = new Span<byte>(seqMem, Small);
            if (!direct) LinuxFs.DropCache(h);
            double readIops = RandomLoop(h, small, slots, write: false, progress, L.T("Leitura 4 KB aleatória (1 por vez)"), 0.50, 0.15, ct, out double readLat);

            // ---------- 4 KB aleatório, 1 requisição por vez: escrita ----------
            double writeIops = RandomLoop(h, small, slots, write: true, progress, L.T("Escrita 4 KB aleatória (1 por vez)"), 0.65, 0.15, ct, out double writeLat);

            // ---------- 4 KB aleatório, 8 requisições em paralelo: leitura ----------
            progress(L.T("Leitura 4 KB aleatória (8 em paralelo)"), 0.80);
            if (!direct) LinuxFs.DropCache(h);
            double q8 = ParallelRead(h, slots, 8, ct, progress);

            progress(L.T("Concluído"), 1.0);
            return new DiskBenchResult(driveRoot.TrimEnd('\\'), fileMb, seqRead, seqWrite, readIops, writeIops, readLat, writeLat, q8, direct);
        }
        finally
        {
            NativeMemory.AlignedFree(seqMem);
            try { File.Delete(path); } catch { }
            try { Directory.Delete(dir); } catch { }
        }
    }

    /// <summary>
    /// Linux: discos montados de /dev (um por dispositivo; / e /home no mesmo btrfs contam uma vez), graváveis,
    /// com pelo menos 1,5 GB livres e onde o usuário consegue criar o arquivo de teste.
    /// </summary>
    private static List<(string Root, string Text)> LinuxDrives()
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in LinuxFs.Mounts())
        {
            try
            {
                if (!m.Device.StartsWith("/dev/", StringComparison.Ordinal) || m.ReadOnly) continue;
                if (m.Path.StartsWith("/boot", StringComparison.Ordinal) || m.Path.StartsWith("/snap", StringComparison.Ordinal)) continue;
                if (seen.Contains(m.Device) || !Directory.Exists(m.Path)) continue;
                var d = new DriveInfo(m.Path);
                if (d.AvailableFreeSpace < 1536L << 20 || LinuxFs.WritableFolderOn(m.Path) == null) continue;
                seen.Add(m.Device);
                list.Add((m.Path, m.Path));
            }
            catch { }
        }
        return list;
    }

    private static double RandomLoop(Microsoft.Win32.SafeHandles.SafeFileHandle h, Span<byte> buf, long slots, bool write,
                                     Action<string, double> progress, string phase, double start, double span,
                                     CancellationToken ct, out double latencyUs)
    {
        var rng = new Random(write ? 7 : 3);
        long ops = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < RandomSeconds)
        {
            // checa o cancelamento a cada 64 operações (barato) e atualiza a barra
            for (int i = 0; i < 64; i++)
            {
                long off = rng.NextInt64(slots) * Small;
                if (write) RandomAccess.Write(h, buf, off); else RandomAccess.Read(h, buf, off);
                ops++;
            }
            ct.ThrowIfCancellationRequested();
            progress(phase, start + span * Math.Min(1, sw.Elapsed.TotalSeconds / RandomSeconds));
        }
        double secs = sw.Elapsed.TotalSeconds;
        latencyUs = secs / ops * 1e6;
        return ops / secs;
    }

    private static unsafe double ParallelRead(Microsoft.Win32.SafeHandles.SafeFileHandle h, long slots, int threads,
                                              CancellationToken ct, Action<string, double> progress)
    {
        long total = 0;
        var sw = Stopwatch.StartNew();
        var tasks = new Task[threads];
        for (int t = 0; t < threads; t++)
        {
            int seed = 100 + t;
            tasks[t] = Task.Factory.StartNew(() =>
            {
                void* mem = NativeMemory.AlignedAlloc((nuint)Small, 4096);
                try
                {
                    var buf = new Span<byte>(mem, Small);
                    var rng = new Random(seed);
                    long local = 0;
                    while (sw.Elapsed.TotalSeconds < RandomSeconds && !ct.IsCancellationRequested)
                    {
                        for (int i = 0; i < 32; i++)
                        {
                            RandomAccess.Read(h, buf, rng.NextInt64(slots) * Small);
                            local++;
                        }
                    }
                    Interlocked.Add(ref total, local);
                }
                finally { NativeMemory.AlignedFree(mem); }
            }, TaskCreationOptions.LongRunning);
        }
        while (!Task.WaitAll(tasks, 150))
            progress(L.T("Leitura 4 KB aleatória (8 em paralelo)"), 0.80 + 0.19 * Math.Min(1, sw.Elapsed.TotalSeconds / RandomSeconds));
        ct.ThrowIfCancellationRequested();
        return total / sw.Elapsed.TotalSeconds;
    }
}
