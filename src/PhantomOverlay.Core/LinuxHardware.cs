using System.Globalization;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay;

/// <summary>Uma placa de vídeo vista em /sys/bus/pci (Linux).</summary>
internal sealed class LinuxGpu
{
    public string Name { get; set; } = "";
    public string Vendor { get; init; } = "";
    /// <summary>IDs PCI em hexadecimal maiúsculo, 4 dígitos (como no PNPDeviceID do Windows).</summary>
    public string Ven { get; init; } = "";
    public string Dev { get; init; } = "";
    public string SubVen { get; init; } = "";
    public string SubDev { get; init; } = "";
    public string Rev { get; init; } = "";
    /// <summary>Pasta do dispositivo, ex.: /sys/bus/pci/devices/0000:01:00.0.</summary>
    public string SysPath { get; init; } = "";
    /// <summary>Driver do kernel em uso (nvidia, nouveau, amdgpu, i915, xe...), vazio se nenhum.</summary>
    public string Driver { get; init; } = "";
    public IntPtr NvmlHandle { get; init; }
    /// <summary>Pasta hwmon do driver (amdgpu, nouveau...), se houver.</summary>
    public string? Hwmon { get; init; }
    public ulong VramBytes { get; init; }

    public HardwareType HardwareType => Ven switch
    {
        "10DE" => HardwareType.GpuNvidia,
        "1002" => HardwareType.GpuAmd,
        _ => HardwareType.GpuIntel
    };
}

/// <summary>Leitura de hardware no Linux pelo /proc, /sys e NVML, sem root.</summary>
internal static class LinuxHardware
{
    private static readonly Lazy<List<LinuxGpu>> _gpus = new(EnumerateGpus);

    /// <summary>Placas de vídeo, a dedicada primeiro (mais VRAM). Lidas uma vez.</summary>
    public static List<LinuxGpu> Gpus => _gpus.Value;

    public static string CpuName()
    {
        try
        {
            var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"));
            if (line != null) return line[(line.IndexOf(':') + 1)..].Trim();
        }
        catch { }
        return "CPU";
    }

    // ---------------- Placas de vídeo ----------------

    private static List<LinuxGpu> EnumerateGpus()
    {
        var list = new List<LinuxGpu>();
        const string root = "/sys/bus/pci/devices";
        if (!Directory.Exists(root)) return list;

        List<(IntPtr Handle, Nvml.PciInfo Pci)> nv = new();
        try { nv = Nvml.Devices(); } catch { }

        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            try
            {
                if (ReadText(Path.Combine(dir, "class")) is not { } cls || !cls.StartsWith("0x03")) continue; // 0x03xxxx = vídeo
                string ven = Hex4(ReadText(Path.Combine(dir, "vendor"))), dev = Hex4(ReadText(Path.Combine(dir, "device")));
                string subVen = Hex4(ReadText(Path.Combine(dir, "subsystem_vendor"))), subDev = Hex4(ReadText(Path.Combine(dir, "subsystem_device")));
                string rev = ReadText(Path.Combine(dir, "revision")) is { } r ? Hex4(r)[2..] : "";
                string driver = DriverOf(dir);
                string vendor = ven switch { "10DE" => "NVIDIA", "1002" => "AMD", "8086" => "Intel", _ => ven };

                IntPtr h = IntPtr.Zero;
                if (ven == "10DE" && ParsePciAddress(Path.GetFileName(dir)) is var (domain, bus, slot))
                    h = nv.FirstOrDefault(d => d.Pci.Domain == domain && d.Pci.Bus == bus && d.Pci.Device == slot).Handle;

                string? name = h != IntPtr.Zero ? Nvml.Name(h) : null;
                name ??= PciIds.DeviceName(ven, dev, vendor);
                name ??= $"{vendor} GPU ({ven}:{dev})";

                ulong vram = 0;
                if (h != IntPtr.Zero && Nvml.MemoryInfo(h) is Nvml.Memory m) vram = m.Total;
                if (vram == 0 && ReadULong(Path.Combine(dir, "mem_info_vram_total")) is ulong amdVram) vram = amdVram;

                string? hwmon = null;
                var hwDir = Path.Combine(dir, "hwmon");
                if (Directory.Exists(hwDir)) hwmon = Directory.GetDirectories(hwDir).OrderBy(d => d, StringComparer.Ordinal).FirstOrDefault();

                list.Add(new LinuxGpu
                {
                    Name = name, Vendor = vendor, Ven = ven, Dev = dev, SubVen = subVen, SubDev = subDev, Rev = rev,
                    SysPath = dir, Driver = driver, NvmlHandle = h, Hwmon = hwmon, VramBytes = vram
                });
            }
            catch { }
        }
        // Nomes iguais (duas placas do mesmo modelo): numera, porque as leituras são achadas pelo nome.
        foreach (var same in list.GroupBy(g => g.Name).Where(g => g.Count() > 1).ToList())
        {
            int i = 1;
            foreach (var gpu in same) gpu.Name = $"{gpu.Name} #{i++}";
        }
        return list.OrderByDescending(g => g.VramBytes).ToList();
    }

    private static string DriverOf(string devDir)
    {
        try
        {
            var link = new DirectoryInfo(Path.Combine(devDir, "driver"));
            return link.Exists && link.LinkTarget is { } t ? Path.GetFileName(t) : "";
        }
        catch { return ""; }
    }

    private static (uint, uint, uint)? ParsePciAddress(string addr)
    {
        // 0000:01:00.0 → domínio, barramento, slot
        var m = Regex.Match(addr, @"^([0-9a-fA-F]{4,8}):([0-9a-fA-F]{2}):([0-9a-fA-F]{2})\.\d$");
        if (!m.Success) return null;
        return (Convert.ToUInt32(m.Groups[1].Value, 16), Convert.ToUInt32(m.Groups[2].Value, 16), Convert.ToUInt32(m.Groups[3].Value, 16));
    }

    private static string Hex4(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return s.ToUpperInvariant().PadLeft(4, '0');
    }

    // ---------------- Arquivos ----------------

    internal static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    internal static long? ReadLong(string path) =>
        ReadText(path) is { } s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    internal static ulong? ReadULong(string path) =>
        ReadText(path) is { } s && ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>Nomes de dispositivos do pci.ids do sistema (pacote pciutils/hwdata), para placas sem NVML.</summary>
internal static class PciIds
{
    private static readonly string[] Files = { "/usr/share/misc/pci.ids", "/usr/share/hwdata/pci.ids", "/usr/share/pci.ids" };

    /// <summary>"Navi 23 [Radeon RX 6600/6600 XT/6600M]" vira "AMD Radeon RX 6600/6600 XT/6600M".</summary>
    public static string? DeviceName(string ven, string dev, string vendorLabel)
    {
        var file = Files.FirstOrDefault(File.Exists);
        if (file == null) return null;
        try
        {
            string v = ven.ToLowerInvariant(), d = dev.ToLowerInvariant();
            bool inVendor = false;
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] != '\t')
                {
                    if (inVendor) return null;
                    inVendor = line.StartsWith(v + "  ", StringComparison.Ordinal);
                    continue;
                }
                if (!inVendor || line.Length < 2 || line[1] == '\t') continue;
                if (!line.AsSpan(1).StartsWith(d + "  ")) continue;
                string raw = line[(1 + d.Length + 2)..].Trim();
                var m = Regex.Match(raw, @"\[(.+)\]");
                string model = m.Success ? m.Groups[1].Value : raw;
                return model.StartsWith(vendorLabel, StringComparison.OrdinalIgnoreCase) ? model : $"{vendorLabel} {model}";
            }
        }
        catch { }
        return null;
    }
}

/// <summary>
/// Sensores no Linux com os mesmos nomes do LibreHardwareMonitor ("CPU Total", "CPU Package", "GPU Core"...), para que
/// todas as telas que procuram por esses nomes funcionem igual ao Windows.
/// CPU: /proc/stat, cpufreq e hwmon (coretemp/k10temp/zenpower). Memória: /proc/meminfo.
/// GPU: NVML (NVIDIA) ou hwmon/sysfs (amdgpu). Demais hwmon (placa-mãe, NVMe, SATA): temperaturas, ventoinhas e tensões.
/// </summary>
internal sealed class LinuxSensors
{
    public readonly record struct Reading(string Id, string Hardware, HardwareType HardwareType, SensorType Type, string Name, float? Value);

    private sealed record CoreInfo(int Index, int Package, int CoreId, int[] Cpus, string Prefix);

    private string _cpuName = "CPU";
    private List<CoreInfo> _cores = new();
    private readonly Dictionary<string, (ulong Busy, ulong Total)> _lastStat = new();
    private (long Uj, long At)? _lastRapl;
    private long _raplMax;
    private string? _raplPath;

    public void Open()
    {
        _cpuName = LinuxHardware.CpuName();
        _cores = ReadTopology();
        var rapl = "/sys/class/powercap/intel-rapl:0/energy_uj";
        if (File.Exists(rapl) && LinuxHardware.ReadLong(rapl) != null) // só root lê, desde o CVE-2020-8694
        {
            _raplPath = rapl;
            _raplMax = LinuxHardware.ReadLong("/sys/class/powercap/intel-rapl:0/max_energy_range_uj") ?? 0;
        }
        ReadStat(); // primeira amostra: a carga sai na leitura seguinte
        _ = LinuxHardware.Gpus;
    }

    public List<Reading> Read()
    {
        var list = new List<Reading>();
        ReadCpu(list);
        ReadMemory(list);
        foreach (var g in LinuxHardware.Gpus) ReadGpu(g, list);
        ReadOtherHwmon(list);
        return list;
    }

    // ---------------- CPU ----------------

    private static List<CoreInfo> ReadTopology()
    {
        var threads = new List<(int Cpu, int Pkg, int Core)>();
        const string root = "/sys/devices/system/cpu";
        try
        {
            foreach (var d in Directory.GetDirectories(root, "cpu*"))
            {
                var m = Regex.Match(Path.GetFileName(d), @"^cpu(\d+)$");
                if (!m.Success) continue;
                int cpu = int.Parse(m.Groups[1].Value);
                if (LinuxHardware.ReadText(Path.Combine(d, "online")) == "0") continue;
                int pkg = (int)(LinuxHardware.ReadLong(Path.Combine(d, "topology/physical_package_id")) ?? 0);
                int core = (int)(LinuxHardware.ReadLong(Path.Combine(d, "topology/core_id")) ?? cpu);
                threads.Add((cpu, pkg, core));
            }
        }
        catch { }

        // Intel híbrido: /sys/devices/cpu_core/cpus (P) e /sys/devices/cpu_atom/cpus (E).
        var pCpus = ParseCpuList(LinuxHardware.ReadText("/sys/devices/cpu_core/cpus"));
        var eCpus = ParseCpuList(LinuxHardware.ReadText("/sys/devices/cpu_atom/cpus"));
        bool hybrid = pCpus.Count > 0 && eCpus.Count > 0;

        var cores = new List<CoreInfo>();
        int index = 1;
        foreach (var g in threads.GroupBy(t => (t.Pkg, t.Core)).OrderBy(g => g.Min(t => t.Cpu)))
        {
            var cpus = g.Select(t => t.Cpu).OrderBy(c => c).ToArray();
            string prefix = !hybrid ? "" : eCpus.Contains(cpus[0]) ? "E-" : "P-";
            cores.Add(new CoreInfo(index++, g.Key.Pkg, g.Key.Core, cpus, prefix));
        }
        return cores;
    }

    private static HashSet<int> ParseCpuList(string? s)
    {
        var set = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(s)) return set;
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ab = part.Split('-');
            if (int.TryParse(ab[0], out int a))
            {
                int b = ab.Length > 1 && int.TryParse(ab[1], out int bb) ? bb : a;
                for (int i = a; i <= b; i++) set.Add(i);
            }
        }
        return set;
    }

    /// <summary>Carga em % desde a leitura anterior de /proc/stat, por linha ("cpu" = total, "cpu3" = CPU lógica 3).</summary>
    private Dictionary<string, float> ReadStat()
    {
        var loads = new Dictionary<string, float>();
        try
        {
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (!line.StartsWith("cpu")) break;
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // user nice system idle iowait irq softirq steal (guest já está somado em user/nice)
                ulong total = 0;
                for (int i = 1; i < f.Length && i <= 8; i++) total += ulong.Parse(f[i], CultureInfo.InvariantCulture);
                ulong idle = ulong.Parse(f[4], CultureInfo.InvariantCulture) + (f.Length > 5 ? ulong.Parse(f[5], CultureInfo.InvariantCulture) : 0);
                ulong busy = total - idle;
                if (_lastStat.TryGetValue(f[0], out var prev) && total > prev.Total)
                    loads[f[0]] = Math.Clamp(100f * (busy - Math.Min(busy, prev.Busy)) / (total - prev.Total), 0f, 100f);
                _lastStat[f[0]] = (busy, total);
            }
        }
        catch { }
        return loads;
    }

    private void ReadCpu(List<Reading> list)
    {
        var hw = _cpuName;
        void Add(SensorType t, string name, float? v) => list.Add(new($"/cpu/{t}/{name}", hw, HardwareType.Cpu, t, name, v));

        var loads = ReadStat();
        if (loads.TryGetValue("cpu", out var total)) Add(SensorType.Load, "CPU Total", total);
        float? maxCore = null;
        foreach (var c in _cores)
        {
            var tl = c.Cpus.Select(cpu => loads.TryGetValue($"cpu{cpu}", out var l) ? l : (float?)null).Where(l => l != null).ToList();
            if (tl.Count > 0)
            {
                float avg = tl.Average(l => l!.Value);
                Add(SensorType.Load, $"CPU Core #{c.Index}", avg);
                maxCore = Math.Max(maxCore ?? 0, avg);
            }
            // Clock: o maior entre as threads do núcleo (cpufreq em kHz).
            float? mhz = c.Cpus.Select(cpu => LinuxHardware.ReadLong($"/sys/devices/system/cpu/cpu{cpu}/cpufreq/scaling_cur_freq"))
                               .Where(k => k is > 0).Select(k => (float?)(k!.Value / 1000f)).Max();
            if (mhz != null) Add(SensorType.Clock, $"{c.Prefix}Core #{c.Index}", mhz);
        }
        if (maxCore != null) Add(SensorType.Load, "CPU Core Max", maxCore);

        // Temperaturas: coretemp (Intel), k10temp/zenpower (AMD).
        bool anyTemp = false;
        foreach (var dir in HwmonDirs())
        {
            string? drv = LinuxHardware.ReadText(Path.Combine(dir, "name"));
            if (drv is not ("coretemp" or "k10temp" or "zenpower")) continue;
            int pkg = drv == "coretemp" ? CoretempPackage(dir) : 0;
            foreach (var (label, value) in Temps(dir))
            {
                string name = drv == "coretemp" ? CoretempName(label, pkg) : AmdTempName(label);
                Add(SensorType.Temperature, name, value);
                anyTemp = true;
            }
        }
        if (!anyTemp)
        {
            // Sem hwmon do processador (VM, ARM...): zona térmica do pacote, se houver.
            foreach (var z in SafeDirs("/sys/class/thermal", "thermal_zone*"))
            {
                if (LinuxHardware.ReadText(Path.Combine(z, "type")) is not ("x86_pkg_temp" or "cpu-thermal" or "cpu_thermal" or "soc_thermal")) continue;
                if (LinuxHardware.ReadLong(Path.Combine(z, "temp")) is long mc) { Add(SensorType.Temperature, "CPU Package", mc / 1000f); break; }
            }
        }

        // Consumo: RAPL (só quando o arquivo é legível, ou seja, rodando como root).
        if (_raplPath != null && LinuxHardware.ReadLong(_raplPath) is long uj)
        {
            long now = Environment.TickCount64;
            if (_lastRapl is var (puj, pat) && now > pat)
            {
                long delta = uj - puj;
                if (delta < 0 && _raplMax > 0) delta += _raplMax; // contador deu a volta
                if (delta >= 0) Add(SensorType.Power, "CPU Package", delta / 1000f / (now - pat)); // µJ/ms = mW → W
            }
            _lastRapl = (uj, now);
        }
    }

    private static int CoretempPackage(string hwmonDir)
    {
        // hwmonN/device → .../coretemp.0 (um por pacote)
        try
        {
            var dev = new DirectoryInfo(Path.Combine(hwmonDir, "device"));
            if (dev.LinkTarget is { } t && Regex.Match(t, @"coretemp\.(\d+)") is { Success: true } m) return int.Parse(m.Groups[1].Value);
        }
        catch { }
        return 0;
    }

    private string CoretempName(string label, int pkg)
    {
        if (label.StartsWith("Package id")) return pkg == 0 ? "CPU Package" : $"CPU Package #{pkg + 1}";
        if (Regex.Match(label, @"^Core (\d+)$") is { Success: true } m)
        {
            int coreId = int.Parse(m.Groups[1].Value);
            var core = _cores.FirstOrDefault(c => c.Package == pkg && c.CoreId == coreId);
            if (core != null) return $"CPU Core #{core.Index}";
        }
        return label;
    }

    private static string AmdTempName(string label) => label switch
    {
        "Tctl" => "Core (Tctl)",
        "Tdie" => "Core (Tdie)",
        _ when Regex.Match(label, @"^Tccd(\d+)$") is { Success: true } m => $"CCD{m.Groups[1].Value} (Tdie)",
        _ => label
    };

    // ---------------- Memória ----------------

    private static void ReadMemory(List<Reading> list)
    {
        long? total = null, avail = null, swapTotal = null, swapFree = null;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var p = line.Split(':', 2);
                if (p.Length < 2) continue;
                var num = p[1].Trim().Split(' ')[0];
                if (!long.TryParse(num, out long kb)) continue;
                switch (p[0])
                {
                    case "MemTotal": total = kb; break;
                    case "MemAvailable": avail = kb; break;
                    case "SwapTotal": swapTotal = kb; break;
                    case "SwapFree": swapFree = kb; break;
                }
            }
        }
        catch { }
        const string hw = "Generic Memory";
        void Add(SensorType t, string name, float? v) => list.Add(new($"/ram/{t}/{name}", hw, HardwareType.Memory, t, name, v));
        const float gb = 1024f * 1024f; // kB → GB
        if (total is long t && t > 0 && avail is long a)
        {
            Add(SensorType.Load, "Memory", 100f * (t - a) / t);
            Add(SensorType.Data, "Memory Used", (t - a) / gb);
            Add(SensorType.Data, "Memory Available", a / gb);
        }
        if (swapTotal is long st && st > 0 && swapFree is long sf)
        {
            Add(SensorType.Load, "Virtual Memory", 100f * (st - sf) / st);
            Add(SensorType.Data, "Virtual Memory Used", (st - sf) / gb);
            Add(SensorType.Data, "Virtual Memory Available", sf / gb);
        }
    }

    // ---------------- GPU ----------------

    private static void ReadGpu(LinuxGpu g, List<Reading> list)
    {
        void Add(SensorType t, string name, float? v)
        {
            if (v != null) list.Add(new($"/gpu/{g.SysPath}/{t}/{name}", g.Name, g.HardwareType, t, name, v));
        }

        var h = g.NvmlHandle;
        if (h != IntPtr.Zero)
        {
            Add(SensorType.Temperature, "GPU Core", Nvml.Temperature(h));
            if (Nvml.Util(h) is Nvml.Utilization u)
            {
                Add(SensorType.Load, "GPU Core", u.Gpu);
                Add(SensorType.Load, "GPU Memory Controller", u.Memory);
            }
            if (Nvml.EncoderUtil(h) is uint enc) Add(SensorType.Load, "GPU Video Engine", enc);
            Add(SensorType.Clock, "GPU Core", Nvml.Clock(h, Nvml.ClockGraphics));
            Add(SensorType.Clock, "GPU Memory", Nvml.Clock(h, Nvml.ClockMem));
            Add(SensorType.Clock, "GPU Video", Nvml.Clock(h, Nvml.ClockVideo));
            if (Nvml.PowerUsageMw(h) is uint mw) Add(SensorType.Power, "GPU Package", mw / 1000f);
            if (Nvml.MemoryInfo(h) is Nvml.Memory m && m.Total > 0)
            {
                Add(SensorType.Load, "GPU Memory", 100f * m.Used / m.Total);
                Add(SensorType.SmallData, "GPU Memory Used", m.Used / 1048576f);
                Add(SensorType.SmallData, "GPU Memory Free", m.Free / 1048576f);
                Add(SensorType.SmallData, "GPU Memory Total", m.Total / 1048576f);
            }
            Add(SensorType.Control, "GPU Fan", Nvml.FanPercent(h));
            return;
        }

        // amdgpu (e outros drivers com hwmon): sysfs do dispositivo + hwmon.
        string d = g.SysPath;
        if (LinuxHardware.ReadLong(Path.Combine(d, "gpu_busy_percent")) is long busy) Add(SensorType.Load, "GPU Core", busy);
        if (LinuxHardware.ReadLong(Path.Combine(d, "mem_busy_percent")) is long mbusy) Add(SensorType.Load, "GPU Memory Controller", mbusy);
        if (LinuxHardware.ReadULong(Path.Combine(d, "mem_info_vram_used")) is ulong used &&
            LinuxHardware.ReadULong(Path.Combine(d, "mem_info_vram_total")) is ulong total && total > 0)
        {
            Add(SensorType.Load, "GPU Memory", 100f * used / total);
            Add(SensorType.SmallData, "GPU Memory Used", used / 1048576f);
            Add(SensorType.SmallData, "GPU Memory Free", (total - used) / 1048576f);
            Add(SensorType.SmallData, "GPU Memory Total", total / 1048576f);
        }
        if (g.Hwmon is not { } hw) return;
        foreach (var (label, value) in Temps(hw))
            Add(SensorType.Temperature, label switch { "edge" => "GPU Core", "junction" => "GPU Hot Spot", "mem" => "GPU Memory", _ => $"GPU {label}" }, value);
        long? pw = LinuxHardware.ReadLong(Path.Combine(hw, "power1_average")) ?? LinuxHardware.ReadLong(Path.Combine(hw, "power1_input"));
        if (pw is long uw) Add(SensorType.Power, "GPU Package", uw / 1e6f);
        if (LinuxHardware.ReadLong(Path.Combine(hw, "freq1_input")) is long sclk) Add(SensorType.Clock, "GPU Core", sclk / 1e6f);
        if (LinuxHardware.ReadLong(Path.Combine(hw, "freq2_input")) is long mclk) Add(SensorType.Clock, "GPU Memory", mclk / 1e6f);
        if (LinuxHardware.ReadLong(Path.Combine(hw, "in0_input")) is long mv) Add(SensorType.Voltage, "GPU Core", mv / 1000f);
        if (LinuxHardware.ReadLong(Path.Combine(hw, "fan1_input")) is long rpm) Add(SensorType.Fan, "GPU Fan", rpm);
        if (LinuxHardware.ReadLong(Path.Combine(hw, "pwm1")) is long pwm) Add(SensorType.Control, "GPU Fan", pwm * 100f / 255f);
    }

    // ---------------- Demais hwmon ----------------

    private static readonly HashSet<string> CpuDrivers = new() { "coretemp", "k10temp", "zenpower" };

    private static void ReadOtherHwmon(List<Reading> list)
    {
        // Mesma pasta por dois caminhos (/sys/bus/pci/.../hwmon/hwmonN e /sys/class/hwmon/hwmonN): compara pelo hwmonN.
        var gpuDirs = LinuxHardware.Gpus.Where(g => g.Hwmon != null).Select(g => Path.GetFileName(g.Hwmon!)).ToHashSet();
        foreach (var dir in HwmonDirs())
        {
            if (gpuDirs.Contains(Path.GetFileName(dir))) continue;
            string drv = LinuxHardware.ReadText(Path.Combine(dir, "name")) ?? Path.GetFileName(dir);
            if (CpuDrivers.Contains(drv)) continue;

            var (hwName, hwType) = drv switch
            {
                "nvme" => (DeviceModel(dir) ?? "NVMe", HardwareType.Storage),
                "drivetemp" => (DeviceModel(dir) ?? "SATA", HardwareType.Storage),
                "acpitz" => ("ACPI", HardwareType.Motherboard),
                _ when drv.StartsWith("nct") || drv.StartsWith("it87") || drv.StartsWith("f71") || drv.StartsWith("w83") => (drv.ToUpperInvariant(), HardwareType.SuperIO),
                "amdgpu" or "nouveau" or "i915" or "xe" or "radeon" => ($"GPU ({drv})", HardwareType.GpuIntel),
                _ => (drv, HardwareType.Motherboard)
            };
            string id = $"/hwmon/{drv}/{Path.GetFileName(dir)}";
            string hw = hwName;
            void Add(SensorType t, string name, float v) => list.Add(new($"{id}/{t}/{name}", hw, hwType, t, name, v));

            foreach (var (label, value) in Temps(dir)) Add(SensorType.Temperature, label, value);
            foreach (var f in SafeFiles(dir, "fan*_input"))
                if (LinuxHardware.ReadLong(f) is long rpm) Add(SensorType.Fan, Label(f, "Fan"), rpm);
            foreach (var f in SafeFiles(dir, "in*_input"))
                if (LinuxHardware.ReadLong(f) is long mv) Add(SensorType.Voltage, Label(f, "Voltage"), mv / 1000f);
        }
    }

    private static string? DeviceModel(string hwmonDir)
    {
        // nvme: hwmonN/device/model; drivetemp: hwmonN/device/model (scsi_device)
        return LinuxHardware.ReadText(Path.Combine(hwmonDir, "device", "model")) is { Length: > 0 } m ? m : null;
    }

    // ---------------- Ajudantes hwmon ----------------

    internal static IEnumerable<string> HwmonDirs() => SafeDirs("/sys/class/hwmon", "hwmon*").OrderBy(d => d.Length).ThenBy(d => d, StringComparer.Ordinal);

    /// <summary>temp*_input em °C, com o rótulo do driver (ou "Temperature #n").</summary>
    private static IEnumerable<(string Label, float Value)> Temps(string dir)
    {
        var seen = new HashSet<string>();
        foreach (var f in SafeFiles(dir, "temp*_input").OrderBy(f => Num(f)))
        {
            if (LinuxHardware.ReadLong(f) is not long mc) continue;
            string label = Label(f, "Temperature");
            while (!seen.Add(label)) label += "'";
            yield return (label, mc / 1000f);
        }
    }

    private static int Num(string inputFile) =>
        Regex.Match(Path.GetFileName(inputFile), @"\d+") is { Success: true } m ? int.Parse(m.Value) : 0;

    private static string Label(string inputFile, string fallback)
    {
        string lbl = inputFile[..^"_input".Length] + "_label";
        return LinuxHardware.ReadText(lbl) is { Length: > 0 } l ? l : $"{fallback} #{Num(inputFile)}";
    }

    private static IEnumerable<string> SafeDirs(string root, string pattern)
    {
        try { return Directory.Exists(root) ? Directory.GetDirectories(root, pattern) : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try { return Directory.GetFiles(dir, pattern); }
        catch { return Array.Empty<string>(); }
    }
}
