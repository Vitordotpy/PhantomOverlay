using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PhantomOverlay;

/// <summary>
/// Uso dos discos físicos, como no Gerenciador de Tarefas: tempo ativo (%) e leitura/escrita (bytes/s), de um disco
/// escolhido ou de todos (tempo ativo do mais ocupado, leitura/escrita somadas). Não precisa de administrador.
/// Disco = chave estável: letras das partições no Windows ("C:", "D: E:"; "#2" se não tiver letra), nome do dispositivo no Linux.
/// Windows: contadores de desempenho PhysicalDisk (PDH). Linux: /proc/diskstats.
/// Leituras chamadas várias vezes no mesmo segundo (overlay e barra de tarefas) reaproveitam a última amostra.
/// </summary>
public static class DiskActivity
{
    /// <summary>Disk = disco da leitura: o escolhido, ou (todos) o mais ocupado agora.</summary>
    public readonly record struct Sample(double? ActivePct, double? ReadBps, double? WriteBps, string? Disk);

    private readonly record struct DiskValues(double? Active, double? Read, double? Write);

    private static readonly object _lock = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static long _lastMs = -10_000;
    private static Dictionary<string, DiskValues> _disks = new();
    private static List<string> _names = new();
    private static bool _failed;

    /// <summary>
    /// Leitura de um disco (chave de <see cref="Disks"/>) ou, com null, de todos. Amostra nova a cada ~0,8 s;
    /// a primeira chamada só prepara a leitura e devolve vazio. Disco escolhido que sumiu: valores vazios.
    /// </summary>
    public static Sample Read(string? disk = null)
    {
        lock (_lock)
        {
            Refresh();
            if (!string.IsNullOrEmpty(disk))
                return _disks.TryGetValue(disk, out var d) ? new Sample(d.Active, d.Read, d.Write, disk) : new Sample(null, null, null, disk);

            double? active = null, rd = null, wr = null;
            string? busiest = null;
            foreach (var (name, d) in _disks)
            {
                if (d.Active is double a && (active == null || a > active)) { active = a; busiest = name; }
                if (d.Read is double r) rd = (rd ?? 0) + r;
                if (d.Write is double w) wr = (wr ?? 0) + w;
            }
            return new Sample(active, rd, wr, busiest);
        }
    }

    /// <summary>Discos conhecidos, em ordem (para escolher na tela).</summary>
    public static IReadOnlyList<string> Disks()
    {
        lock (_lock)
        {
            Refresh();
            if (_names.Count == 0 && !_failed) { _lastMs = -10_000; Refresh(); } // a primeira amostra ainda não tem nomes
            return _names.ToList();
        }
    }

    /// <summary>Nome para mostrar: "C:", "D: E:", "Disco 2" (sem letra), "nvme0n1".</summary>
    public static string DisplayName(string disk) => disk.StartsWith('#') ? L.F("Disco {0}", disk[1..]) : disk;

    private static void Refresh()
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastMs < 800 || _failed) return;
        _lastMs = now;
        try
        {
            var (values, names) = OperatingSystem.IsWindows() ? Windows.Collect() : OperatingSystem.IsLinux() ? Linux.Collect(now) : (new(), new());
            _disks = values;
            if (names.Count > 0) _names = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { _failed = true; _disks = new(); }
    }

    /// <summary>Taxa para mostrar: "0,4 MB/s", "120 MB/s", "1,2 GB/s".</summary>
    public static string FormatRate(double? bps)
    {
        if (bps is not double b || double.IsNaN(b)) return "—";
        double mb = b / 1048576.0;
        if (mb >= 1000) return (mb / 1024).ToString("0.0", CultureInfo.CurrentCulture) + " GB/s";
        return mb.ToString(mb < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " MB/s";
    }

    // ---------------- Windows: PDH ----------------

    private static class Windows
    {
        private static IntPtr _query, _idle, _read, _write;
        private static bool _open;

        public static (Dictionary<string, DiskValues>, List<string>) Collect()
        {
            var values = new Dictionary<string, DiskValues>();
            if (!_open)
            {
                _open = true;
                if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) throw new InvalidOperationException("PdhOpenQuery");
                // Nomes em inglês: funcionam em qualquer idioma do Windows.
                if (PdhAddEnglishCounter(_query, @"\PhysicalDisk(*)\% Idle Time", IntPtr.Zero, out _idle) != 0 ||
                    PdhAddEnglishCounter(_query, @"\PhysicalDisk(*)\Disk Read Bytes/sec", IntPtr.Zero, out _read) != 0 ||
                    PdhAddEnglishCounter(_query, @"\PhysicalDisk(*)\Disk Write Bytes/sec", IntPtr.Zero, out _write) != 0)
                    throw new InvalidOperationException("PdhAddEnglishCounter");
                PdhCollectQueryData(_query); // as taxas precisam de duas amostras
                return (values, Values(_idle).Select(v => DiskName(v.Name)).ToList());
            }
            if (PdhCollectQueryData(_query) != 0) return (values, new());

            var names = new List<string>();
            foreach (var (name, v, ok) in Values(_idle))
            {
                string key = DiskName(name);
                names.Add(key);
                values[key] = new DiskValues(ok ? Math.Clamp(100 - v, 0, 100) : null, null, null);
            }
            foreach (var (name, v, ok) in Values(_read))
                if (ok && values.TryGetValue(DiskName(name), out var d)) values[DiskName(name)] = d with { Read = Math.Max(0, v) };
            foreach (var (name, v, ok) in Values(_write))
                if (ok && values.TryGetValue(DiskName(name), out var d)) values[DiskName(name)] = d with { Write = Math.Max(0, v) };
            return (values, names);
        }

        // "0 C: D:" → "C: D:"; "2" (disco sem letra) → "#2". O número é o índice do disco físico.
        private static string DiskName(string instance)
        {
            int sp = instance.IndexOf(' ');
            return sp > 0 && sp + 1 < instance.Length ? instance[(sp + 1)..] : "#" + instance.Trim();
        }

        /// <summary>Valores por disco, sem o "_Total". Ok = leitura válida (a primeira amostra das taxas não é).</summary>
        private static List<(string Name, double Value, bool Ok)> Values(IntPtr counter)
        {
            var list = new List<(string, double, bool)>();
            uint size = 0;
            int r = PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out uint count, IntPtr.Zero);
            if (r != PDH_MORE_DATA || size == 0) return list;
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf) != 0) return list;
                // PDH_FMT_COUNTERVALUE_ITEM_W: ponteiro do nome, depois { uint CStatus; double Value } alinhado em 8.
                int item = IntPtr.Size + 16, statusAt = IntPtr.Size, valueAt = IntPtr.Size + 8;
                for (int i = 0; i < count; i++)
                {
                    var p = buf + i * item;
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p)) ?? "";
                    uint status = (uint)Marshal.ReadInt32(p + statusAt);
                    double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p + valueAt));
                    if (name == "_Total" || name.Length == 0) continue;
                    list.Add((name, v, status <= 1 && !double.IsNaN(v))); // 0 = válido, 1 = dado novo
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return list;
        }

        private const uint PDH_FMT_DOUBLE = 0x00000200, PDH_FMT_NOCAP100 = 0x00008000;
        private const int PDH_MORE_DATA = unchecked((int)0x800007D2);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
    }

    // ---------------- Linux: /proc/diskstats ----------------

    private static class Linux
    {
        private static Dictionary<string, (long Read, long Written, long IoMs)>? _prev;
        private static long _prevMs;

        public static (Dictionary<string, DiskValues>, List<string>) Collect(long nowMs)
        {
            var cur = new Dictionary<string, (long, long, long)>();
            foreach (var line in File.ReadLines("/proc/diskstats"))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 13) continue;
                string dev = f[2];
                // Só discos inteiros (as partições não têm pasta própria em /sys/block); sem loop, ram, zram e LVM (dm-).
                if (dev.StartsWith("loop") || dev.StartsWith("ram") || dev.StartsWith("zram") || dev.StartsWith("dm-")) continue;
                if (!Directory.Exists("/sys/block/" + dev)) continue;
                cur[dev] = (long.Parse(f[5]) * 512, long.Parse(f[9]) * 512, long.Parse(f[12]));
            }
            var prev = _prev;
            double dt = (nowMs - _prevMs) / 1000.0;
            _prev = cur;
            _prevMs = nowMs;
            var values = new Dictionary<string, DiskValues>();
            if (prev == null || dt <= 0) return (values, cur.Keys.ToList());
            foreach (var (dev, c) in cur)
            {
                if (!prev.TryGetValue(dev, out var p)) continue;
                values[dev] = new DiskValues(Math.Clamp((c.Item3 - p.IoMs) / (dt * 10), 0, 100),
                                             Math.Max(0, (c.Item1 - p.Read) / dt), Math.Max(0, (c.Item2 - p.Written) / dt));
            }
            return (values, cur.Keys.ToList());
        }
    }
}
