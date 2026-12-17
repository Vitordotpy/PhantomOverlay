using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PhantomOverlay;

/// <summary>
/// Uso dos discos físicos, como no Gerenciador de Tarefas: tempo ativo do disco mais ocupado (%) e leitura/escrita
/// somadas de todos os discos (bytes/s). Não precisa de administrador.
/// Windows: contadores de desempenho PhysicalDisk (PDH). Linux: /proc/diskstats.
/// Leituras chamadas várias vezes no mesmo segundo (overlay e barra de tarefas) reaproveitam a última amostra.
/// </summary>
public static class DiskActivity
{
    public readonly record struct Sample(double? ActivePct, double? ReadBps, double? WriteBps, string? BusiestDisk);

    private static readonly object _lock = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static long _lastMs = -10_000;
    private static Sample _last;
    private static bool _failed;

    /// <summary>Última amostra (nova a cada ~0,8 s). A primeira chamada só prepara a leitura e devolve vazio.</summary>
    public static Sample Read()
    {
        lock (_lock)
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastMs < 800 || _failed) return _last;
            _lastMs = now;
            try
            {
                _last = OperatingSystem.IsWindows() ? Windows.Collect() : OperatingSystem.IsLinux() ? Linux.Collect(now) : default;
            }
            catch { _failed = true; _last = default; }
            return _last;
        }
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

        public static Sample Collect()
        {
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
                return default;
            }
            if (PdhCollectQueryData(_query) != 0) return default;

            double? active = null, rd = null, wr = null;
            string? busiest = null;
            foreach (var (name, v) in Values(_idle))
            {
                double a = Math.Clamp(100 - v, 0, 100);
                if (active == null || a > active) { active = a; busiest = DiskName(name); }
            }
            foreach (var (_, v) in Values(_read)) rd = (rd ?? 0) + Math.Max(0, v);
            foreach (var (_, v) in Values(_write)) wr = (wr ?? 0) + Math.Max(0, v);
            return new Sample(active, rd, wr, busiest);
        }

        // "0 C: D:" → "C: D:" (o número é o índice do disco físico).
        private static string DiskName(string instance)
        {
            int sp = instance.IndexOf(' ');
            return sp > 0 && sp + 1 < instance.Length ? instance[(sp + 1)..] : instance;
        }

        /// <summary>Valores por disco, sem o "_Total" e sem leituras inválidas.</summary>
        private static List<(string Name, double Value)> Values(IntPtr counter)
        {
            var list = new List<(string, double)>();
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
                    if (name == "_Total" || status > 1 || double.IsNaN(v)) continue; // 0 = válido, 1 = dado novo
                    list.Add((name, v));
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

        public static Sample Collect(long nowMs)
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
            if (prev == null || dt <= 0) return default;

            double? active = null, rd = null, wr = null;
            string? busiest = null;
            foreach (var (dev, c) in cur)
            {
                if (!prev.TryGetValue(dev, out var p)) continue;
                double a = Math.Clamp((c.Item3 - p.IoMs) / (dt * 10), 0, 100);
                if (active == null || a > active) { active = a; busiest = dev; }
                rd = (rd ?? 0) + Math.Max(0, (c.Item1 - p.Read) / dt);
                wr = (wr ?? 0) + Math.Max(0, (c.Item2 - p.Written) / dt);
            }
            return new Sample(active, rd, wr, busiest);
        }
    }
}
