namespace PhantomOverlay;

/// <summary>
/// Linux: o que o aviso de dispositivo compara de tempos em tempos (no Windows quem avisa é o WM_DEVICECHANGE).
/// Montagens em /proc/self/mounts e dispositivos USB em /sys/bus/usb/devices; os caminhos são parâmetros para dar
/// para testar com arquivos falsos.
/// </summary>
public static class LinuxDevices
{
    /// <summary>Um dispositivo USB conectado. Id muda a cada conexão (porta + número que o kernel dá ao conectar).</summary>
    public sealed record Usb(string Id, string Name, string? Maker, string? Vid, string? Pid, bool Storage, bool Hub);

    /// <summary>Pontos de montagem atuais, ordenados, numa linha só (muda quando algo é montado ou desmontado).</summary>
    public static string MountsSignature(string mountsFile = "/proc/self/mounts")
    {
        try
        {
            var points = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(mountsFile))
            {
                var f = line.Split(' ');
                if (f.Length > 1) points.Add(f[1]);
            }
            return string.Join("\n", points);
        }
        catch { return ""; }
    }

    /// <summary>Dispositivos USB presentes (sem os controladores raiz "usbN" e sem as interfaces "1-2:1.0").</summary>
    public static Dictionary<string, Usb> UsbSnapshot(string root = "/sys/bus/usb/devices")
    {
        var map = new Dictionary<string, Usb>(StringComparer.Ordinal);
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(root).Select(Path.GetFileName).OfType<string>().ToArray(); }
        catch { return map; }
        foreach (var name in entries)
        {
            if (name.Contains(':') || name.StartsWith("usb", StringComparison.Ordinal)) continue;
            string dir = Path.Combine(root, name);
            string? Read(string file) => ReadText(Path.Combine(dir, file));
            string? vid = Read("idVendor"), pid = Read("idProduct");
            if (vid == null && pid == null) continue;
            string id = $"{name}#{Read("busnum")}-{Read("devnum")}";
            // Pendrive/HD externo: alguma interface de armazenamento em massa (classe 08).
            bool storage = entries.Where(e => e.StartsWith(name + ":", StringComparison.Ordinal))
                                  .Any(e => ReadText(Path.Combine(root, e, "bInterfaceClass")) == "08");
            bool hub = Read("bDeviceClass") == "09";
            string? maker = Read("manufacturer");
            if (maker == null && vid != null) UsbCleaner.Vendors.TryGetValue(vid, out maker);
            string devName = Read("product") ?? $"USB {vid}:{pid}";
            map[id] = new Usb(id, devName, maker, vid?.ToUpperInvariant(), pid?.ToUpperInvariant(), storage, hub);
        }
        return map;
    }

    /// <summary>O que apareceu e o que sumiu entre duas leituras.</summary>
    public static (List<Usb> Added, List<Usb> Removed) Diff(IReadOnlyDictionary<string, Usb> before, IReadOnlyDictionary<string, Usb> now)
        => (now.Values.Where(d => !before.ContainsKey(d.Id)).ToList(), before.Values.Where(d => !now.ContainsKey(d.Id)).ToList());

    /// <summary>Unidades (pontos de montagem) que apareceram e que sumiram.</summary>
    public static (List<DriveCard> Added, List<DriveCard> Removed) DriveDiff(IReadOnlyList<DriveCard> before, IReadOnlyList<DriveCard> now)
    {
        var b = before.Select(d => d.Letter).ToHashSet(StringComparer.Ordinal);
        var n = now.Select(d => d.Letter).ToHashSet(StringComparer.Ordinal);
        return (now.Where(d => !b.Contains(d.Letter)).ToList(), before.Where(d => !n.Contains(d.Letter)).ToList());
    }

    /// <summary>
    /// O aviso a dar para uma lista de USB que mudou: pendrives ficam de fora (já geram o aviso de unidade), hubs só se
    /// não houver nada melhor; entre vários, o de fabricante conhecido.
    /// </summary>
    public static Usb? Best(IEnumerable<Usb> list)
    {
        var l = list.Where(d => !d.Storage).ToList();
        return l.FirstOrDefault(d => !d.Hub && d.Maker != null) ?? l.FirstOrDefault(d => !d.Hub) ?? l.FirstOrDefault();
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() is { Length: > 0 } s ? s : null : null; }
        catch { return null; }
    }
}
