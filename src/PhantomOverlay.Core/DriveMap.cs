using System.IO;
using System.Management;
using PhantomOverlay.Space;

namespace PhantomOverlay;

/// <summary>Cartão de uma unidade (letra) com o anel de ocupação já calculado.</summary>
public sealed class DriveCard
{
    public string Letter { get; init; } = "";
    public string Label { get; init; } = "";
    public string Kind { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public string Disk { get; init; } = "";
    public long Total { get; init; }
    public long Free { get; init; }
    public bool Removable { get; init; }

    public double UsedFraction => Total > 0 ? (double)(Total - Free) / Total : 0;
    public string UsedPercent => $"{UsedFraction:P0}";
    public string Title => string.IsNullOrWhiteSpace(Label) ? Letter : $"{Letter}  {Label}";
    public string Sizes => L.F("{0} usados · {1} livres de {2}", Fmt(Total - Free), Fmt(Free), Fmt(Total));
    public string Meta => string.Join(" · ", new[] { Kind, FileSystem, Disk }.Where(s => !string.IsNullOrEmpty(s)));

    public static string Fmt(long b)
    {
        double v = b; string[] u = { "B", "KB", "MB", "GB", "TB" }; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v:0.#} {u[i]}";
    }

}

/// <summary>Lê as unidades montadas (letras) e o disco físico de cada uma.</summary>
public static class DriveMap
{
    public static List<DriveCard> Read()
    {
        if (OperatingSystem.IsLinux()) return ReadLinux();
        var disks = PhysicalDiskByLetter();
        var list = new List<DriveCard>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                string letter = d.Name.TrimEnd('\\');
                disks.TryGetValue(letter, out var disk);
                bool usb = disk.Bus?.Equals("USB", StringComparison.OrdinalIgnoreCase) == true;
                string kind = d.DriveType switch
                {
                    DriveType.Removable => L.T("Removível"),
                    DriveType.Fixed when usb => L.T("Externo (USB)"),
                    DriveType.Fixed => L.T("Interno"),
                    DriveType.Network => L.T("Rede"),
                    DriveType.CDRom => L.T("Óptico"),
                    _ => d.DriveType.ToString()
                };
                list.Add(new DriveCard
                {
                    Letter = letter, Label = d.VolumeLabel, Kind = kind, FileSystem = d.DriveFormat,
                    Disk = disk.Model ?? "", Total = d.TotalSize, Free = d.TotalFreeSpace,
                    Removable = d.DriveType == DriveType.Removable || usb,
                });
            }
            catch { /* unidade sumiu no meio da leitura */ }
        }
        return list.OrderBy(c => c.Letter).ToList();
    }

    // ---------------- Linux ----------------

    /// <summary>
    /// Linux: um cartão por ponto de montagem real (o mesmo filtro da tela Uso do espaço: sem /proc, /sys, /run, tmpfs,
    /// snaps...). Montagens do mesmo dispositivo (subvolumes do btrfs, bind) viram um cartão só, o de caminho mais curto.
    /// </summary>
    private static List<DriveCard> ReadLinux()
    {
        var sources = SpaceDrives.MountSources();
        var labels = LabelsByDevice();
        var diskCache = new Dictionary<string, (string Model, bool Removable, bool Usb)?>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<DriveCard>();
        foreach (var d in DriveInfo.GetDrives().OrderBy(x => x.RootDirectory.FullName.Length).ThenBy(x => x.RootDirectory.FullName, StringComparer.Ordinal))
        {
            try
            {
                if (!SpaceDrives.IsRealUnixMount(d, sources)) continue;
                string path = d.RootDirectory.FullName;
                // /boot e /boot/efi: partições pequenas do sistema, que no Windows nem ganham letra.
                if (path == "/boot" || path.StartsWith("/boot/", StringComparison.Ordinal)) continue;
                sources.TryGetValue(path, out var source);
                bool block = source != null && source.StartsWith("/dev/", StringComparison.Ordinal);
                if (block && !seen.Add(source!)) continue;

                (string Model, bool Removable, bool Usb)? disk = null;
                if (block && !diskCache.TryGetValue(source!, out disk)) diskCache[source!] = disk = DiskOf(source!);

                // Com o disco físico achado, ele decide (o .NET chama vfat de removível e fuseblk/ntfs-3g de rede).
                // Como no Windows: mídia removível (pendrive, cartão) é "Removível"; disco fixo ligado por USB é "Externo (USB)".
                bool removable = disk?.Removable ?? d.DriveType == DriveType.Removable;
                string kind = removable ? L.T("Removível")
                    : disk is { Usb: true } ? L.T("Externo (USB)")
                    : !block && d.DriveType == DriveType.Network ? L.T("Rede")
                    : L.T("Interno");
                string label = block && labels.TryGetValue(source!, out var l) ? l : "";
                list.Add(new DriveCard
                {
                    Letter = path, Label = label, Kind = kind, FileSystem = d.DriveFormat,
                    Disk = disk?.Model ?? "", Total = d.TotalSize, Free = d.TotalFreeSpace,
                    Removable = removable || disk is { Usb: true },
                });
            }
            catch { /* unidade sumiu no meio da leitura */ }
        }
        return list.OrderBy(c => c.Letter == "/" ? "" : c.Letter, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// /dev/nvme0n1p8 → modelo do disco físico, flag "removable" do kernel e se está no USB (sobe por dm-*/partição até
    /// /sys/block).
    /// </summary>
    private static (string Model, bool Removable, bool Usb)? DiskOf(string device)
    {
        try
        {
            string name = Path.GetFileName(new FileInfo(device).ResolveLinkTarget(true)?.FullName ?? device);
            for (int depth = 0; depth < 8; depth++)
            {
                string cls = Path.Combine("/sys/class/block", name);
                if (!Directory.Exists(cls)) return null;
                // LUKS/LVM: o dm-N fica em cima de outro bloco (slaves).
                string slaves = Path.Combine(cls, "slaves");
                if (Directory.Exists(slaves) && Directory.GetFileSystemEntries(slaves).FirstOrDefault() is { } under)
                {
                    name = Path.GetFileName(under);
                    continue;
                }
                string real = new DirectoryInfo(cls).ResolveLinkTarget(true)?.FullName ?? cls;
                // Partição: .../block/sda/sda1 → o pai é o disco.
                string block = File.Exists(Path.Combine(real, "partition")) ? Path.GetDirectoryName(real)! : real;
                string blockDir = Path.Combine("/sys/block", Path.GetFileName(block));
                if (!Directory.Exists(blockDir)) return null;
                var r = PhantomOverlay.DiskInfo.LinuxDiskReader.KernelInfo(blockDir);
                return (r.Model, LinuxHardware.ReadText(Path.Combine(blockDir, "removable")) == "1", r.Interface == "USB");
            }
        }
        catch { }
        return null;
    }

    /// <summary>/dev/sda1 → rótulo do sistema de arquivos, pelos links de /dev/disk/by-label (o udev escapa espaço como \x20).</summary>
    private static Dictionary<string, string> LabelsByDevice()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var link in Directory.GetFiles("/dev/disk/by-label"))
            {
                try
                {
                    string? target = new FileInfo(link).ResolveLinkTarget(true)?.FullName;
                    if (target == null) continue;
                    string label = System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(link), @"\\x([0-9a-fA-F]{2})",
                        m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
                    map[target] = label;
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    // ---------------- Windows ----------------

    /// <summary>
    /// "C:" → modelo e barramento do disco físico. Lê as tabelas de associação do WMI (disco→partição e
    /// partição→letra) direto, porque consultas "ASSOCIATORS OF {caminho}" falham em algumas máquinas.
    /// </summary>
    private static Dictionary<string, (string? Model, string? Bus)> PhysicalDiskByLetter()
    {
        var map = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var disks = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
            using (var s = new ManagementObjectSearcher("SELECT DeviceID, Model, InterfaceType, PNPDeviceID FROM Win32_DiskDrive"))
                foreach (ManagementObject d in s.Get())
                {
                    string? bus = d["InterfaceType"]?.ToString();
                    if (d["PNPDeviceID"]?.ToString()?.StartsWith("USBSTOR", StringComparison.OrdinalIgnoreCase) == true) bus = "USB";
                    disks[d["DeviceID"].ToString()!] = (d["Model"]?.ToString()?.Trim(), bus);
                }

            var diskOfPartition = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var s = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_DiskDriveToDiskPartition"))
                foreach (ManagementObject a in s.Get())
                    if (RefId(a["Antecedent"]) is string disk && RefId(a["Dependent"]) is string part) diskOfPartition[part] = disk;

            using (var s = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
                foreach (ManagementObject a in s.Get())
                    if (RefId(a["Antecedent"]) is string part && RefId(a["Dependent"]) is string letter &&
                        diskOfPartition.TryGetValue(part, out var disk) && disks.TryGetValue(disk, out var info))
                        map[letter] = info;
        }
        catch { }
        return map;
    }

    /// <summary>Referência WMI → valor de DeviceID: ...Win32_DiskDrive.DeviceID="\\\\.\\PHYSICALDRIVE0" → \\.\PHYSICALDRIVE0.</summary>
    private static string? RefId(object? reference)
    {
        var m = System.Text.RegularExpressions.Regex.Match(reference?.ToString() ?? "", "DeviceID=\"(.*)\"");
        return m.Success ? m.Groups[1].Value.Replace("\\\\", "\\") : null;
    }
}
