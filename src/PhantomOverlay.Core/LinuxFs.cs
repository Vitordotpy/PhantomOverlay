using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhantomOverlay;

/// <summary>
/// Sistema de arquivos no Linux para os benchmarks de disco: ponto de montagem e tipo de uma pasta (/proc/mounts),
/// pasta gravável pelo usuário no mesmo disco e E/S sem cache. O .NET não liga o O_DIRECT para FILE_FLAG_NO_BUFFERING
/// no Linux, então ele é ligado à parte com fcntl; quando o sistema de arquivos recusa (tmpfs antigo, alguns FUSE),
/// o teste segue com cache e as páginas do arquivo são descartadas com posix_fadvise antes de cada leitura.
/// </summary>
internal static class LinuxFs
{
    private const int F_GETFL = 3, F_SETFL = 4, W_OK = 2, POSIX_FADV_DONTNEED = 4;

    private static int ODirect => RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x10000 : 0x4000;

    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int cmd, int arg);
    [DllImport("libc", SetLastError = true)] private static extern int posix_fadvise(int fd, long offset, long len, int advice);
    [DllImport("libc", SetLastError = true)] private static extern int access(string path, int mode);

    public sealed record Mount(string Device, string Path, string Type, bool ReadOnly);

    /// <summary>Montagens atuais (linhas de /proc/mounts), na ordem do arquivo.</summary>
    public static List<Mount> Mounts()
    {
        var list = new List<Mount>();
        try
        {
            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var p = line.Split(' ');
                if (p.Length < 4) continue;
                list.Add(new Mount(p[0], p[1].Replace("\\040", " "), p[2], p[3].Split(',').Contains("ro")));
            }
        }
        catch { }
        return list;
    }

    /// <summary>Montagem que contém a pasta (a de caminho mais longo que é prefixo dela).</summary>
    public static Mount? MountOf(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return null; }
        Mount? best = null;
        foreach (var m in Mounts())
            if ((full == m.Path || m.Path == "/" || full.StartsWith(m.Path.TrimEnd('/') + "/", StringComparison.Ordinal))
                && (best == null || m.Path.Length >= best.Path.Length))
                best = m;
        return best;
    }

    /// <summary>tmpfs/ramfs: a "unidade" é a própria RAM, não serve para medir disco.</summary>
    public static bool IsRamFs(Mount? m) => m?.Type is "tmpfs" or "ramfs";

    /// <summary>O usuário atual pode criar arquivos nesta pasta (access W_OK, sem criar nada).</summary>
    public static bool CanWrite(string dir)
    {
        try { return Directory.Exists(dir) && access(dir, W_OK) == 0; } catch { return false; }
    }

    /// <summary>Pasta de cache do usuário ($XDG_CACHE_HOME ou ~/.cache).</summary>
    public static string CacheHome()
    {
        string? x = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (!string.IsNullOrWhiteSpace(x) && System.IO.Path.IsPathRooted(x)) return x;
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
    }

    /// <summary>
    /// Onde criar a pasta de teste no disco montado em mountPath: a própria raiz da montagem, se o usuário puder gravar nela;
    /// senão uma pasta do usuário no mesmo dispositivo (~/.cache, ~, /var/tmp, /tmp). Null se não houver nenhuma.
    /// </summary>
    public static string? WritableFolderOn(string mountPath)
    {
        var mounts = Mounts();
        var target = mounts.LastOrDefault(m => m.Path == mountPath);
        if (target == null) return CanWrite(mountPath) ? mountPath : null;
        if (CanWrite(mountPath)) return mountPath;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var c in new[] { CacheHome(), home, "/var/tmp", "/tmp" })
        {
            if (string.IsNullOrEmpty(c) || !CanWrite(c)) continue;
            // Mesmo dispositivo: subvolumes do btrfs (/ e /home) são o mesmo disco.
            if (MountOf(c) is { } m && m.Device == target.Device && !IsRamFs(m)) return c;
        }
        return null;
    }

    /// <summary>Liga ou desliga o O_DIRECT no descritor. Devolve false se o sistema de arquivos recusar.</summary>
    public static bool SetDirect(SafeFileHandle h, bool on)
    {
        try
        {
            int fd = (int)h.DangerousGetHandle();
            int flags = fcntl(fd, F_GETFL, 0);
            if (flags < 0) return false;
            int want = on ? flags | ODirect : flags & ~ODirect;
            if (want != flags && fcntl(fd, F_SETFL, want) != 0) return false;
            int now = fcntl(fd, F_GETFL, 0);
            return now >= 0 && ((now & ODirect) != 0) == on;
        }
        catch { return false; }
    }

    /// <summary>Descarta do cache as páginas do arquivo (POSIX_FADV_DONTNEED), para a próxima leitura ir ao disco.</summary>
    public static void DropCache(SafeFileHandle h)
    {
        try { posix_fadvise((int)h.DangerousGetHandle(), 0, 0, POSIX_FADV_DONTNEED); } catch { }
    }
}
