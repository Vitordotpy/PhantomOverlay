using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PhantomOverlay.DiskInfo;

namespace PhantomOverlay;

/// <summary>
/// Tela Sistema no Linux: as mesmas categorias e rótulos que o SystemInfoCollector monta pelo WMI no Windows,
/// lidos sem root de /etc/os-release, /proc, /sys (DMI, CPU, memória, blocos) e do NVML.
/// </summary>
internal static class LinuxSystemInfo
{
    private static string? Read(string path) => LinuxHardware.ReadText(path);

    private static string Bytes(double b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return $"{b:0.##} {u[i]}";
    }

    // ---------------- Sistema operacional ----------------

    public static void CollectOs(InfoNode n)
    {
        var os = OsRelease();
        string name = os.GetValueOrDefault("PRETTY_NAME") ?? os.GetValueOrDefault("NAME") ?? "Linux";
        n.Add(L.T("Nome"), name);

        string? version = os.GetValueOrDefault("VERSION") ?? os.GetValueOrDefault("VERSION_ID");
        if (os.GetValueOrDefault("VERSION_CODENAME") is { Length: > 0 } code && version != null && !version.Contains(code, StringComparison.OrdinalIgnoreCase))
            version += $" ({code})";
        n.Add(L.T("Versão"), version ?? "—");
        if (os.GetValueOrDefault("ID_LIKE") is { Length: > 0 } like)
            n.Add(L.T("Baseado em"), string.Join(", ", like.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Capitalize)));

        n.Add("Kernel", Read("/proc/sys/kernel/osrelease") ?? Environment.OSVersion.Version.ToString());
        n.Add(L.T("Arquitetura"), RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "64 bits (x86_64)",
            Architecture.Arm64 => "64 bits (aarch64)",
            Architecture.X86 => "32 bits (x86)",
            Architecture.Arm => "32 bits (arm)",
            var a => a.ToString()
        });
        n.Add(L.T("Ambiente gráfico"), Desktop());
        n.Add(L.T("Nome do computador"), Environment.MachineName);
    }

    private static Dictionary<string, string> OsRelease()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in new[] { "/etc/os-release", "/usr/lib/os-release" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                foreach (var line in File.ReadLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.StartsWith('#')) continue;
                    string v = line[(eq + 1)..].Trim();
                    if (v.Length >= 2 && (v[0] == '"' || v[0] == '\'') && v[^1] == v[0]) v = v[1..^1];
                    map[line[..eq].Trim()] = v.Replace("\\\"", "\"");
                }
                if (map.Count > 0) break;
            }
            catch { }
        }
        return map;
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>"GNOME (zorin) · X11": ambiente do XDG_CURRENT_DESKTOP e tipo de sessão.</summary>
    private static string Desktop()
    {
        string? desk = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        string text;
        if (!string.IsNullOrWhiteSpace(desk))
        {
            // "ubuntu:GNOME", "zorin:GNOME": o último é o ambiente de verdade, o primeiro é o sabor da distribuição.
            var parts = desk.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            text = parts.Length > 1 ? $"{parts[^1]} ({string.Join(", ", parts[..^1])})" : parts[0];
        }
        else text = Environment.GetEnvironmentVariable("DESKTOP_SESSION") is { Length: > 0 } ds ? ds : "—";

        string? session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")?.Trim().ToLowerInvariant() switch
        {
            "x11" => "X11",
            "wayland" => "Wayland",
            "tty" => L.T("terminal (sem interface gráfica)"),
            { Length: > 0 } other => other,
            _ => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? "Wayland"
               : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? "X11" : null
        };
        return session == null ? text : $"{text} · {session}";
    }

    // ---------------- Placa-mãe e BIOS ----------------

    private static string? Dmi(string file) => Read("/sys/class/dmi/id/" + file);

    public static void CollectBoard(InfoNode n)
    {
        // Alguns arquivos (product_serial, board_serial, product_uuid) só o root lê: esses ficam de fora.
        var machine = n.Add(L.T("Computador / notebook"));
        string? maker = Dmi("sys_vendor"), model = Dmi("product_name"), version = Dmi("product_version"),
                family = Dmi("product_family"), sku = Dmi("product_sku");
        if (Useful(maker)) machine.Add(L.T("Fabricante"), maker!);
        if (Useful(model)) machine.Add(L.T("Modelo"), model!);
        if (Useful(version)) machine.Add(L.T("Versão do produto"), version!);
        if (Useful(family)) machine.Add(L.T("Família"), family!);
        if (Useful(sku)) machine.Add("SKU", sku!);
        if (machine.Children.Count == 0) machine.Add(L.T("Modelo"), L.T("O fabricante não informa o modelo na BIOS"));

        var board = n.Add(L.T("Placa-mãe"));
        board.Add(L.T("Fabricante"), Dmi("board_vendor") ?? "—");
        board.Add(L.T("Modelo"), Dmi("board_name") ?? "—");
        if (Dmi("board_version") is { Length: > 0 } bv) board.Add(L.T("Versão"), bv);
        if (Dmi("board_serial") is { Length: > 0 } bs && Useful(bs)) board.Add(L.T("Nº de série"), bs);

        var bios = n.Add("BIOS");
        bios.Add(L.T("Fabricante"), Dmi("bios_vendor") ?? "—");
        bios.Add(L.T("Versão"), Dmi("bios_version") ?? "—");
        // O kernel grava a data como MM/DD/YYYY.
        string? date = Dmi("bios_date");
        bios.Add(L.T("Data"), date != null && DateTime.TryParseExact(date, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd/MM/yyyy") : date ?? "—");
    }

    private static bool Useful(string? v)
        => !string.IsNullOrWhiteSpace(v) &&
           !v.Contains("To be filled", StringComparison.OrdinalIgnoreCase) && !v.Contains("Default string", StringComparison.OrdinalIgnoreCase) &&
           !v.Contains("System Product Name", StringComparison.OrdinalIgnoreCase) && !v.Contains("System Version", StringComparison.OrdinalIgnoreCase) &&
           !v.Contains("Not Specified", StringComparison.OrdinalIgnoreCase) &&
           !v.Equals("None", StringComparison.OrdinalIgnoreCase) && !v.Equals("O.E.M.", StringComparison.OrdinalIgnoreCase);

    // ---------------- Processador ----------------

    public static void CollectCpu(InfoNode n)
    {
        const string root = "/sys/devices/system/cpu";
        var threads = new List<(int Cpu, int Pkg, string Core)>();
        foreach (var d in SafeDirs(root, "cpu*"))
        {
            var m = Regex.Match(Path.GetFileName(d), @"^cpu(\d+)$");
            if (!m.Success || Read(Path.Combine(d, "online")) == "0") continue;
            int cpu = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int pkg = (int)(LinuxHardware.ReadLong(Path.Combine(d, "topology/physical_package_id")) ?? 0);
            // core_cpus_list (ou thread_siblings_list) identifica o núcleo físico mesmo quando o core_id se repete.
            string core = Read(Path.Combine(d, "topology/core_cpus_list")) ?? Read(Path.Combine(d, "topology/thread_siblings_list")) ?? cpu.ToString(CultureInfo.InvariantCulture);
            threads.Add((cpu, pkg, core));
        }
        if (threads.Count == 0) threads.Add((0, 0, "0"));

        var info = CpuInfo();
        var pCpus = ParseCpuList(Read("/sys/devices/cpu_core/cpus"));
        var eCpus = ParseCpuList(Read("/sys/devices/cpu_atom/cpus"));
        bool hybrid = pCpus.Count > 0 && eCpus.Count > 0;

        foreach (var pkg in threads.GroupBy(t => t.Pkg).OrderBy(g => g.Key))
        {
            var cpus = pkg.Select(t => t.Cpu).OrderBy(c => c).ToList();
            var cores = pkg.GroupBy(t => t.Core).Select(g => g.Min(t => t.Cpu)).ToList();
            var cpu = n.Add(info.GetValueOrDefault("model name") ?? LinuxHardware.CpuName());
            cpu.Add(L.T("Fabricante"), info.GetValueOrDefault("vendor_id") ?? "—");

            string coreText = cores.Count.ToString(CultureInfo.InvariantCulture);
            if (hybrid)
            {
                int p = cores.Count(c => pCpus.Contains(c)), e = cores.Count(c => eCpus.Contains(c));
                if (p + e == cores.Count) coreText += $" ({p} P + {e} E)";
            }
            cpu.Add(L.T("Núcleos físicos"), coreText);
            cpu.Add(L.T("Threads (lógicos)"), cpus.Count.ToString(CultureInfo.InvariantCulture));

            // base_frequency só existe com o intel_pstate; cpuinfo_max_freq é o turbo máximo. Os dois em kHz.
            string first = Path.Combine(root, $"cpu{cpus[0]}", "cpufreq");
            long? baseKhz = LinuxHardware.ReadLong(Path.Combine(first, "base_frequency"));
            long? maxKhz = LinuxHardware.ReadLong(Path.Combine(first, "cpuinfo_max_freq"));
            string clock = baseKhz is > 0 && maxKhz is > 0 && maxKhz > baseKhz
                ? L.F("{0} MHz (turbo até {1} MHz)", baseKhz / 1000, maxKhz / 1000)
                : (baseKhz ?? maxKhz) is long k and > 0 ? $"{k / 1000} MHz"
                : info.GetValueOrDefault("cpu MHz") is { } mhz && double.TryParse(mhz, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? $"{v:0} MHz" : "—";
            cpu.Add(L.T("Clock base/máx. declarado"), clock);

            var caches = CacheTotals(root, cpus);
            cpu.Add(L.T("Cache L2"), caches.TryGetValue(2, out long l2) ? $"{l2} KB" : "—");
            cpu.Add(L.T("Cache L3"), caches.TryGetValue(3, out long l3) ? $"{l3} KB" : "—");

            // O kernel apaga a flag vmx/svm quando a virtualização está desligada na BIOS.
            var flags = (info.GetValueOrDefault("flags") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            cpu.Add(L.T("Virtualização habilitada"), flags.Contains("vmx") || flags.Contains("svm") ? L.T("Sim") : L.T("Não"));
        }
    }

    /// <summary>Campos do primeiro processador do /proc/cpuinfo.</summary>
    private static Dictionary<string, string> CpuInfo()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.Length == 0) { if (map.Count > 0) break; continue; }
                int c = line.IndexOf(':');
                if (c > 0) map.TryAdd(line[..c].Trim(), line[(c + 1)..].Trim());
            }
        }
        catch { }
        return map;
    }

    /// <summary>Soma de cada nível de cache (KB) contando cada cache física uma vez (como o lscpu e o WMI).</summary>
    private static Dictionary<int, long> CacheTotals(string root, List<int> cpus)
    {
        var seen = new HashSet<(int, string, string)>();
        var totals = new Dictionary<int, long>();
        foreach (int c in cpus)
            foreach (var idx in SafeDirs(Path.Combine(root, $"cpu{c}", "cache"), "index*"))
            {
                if (LinuxHardware.ReadLong(Path.Combine(idx, "level")) is not long level) continue;
                string type = Read(Path.Combine(idx, "type")) ?? "", shared = Read(Path.Combine(idx, "shared_cpu_list")) ?? c.ToString(CultureInfo.InvariantCulture);
                if (type == "Instruction" || !seen.Add(((int)level, type, shared))) continue;
                if (ParseKb(Read(Path.Combine(idx, "size"))) is long kb) totals[(int)level] = totals.GetValueOrDefault((int)level) + kb;
            }
        return totals;
    }

    private static long? ParseKb(string? s)
    {
        var m = Regex.Match(s ?? "", @"^(\d+)\s*([KMG]?)");
        if (!m.Success) return null;
        long v = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch { "M" => v * 1024, "G" => v * 1024 * 1024, "" => v / 1024, _ => v };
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

    // ---------------- Memória RAM ----------------

    public static void CollectRam(InfoNode n)
    {
        var mem = MemInfoKb();
        double totKb = mem.GetValueOrDefault("MemTotal"), availKb = mem.GetValueOrDefault("MemAvailable", mem.GetValueOrDefault("MemFree"));
        double swapTot = mem.GetValueOrDefault("SwapTotal"), swapFree = mem.GetValueOrDefault("SwapFree");

        // MemTotal já desconta o que o firmware e o kernel reservam; os blocos de memória do kernel somam o instalado.
        double installed = InstalledBytes() ?? totKb * 1024;
        n.Add(L.T("Total instalado"), Bytes(installed));

        var sum = n.Add(L.T("Resumo"));
        sum.Add(L.T("Módulos instalados"), L.T("Os pentes (tipo, velocidade, slots, fabricante) só aparecem com root: sudo dmidecode -t memory."));
        if (totKb > 0)
        {
            sum.Add(L.T("Visível ao sistema"), Bytes(totKb * 1024));
            sum.Add(L.T("Em uso (no momento da leitura)"), L.F("{0} de {1} ({2:P0})", Bytes((totKb - availKb) * 1024), Bytes(totKb * 1024), (totKb - availKb) / totKb));
            sum.Add(L.T("Memória virtual em uso (RAM + swap)"),
                    L.F("{0} de {1}", Bytes((totKb - availKb + swapTot - swapFree) * 1024), Bytes((totKb + swapTot) * 1024)));
        }
        sum.Add(L.T("Timings (CL, tRCD, tRP...)"), L.T("O Linux não expõe sem root. Veja na BIOS."));
    }

    private static Dictionary<string, double> MemInfoKb()
    {
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                int c = line.IndexOf(':');
                if (c <= 0) continue;
                var v = line[(c + 1)..].Trim().Split(' ')[0];
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double kb)) map[line[..c]] = kb;
            }
        }
        catch { }
        return map;
    }

    /// <summary>Blocos de memória do kernel × tamanho do bloco (≈ RAM instalada), ou null.</summary>
    private static double? InstalledBytes()
    {
        const string root = "/sys/devices/system/memory";
        try
        {
            if (Read(Path.Combine(root, "block_size_bytes")) is not { } hex ||
                !long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long block) || block <= 0) return null;
            int count = Directory.GetDirectories(root, "memory*").Count(d => Regex.IsMatch(Path.GetFileName(d), @"^memory\d+$"));
            return count > 0 ? (double)count * block : null;
        }
        catch { return null; }
    }

    // ---------------- Placa de vídeo ----------------

    public static void CollectGpu(InfoNode n)
    {
        var gpus = LinuxHardware.Gpus;
        if (gpus.Count == 0) { n.Add(L.T("Nenhuma placa de vídeo encontrada.")); return; }

        var screens = ActiveModes();
        // Os monitores vão na placa que tem saída de vídeo conectada (/sys/class/drm/cardN-*/status).
        var withDisplay = gpus.FirstOrDefault(HasConnectedOutput) ?? gpus[0];
        foreach (var g in gpus)
        {
            var gpu = n.Add(g.Name);
            gpu.Add(L.T("Fabricante"), g.Vendor);
            gpu.Add(L.T("Versão do driver"), DriverText(g));
            if (g.VramBytes > 0) gpu.Add(L.T("Memória de vídeo"), Bytes(g.VramBytes));
            if (g == withDisplay && screens.Count > 0) gpu.Add(L.T("Resolução atual"), string.Join(" · ", screens));
        }
    }

    private static string DriverText(LinuxGpu g)
    {
        if (g.Driver.Length == 0) return L.T("Nenhum driver do kernel em uso");
        string? ver = g.NvmlHandle != IntPtr.Zero ? Nvml.DriverVersion() : null;
        ver ??= Read($"/sys/module/{g.Driver}/version");
        // amdgpu, i915, xe, nouveau: o driver vem junto com o kernel.
        ver ??= L.F("do kernel {0}", Read("/proc/sys/kernel/osrelease") ?? "?");
        return $"{g.Driver} {ver}";
    }

    private static bool HasConnectedOutput(LinuxGpu g)
    {
        string pci = Path.GetFileName(g.SysPath);
        foreach (var con in SafeDirs("/sys/class/drm", "card*-*"))
        {
            if (Read(Path.Combine(con, "status")) != "connected") continue;
            try
            {
                // /sys/class/drm/card1-DP-2 → .../0000:01:00.0/drm/card1/card1-DP-2: a função PCI é o avô.
                string real = new DirectoryInfo(con).ResolveLinkTarget(true)?.FullName ?? con;
                if (real.Split('/').Contains(pci)) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>"DP-2: 1920x1080 @ 180 Hz" de cada monitor ligado, pelo xrandr (X11/XWayland). Vazio sem ele.</summary>
    private static List<string> ActiveModes()
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return list;
        try
        {
            var psi = new ProcessStartInfo("xrandr", "--current") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p == null) return list;
            var reading = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return list; }
            string? current = null;
            foreach (var line in reading.Result.Split('\n'))
            {
                if (line.Length == 0) continue;
                if (!char.IsWhiteSpace(line[0]))
                {
                    // "DP-2 connected primary 1920x1080+0+0 ..." (sem geometria = desligado)
                    var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    current = f.Length > 2 && f[1] == "connected" && line.Contains('+') ? f[0] : null;
                    continue;
                }
                if (current == null || !line.Contains('*')) continue;
                var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string? rate = parts.FirstOrDefault(t => t.Contains('*'));
                if (rate != null && double.TryParse(rate.TrimEnd('*', '+', ' '), NumberStyles.Float, CultureInfo.InvariantCulture, out double hz))
                    list.Add(hz > 0 ? $"{current}: {parts[0]} @ {hz:0} Hz" : $"{current}: {parts[0]}");
                current = null;
            }
        }
        catch { }
        return list;
    }

    // ---------------- Armazenamento ----------------

    public static void CollectDisks(InfoNode n)
    {
        foreach (var dir in LinuxDiskReader.BlockDevices())
        {
            var r = LinuxDiskReader.KernelInfo(dir);
            if (r.CapacityBytes <= 0) continue; // leitor de cartão vazio
            var disk = n.Add(r.Model);
            disk.Add(L.T("Capacidade"), Bytes(r.CapacityBytes));
            disk.Add(L.T("Interface"), r.Interface.Length > 0 ? r.Interface : "—");
            if (r.IsSsd is bool ssd) disk.Add(L.T("Tipo"), ssd ? "SSD" : L.T("HD (disco mecânico)"));
            disk.Add(L.T("Removível"), IsRemovable(dir, r) ? L.T("Sim") : L.T("Não"));
            if (r.Serial.Length > 0) disk.Add(L.T("Nº de série"), r.Serial);
            if (r.Firmware.Length > 0) disk.Add("Firmware", r.Firmware);
            disk.Add(L.T("Dispositivo"), r.Device);
            if (r.Mounts.Count > 0) disk.Add(L.T("Montado em"), string.Join(", ", r.Mounts.OrderBy(m => m, StringComparer.Ordinal)));
        }
        if (n.Children.Count == 0) n.Add(L.T("Nenhum disco encontrado."));
    }

    /// <summary>Pendrive, cartão ou disco USB: flag "removable" do kernel ou ligado por USB.</summary>
    internal static bool IsRemovable(string blockDir, DriveReport r)
        => Read(Path.Combine(blockDir, "removable")) == "1" || r.Interface == "USB";

    private static IEnumerable<string> SafeDirs(string dir, string pattern)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir, pattern) : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }
}
