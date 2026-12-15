using System.IO;
using System.Runtime.InteropServices;

namespace PhantomOverlay;

/// <summary>
/// Diagnóstico de portas seriais no Linux (Arduino, ESP32, conversores CH340/CP210x/FTDI). Os drivers já vêm no kernel;
/// os problemas comuns são outros: o usuário fora do grupo da porta (dialout/uucp) e o brltty (leitor de braile) tomando
/// o CH340 assim que ele é plugado.
/// </summary>
internal static class LinuxSerial
{
    public sealed record Port(string Device, string Name, string Driver, bool CanOpen);

    public sealed record Report(
        List<Port> Ports,
        string Group,            // grupo dono das portas (dialout no Debian/Ubuntu/Fedora, uucp no Arch)
        bool InGroupFile,        // o usuário está no grupo em /etc/group
        bool InGroupNow,         // a sessão atual já tem o grupo (senão, falta sair e entrar de novo)
        bool BrlttyInstalled,
        bool BrlttyRunning);

    private const int R_OK = 4, W_OK = 2;
    [DllImport("libc", SetLastError = true)] private static extern int access(string path, int mode);

    public static Report Read()
    {
        // Nome amigável de cada porta pelo /dev/serial/by-id (ex.: usb-1a86_USB_Serial-if00-port0 → ttyUSB0).
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists("/dev/serial/by-id"))
                foreach (var link in Directory.GetFiles("/dev/serial/by-id"))
                    if (new FileInfo(link).LinkTarget is { } t) byId[Path.GetFileName(t)] = Path.GetFileName(link);
        }
        catch { }

        var ports = new List<Port>();
        foreach (var pattern in new[] { "ttyUSB*", "ttyACM*" })
        {
            string[] devs;
            try { devs = Directory.GetFiles("/dev", pattern); } catch { continue; }
            foreach (var dev in devs.OrderBy(d => d.Length).ThenBy(d => d, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(dev);
                string driver = "";
                try
                {
                    if (new DirectoryInfo($"/sys/class/tty/{name}/device/driver").LinkTarget is { } drv) driver = Path.GetFileName(drv);
                }
                catch { }
                ports.Add(new Port(dev, byId.TryGetValue(name, out var id) ? Pretty(id) : "", driver, access(dev, R_OK | W_OK) == 0));
            }
        }

        string group = GroupExists("dialout") ? "dialout" : GroupExists("uucp") ? "uucp" : "dialout";
        string user = Environment.UserName;
        bool inFile = GroupMembers(group).Contains(user) || PrimaryGroupIs(group);
        bool inNow = CurrentGids().Contains(GroupGid(group) ?? -1);

        bool brltty = LinuxCmd.Which("brltty") != null;
        bool brlttyRunning = brltty && ProcessRunning("brltty");
        return new Report(ports, group, inFile, inNow, brltty, brlttyRunning);
    }

    /// <summary>"usb-1a86_USB_Serial-if00-port0" → "1a86 USB Serial".</summary>
    private static string Pretty(string id)
    {
        string s = id.StartsWith("usb-") ? id[4..] : id;
        int cut = s.LastIndexOf("-if", StringComparison.Ordinal);
        if (cut > 0) s = s[..cut];
        return s.Replace('_', ' ');
    }

    private static IEnumerable<string[]> GroupLines()
    {
        try { return File.ReadLines("/etc/group").Select(l => l.Split(':')).Where(p => p.Length >= 4).ToList(); }
        catch { return Array.Empty<string[]>(); }
    }

    private static bool GroupExists(string g) => GroupLines().Any(p => p[0] == g);
    private static int? GroupGid(string g) => GroupLines().FirstOrDefault(p => p[0] == g) is { } p && int.TryParse(p[2], out int gid) ? gid : null;
    private static HashSet<string> GroupMembers(string g) =>
        GroupLines().FirstOrDefault(p => p[0] == g) is { } p ? p[3].Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet() : new();

    private static bool PrimaryGroupIs(string g)
    {
        try
        {
            string user = Environment.UserName;
            var pw = File.ReadLines("/etc/passwd").Select(l => l.Split(':')).FirstOrDefault(p => p.Length > 3 && p[0] == user);
            return pw != null && int.TryParse(pw[3], out int gid) && gid == GroupGid(g);
        }
        catch { return false; }
    }

    /// <summary>Grupos da sessão atual (Groups: de /proc/self/status), que só mudam ao entrar de novo.</summary>
    private static HashSet<int> CurrentGids()
    {
        var set = new HashSet<int>();
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("Groups:"))
                {
                    foreach (var t in line[7..].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(t, out int g)) set.Add(g);
                }
                else if (line.StartsWith("Gid:") && line[4..].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries) is [var real, ..] &&
                         int.TryParse(real, out int pg)) set.Add(pg);
            }
        }
        catch { }
        return set;
    }

    private static bool ProcessRunning(string name)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out _)) continue;
                try { if (File.ReadAllText(Path.Combine(dir, "comm")).Trim() == name) return true; } catch { }
            }
        }
        catch { }
        return false;
    }
}
