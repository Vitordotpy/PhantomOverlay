using System.Runtime.InteropServices;

namespace PhantomOverlay.Space;

/// <summary>Unidade/ponto de montagem que pode ser escaneado.</summary>
public sealed record SpaceDrive(string Path, string Label, long Total, long Free)
{
    public string Title => string.IsNullOrWhiteSpace(Label) || Label == Path ? Path : $"{Path}  {Label}";
}

/// <summary>Unidades, pontos de montagem (Linux) e tamanho de cluster.</summary>
public static partial class SpaceDrives
{
    // Sistemas de arquivos virtuais/de memória que não fazem sentido escanear.
    private static readonly HashSet<string> PseudoFs = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc", "sysfs", "devtmpfs", "devpts", "tmpfs", "securityfs", "cgroup", "cgroup2", "pstore", "bpf", "debugfs",
        "tracefs", "configfs", "fusectl", "mqueue", "hugetlbfs", "autofs", "binfmt_misc", "efivarfs", "rpc_pipefs",
        "nsfs", "squashfs", "overlay", "ramfs", "selinuxfs", "fuse.gvfsd-fuse", "fuse.portal", "nfsd",
    };
    private static readonly string[] PseudoPrefixes = { "/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/snapd", "/var/lib/docker" };

    /// <summary>
    /// Linux/macOS: pontos de montagem reais (fixos, removíveis, rede), sem /proc, /sys, /run, /dev nem loops do snap.
    /// No Windows a tela usa DeviceWatcher.Drives (letras).
    /// </summary>
    public static List<SpaceDrive> ListUnix()
    {
        var list = new List<SpaceDrive>();
        var sources = MountSources();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!IsRealUnixMount(d, sources)) continue;
                string p = d.RootDirectory.FullName;
                string label = "";
                try { label = d.VolumeLabel; } catch { }
                list.Add(new SpaceDrive(p, label == p ? "" : label, d.TotalSize, d.TotalFreeSpace));
            }
            catch { }
        }
        return list.OrderBy(d => d.Path == "/" ? "" : d.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Linux/macOS: true se a montagem é uma unidade de verdade (fixa, removível ou de rede, com tamanho), e não
    /// /proc, /sys, /run, /dev, tmpfs, loops do snap e outros sistemas de arquivos virtuais. O .NET não conhece alguns
    /// sistemas de arquivos (ex.: ntfs3) e os dá como Unknown: esses valem quando vêm de um dispositivo de bloco (/dev/...).
    /// sources = MountSources() já lido (para não reler o /proc/self/mounts a cada unidade).
    /// </summary>
    public static bool IsRealUnixMount(DriveInfo d, IReadOnlyDictionary<string, string>? sources = null)
    {
        try
        {
            string p = d.RootDirectory.FullName;
            if (IsPseudoPath(p)) return false;
            if (d.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
            {
                if (d.DriveType != DriveType.Unknown) return false;
                if (!(sources ?? MountSources()).TryGetValue(p, out var src) || !src.StartsWith("/dev/", StringComparison.Ordinal)) return false;
            }
            if (!d.IsReady || PseudoFs.Contains(d.DriveFormat)) return false;
            return d.TotalSize > 0;
        }
        catch { return false; }
    }

    private static bool IsPseudoPath(string p)
    {
        foreach (var pre in PseudoPrefixes)
            if (p == pre || p.StartsWith(pre + "/", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Todos os pontos de montagem (Linux), para não atravessar sistemas de arquivos na varredura.</summary>
    public static HashSet<string> MountPoints()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists("/proc/self/mounts"))
            {
                foreach (var line in File.ReadLines("/proc/self/mounts"))
                {
                    var parts = line.Split(' ');
                    if (parts.Length > 1) set.Add(Unescape(parts[1]));
                }
                return set;
            }
        }
        catch { }
        try { foreach (var d in DriveInfo.GetDrives()) set.Add(d.RootDirectory.FullName.TrimEnd('/') is { Length: > 0 } s ? s : "/"); } catch { }
        return set;
    }

    /// <summary>Linux: ponto de montagem → dispositivo de origem (/dev/sda1, servidor:/pasta...), pelo /proc/self/mounts.</summary>
    public static Dictionary<string, string> MountSources()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines("/proc/self/mounts"))
            {
                var parts = line.Split(' ');
                if (parts.Length > 1) map[Unescape(parts[1])] = Unescape(parts[0]); // a última montagem no caminho é a visível
            }
        }
        catch { }
        return map;
    }

    public static bool IsMountPoint(string path)
    {
        string p = path.Length > 1 ? path.TrimEnd('/') : path;
        return MountPoints().Contains(p);
    }

    // /proc/self/mounts escapa espaço como \040 etc.
    private static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 3 < s.Length && char.IsDigit(s[i + 1]))
            {
                try { sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 3), 8)); i += 3; continue; } catch { }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>Unidade que contém o caminho (total/livre), ou null.</summary>
    public static SpaceDrive? FindDrive(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            DriveInfo? best = null;
            foreach (var d in DriveInfo.GetDrives())
            {
                string root = d.RootDirectory.FullName;
                bool match = OperatingSystem.IsWindows()
                    ? full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    : full == root.TrimEnd('/') || full.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal) || root == "/";
                if (match && (best == null || root.Length > best.RootDirectory.FullName.Length)) best = d;
            }
            if (best == null || !best.IsReady) return null;
            return new SpaceDrive(best.RootDirectory.FullName, best.VolumeLabel, best.TotalSize, best.TotalFreeSpace);
        }
        catch { return null; }
    }

    /// <summary>Tamanho do cluster da unidade do caminho (Windows); 4096 nos outros sistemas.</summary>
    public static long ClusterSize(string path)
    {
        if (!OperatingSystem.IsWindows()) return 4096;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root != null && GetDiskFreeSpaceW(root, out uint spc, out uint bps, out _, out _) && spc > 0 && bps > 0)
                return (long)spc * bps;
        }
        catch { }
        return 4096;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceW(string lpRootPathName, out uint lpSectorsPerCluster, out uint lpBytesPerSector,
                                                  out uint lpNumberOfFreeClusters, out uint lpTotalNumberOfClusters);
}
