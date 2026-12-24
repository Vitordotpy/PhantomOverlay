using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// Quanto do processador o papel de parede gasta: soma o tempo das threads dele (nomes "Wallpaper-...") e das threads de
/// decodificação do FFmpeg (nomes "av:..."), sem contar o resto do app. Linux: /proc/self/task; Windows: tempos e nomes
/// (descrição) de cada thread do processo.
/// </summary>
internal static unsafe class WallpaperCpu
{
    private static double _lastCpu = -1;
    private static long _lastAt;

    /// <summary>Uso desde a última chamada: (% de todos os núcleos, % de um núcleo). null na primeira chamada.</summary>
    public static (double Total, double OneCore)? Sample()
    {
        double cpu = OperatingSystem.IsWindows() ? WindowsSeconds() : OperatingSystem.IsLinux() ? LinuxSeconds() : 0;
        long now = Stopwatch.GetTimestamp();
        (double, double)? r = null;
        if (_lastCpu >= 0)
        {
            double wall = (now - _lastAt) / (double)Stopwatch.Frequency;
            if (wall > 0.05)
            {
                double core = Math.Max(0, cpu - _lastCpu) / wall * 100;
                r = (core / Environment.ProcessorCount, core);
            }
        }
        _lastCpu = cpu;
        _lastAt = now;
        return r;
    }

    public static void Reset() => _lastCpu = -1;

    private static bool Ours(string name) => name.StartsWith("Wallpaper", StringComparison.Ordinal) || name.StartsWith("av:", StringComparison.Ordinal);

    private static double LinuxSeconds()
    {
        double ticks = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
            {
                try
                {
                    if (!Ours(File.ReadAllText(Path.Combine(dir, "comm")).Trim())) continue;
                    string stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    // Depois do ")" do nome: campo 3 é o estado; utime e stime são os campos 14 e 15.
                    var f = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    ticks += double.Parse(f[11]) + double.Parse(f[12]);
                }
                catch { }
            }
        }
        catch { }
        return ticks / 100.0; // USER_HZ = 100 em todas as distribuições comuns
    }

    [DllImport("kernel32.dll")] private static extern nint OpenThread(uint access, int inherit, uint id);
    [DllImport("kernel32.dll")] private static extern int CloseHandle(nint h);
    [DllImport("kernel32.dll")] private static extern int GetThreadDescription(nint h, out nint desc);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint p);
    [DllImport("kernel32.dll")] private static extern int GetThreadTimes(nint h, out long create, out long exit, out long kernel, out long user);

    private static double WindowsSeconds()
    {
        double s = 0;
        try
        {
            using var p = Process.GetCurrentProcess();
            foreach (ProcessThread t in p.Threads)
            {
                nint h = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, 0, (uint)t.Id);
                if (h == 0) continue;
                try
                {
                    string name = "";
                    if (GetThreadDescription(h, out nint d) >= 0 && d != 0)
                    {
                        name = Marshal.PtrToStringUni(d) ?? "";
                        LocalFree(d);
                    }
                    if (!Ours(name)) continue;
                    if (GetThreadTimes(h, out _, out _, out long k, out long u) != 0) s += (k + u) / 1e7;
                }
                finally { CloseHandle(h); }
            }
        }
        catch { }
        return s;
    }
}
