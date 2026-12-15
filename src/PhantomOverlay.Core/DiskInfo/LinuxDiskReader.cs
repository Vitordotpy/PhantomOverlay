using System.Diagnostics;
using System.Text.Json;

namespace PhantomOverlay.DiskInfo;

/// <summary>
/// Leitura no Linux: com o smartctl (pacote smartmontools) usa "smartctl --json -a /dev/X"; sem ele, só o que o
/// kernel expõe em /sys/block (modelo, tamanho, rotacional), a temperatura do hwmon e o link PCIe dos NVMe.
/// Sem root, o smartctl não abre os discos: ReadElevated relê tudo com "pkexec smartctl" (a senha é pedida uma vez).
/// </summary>
internal static class LinuxDiskReader
{
    public static string InstallHint => L.T(
        "Para ler a tabela S.M.A.R.T. completa instale o smartmontools (Debian/Ubuntu: sudo apt install smartmontools; Fedora: sudo dnf install smartmontools; Arch: sudo pacman -S smartmontools) e abra o app como root (ou com sudo).");

    public static DiskInfoSnapshot Read() => Read(null);

    /// <summary>
    /// Leitura dos discos. elevated = saída do smartctl de cada dispositivo já lida como administrador (ReadElevated);
    /// null = roda o smartctl aqui, com o usuário do app.
    /// </summary>
    private static DiskInfoSnapshot Read(Dictionary<string, (string Json, int Exit)>? elevated)
    {
        var snap = new DiskInfoSnapshot { Elevated = Environment.IsPrivilegedProcess || elevated != null };
        string? smartctl = FindSmartctl();
        var mounts = ReadMounts();
        int index = 0;
        bool anySmartFail = false;

        foreach (var dir in BlockDevices())
        {
            string name = Path.GetFileName(dir);
            var r = new DriveReport { Index = index++, Device = "/dev/" + name };
            try { ReadSysfs(r, dir, name); }
            catch (Exception ex) { r.Notes.Add("sysfs: " + ex.Message); }

            foreach (var kv in mounts)
                if (kv.Key == r.Device || (kv.Key.StartsWith(r.Device) && IsPartitionOf(kv.Key, r.Device)))
                    r.Mounts.AddRange(kv.Value);

            if (elevated != null)
            {
                try
                {
                    if (!elevated.TryGetValue(r.Device, out var e)) { r.Notes.Add(L.T("smartctl não devolveu dados.")); anySmartFail = true; }
                    else if (!ApplySmartctlJson(e.Json, e.Exit, r)) anySmartFail = true;
                }
                catch (Exception ex) { r.Notes.Add("smartctl: " + ex.Message); anySmartFail = true; }
            }
            else if (smartctl != null)
            {
                try
                {
                    if (!ReadSmartctl(smartctl, r)) anySmartFail = true;
                }
                catch (Exception ex) { r.Notes.Add("smartctl: " + ex.Message); anySmartFail = true; }
            }
            // smart_status.passed = false: o próprio disco reprovou o autodiagnóstico (falha prevista)
            SmartParser.Evaluate(r, predictFailure: r.SmartPassed == false ? true : null);
            snap.Drives.Add(r);
        }

        if (smartctl == null && elevated == null) snap.Note = L.T("smartctl não encontrado: mostrando só o que o kernel informa.") + " " + InstallHint;
        else if (anySmartFail && !snap.Elevated)
        {
            snap.CanElevate = FindTool("pkexec") != null;
            snap.Note = snap.CanElevate
                ? L.T("O smartctl precisa de root para ler os atributos. Use LER COMO ADMINISTRADOR (pede a senha uma vez) ou abra o app com sudo.")
                : L.T("O smartctl precisa de root para ler os atributos. Abra o app com sudo (ou como root) para ver a tabela S.M.A.R.T.");
        }
        return snap;
    }

    /// <summary>
    /// Só o que o kernel informa de um disco (/sys/block/X: modelo, tamanho, rotacional, interface) e onde ele está
    /// montado, sem rodar o smartctl. Usado pela tela Sistema e pelos cartões de unidades.
    /// </summary>
    internal static DriveReport KernelInfo(string dir)
    {
        string name = Path.GetFileName(dir);
        var r = new DriveReport { Device = "/dev/" + name };
        try { ReadSysfs(r, dir, name); }
        catch (Exception ex) { r.Notes.Add("sysfs: " + ex.Message); }
        foreach (var kv in ReadMounts())
            if (kv.Key == r.Device || (kv.Key.StartsWith(r.Device) && IsPartitionOf(kv.Key, r.Device)))
                r.Mounts.AddRange(kv.Value);
        return r;
    }


    /// <summary>Marcadores que separam a saída de cada disco na leitura como administrador.</summary>
    private const string DevMark = "@@PHANTOM-DEV ", ExitMark = "@@PHANTOM-EXIT ";

    /// <summary>
    /// Script do sh rodado pelo pkexec: $1 = smartctl, os demais = dispositivos. Cada saída vem entre os marcadores,
    /// com o código de saída do smartctl no fim.
    /// </summary>
    internal const string ElevatedScript = "s=\"$1\"; shift; for d in \"$@\"; do printf '\\n" + DevMark + "%s\\n' \"$d\"; " +
                                           "\"$s\" --json=c -a \"$d\"; printf '\\n" + ExitMark + "%s\\n' \"$?\"; done";

    /// <summary>
    /// Lê todos os discos com "pkexec smartctl --json -a", num único pkexec (a senha é pedida uma vez): um sh roda o
    /// smartctl em cada dispositivo e separa as saídas com marcadores. Os caminhos vão como argumentos, sem montar
    /// comando em texto. Lança exceção se a autorização for negada ou cancelada.
    /// </summary>
    public static DiskInfoSnapshot ReadElevated()
    {
        string smartctl = FindSmartctl() ?? throw new InvalidOperationException(L.T("smartctl não encontrado: mostrando só o que o kernel informa."));
        string pkexec = FindTool("pkexec") ?? throw new InvalidOperationException(L.T("pkexec não encontrado (pacote polkit)."));
        var devices = BlockDevices().Select(d => "/dev/" + Path.GetFileName(d)).ToList();
        if (devices.Count == 0) return Read(null);

        var psi = new ProcessStartInfo(pkexec)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "/bin/sh", "-c", ElevatedScript, "sh", smartctl }.Concat(devices)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        // Espera a senha ser digitada (o diálogo do polkit fica aberto até o usuário responder).
        if (!p.WaitForExit(300_000)) { try { p.Kill(true); } catch { } }
        string err = errTask.IsCompleted ? errTask.Result.Trim() : "";

        var results = ParseElevatedOutput(output);
        if (results.Count == 0)
        {
            int code = p.HasExited ? p.ExitCode : -1;
            throw new InvalidOperationException(code is 126 or 127
                ? L.T("A autorização foi cancelada ou negada.")
                : L.F("pkexec falhou (código {0}). {1}", code, err).Trim());
        }
        return Read(results);
    }

    /// <summary>Separa a saída do sh da leitura como administrador em (JSON, código de saída) por dispositivo.</summary>
    internal static Dictionary<string, (string Json, int Exit)> ParseElevatedOutput(string output)
    {
        var map = new Dictionary<string, (string, int)>();
        string? dev = null;
        var buf = new System.Text.StringBuilder();
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith(DevMark)) { dev = line[DevMark.Length..].Trim(); buf.Clear(); continue; }
            if (line.StartsWith(ExitMark))
            {
                if (dev != null)
                    map[dev] = (buf.ToString().Trim(), int.TryParse(line[ExitMark.Length..].Trim(), out int x) ? x : 0);
                dev = null; buf.Clear();
                continue;
            }
            if (dev != null) buf.Append(line).Append('\n');
        }
        return map;
    }

    /// <summary>Pastas /sys/block/X dos discos de verdade (sem loop, ram, zram, dm, md, ópticos e afins).</summary>
    internal static IEnumerable<string> BlockDevices()
    {
        if (!Directory.Exists("/sys/block")) yield break;
        foreach (var dir in Directory.GetDirectories("/sys/block").OrderBy(x => x))
        {
            string n = Path.GetFileName(dir);
            if (n.StartsWith("loop") || n.StartsWith("ram") || n.StartsWith("zram") || n.StartsWith("dm-") || n.StartsWith("md") ||
                n.StartsWith("sr") || n.StartsWith("fd") || n.StartsWith("nbd")) continue;
            if (n.StartsWith("nvme") && n.Contains('c')) continue; // caminhos multipath "nvme0c0n1"
            if (!Directory.Exists(Path.Combine(dir, "device"))) continue;
            yield return dir;
        }
    }

    private static bool IsPartitionOf(string part, string disk)
    {
        string rest = part[disk.Length..];
        return rest.Length > 0 && (char.IsDigit(rest[0]) || rest[0] == 'p');
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; } catch { return null; }
    }

    private static void ReadSysfs(DriveReport r, string dir, string name)
    {
        string dev = Path.Combine(dir, "device");
        r.Model = ReadText(Path.Combine(dev, "model")) ?? name;
        string vendor = ReadText(Path.Combine(dev, "vendor")) ?? "";
        if (vendor.Length > 0 && vendor != "ATA" && !r.Model.StartsWith(vendor)) r.Model = vendor + " " + r.Model;
        r.Firmware = ReadText(Path.Combine(dev, "firmware_rev")) ?? ReadText(Path.Combine(dev, "rev")) ?? "";
        r.Serial = ReadText(Path.Combine(dev, "serial")) ?? "";
        if (long.TryParse(ReadText(Path.Combine(dir, "size")), out long sectors)) r.CapacityBytes = sectors * 512;
        string? rot = ReadText(Path.Combine(dir, "queue", "rotational"));
        if (rot == "0") r.IsSsd = true; else if (rot == "1") r.IsSsd = false;
        r.Sources.Add("sysfs");

        bool nvme = name.StartsWith("nvme");
        if (nvme)
        {
            r.Protocol = "NVMe";
            r.Interface = "NVMe";
            // /sys/block/nvme0n1/device → controlador nvme0; ../device → função PCI
            string pci = Path.Combine(dev, "device");
            string? cs = ReadText(Path.Combine(pci, "current_link_speed")), cw = ReadText(Path.Combine(pci, "current_link_width"));
            string? ms = ReadText(Path.Combine(pci, "max_link_speed")), mw = ReadText(Path.Combine(pci, "max_link_width"));
            if (cs != null) r.TransferCurrent = PcieFromSysfs(cs, cw);
            if (ms != null) r.TransferSupported = PcieFromSysfs(ms, mw);
            // Temperatura pelo hwmon do controlador (não precisa de root)
            foreach (var hw in SafeDirs(dev).Where(d => Path.GetFileName(d).StartsWith("hwmon")))
            {
                if (int.TryParse(ReadText(Path.Combine(hw, "temp1_input")), out int milli)) r.Temperature = milli / 1000.0;
                if (int.TryParse(ReadText(Path.Combine(hw, "temp1_max")), out int warn) && warn > 0) r.TempWarning = warn / 1000.0;
                if (int.TryParse(ReadText(Path.Combine(hw, "temp1_crit")), out int crit) && crit > 0) r.TempCritical = crit / 1000.0;
                break;
            }
        }
        else
        {
            string devPath = "";
            try { devPath = new DirectoryInfo(dev).ResolveLinkTarget(true)?.FullName ?? ""; } catch { }
            bool usb = devPath.Contains("/usb");
            r.Interface = usb ? "USB" : name.StartsWith("mmcblk") ? "MMC/SD" : name.StartsWith("vd") ? "Virtual" : "SATA/SCSI";
            r.Protocol = name.StartsWith("sd") ? "ATA" : "";
            // Temperatura do driver drivetemp (quando carregado)
            foreach (var hw in SafeDirs(Path.Combine(dev, "hwmon")))
                if (int.TryParse(ReadText(Path.Combine(hw, "temp1_input")), out int milli)) { r.Temperature = milli / 1000.0; break; }
        }
    }

    private static IEnumerable<string> SafeDirs(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static string PcieFromSysfs(string speed, string? width)
    {
        // "16.0 GT/s PCIe" → geração
        double gts = double.TryParse(speed.Split(' ')[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 0;
        int gen = gts switch { >= 64 => 6, >= 32 => 5, >= 16 => 4, >= 8 => 3, >= 5 => 2, >= 2.5 => 1, _ => 0 };
        int w = int.TryParse(width, out int x) ? x : 0;
        return WinStorage.PcieText(gen, w);
    }

    private static Dictionary<string, List<string>> ReadMounts()
    {
        var map = new Dictionary<string, List<string>>();
        try
        {
            foreach (var line in File.ReadLines("/proc/mounts"))
            {
                var p = line.Split(' ');
                if (p.Length < 2 || !p[0].StartsWith("/dev/")) continue;
                string mnt = p[1].Replace("\\040", " ");
                if (!map.TryGetValue(p[0], out var l)) map[p[0]] = l = new();
                if (!l.Contains(mnt)) l.Add(mnt);
            }
        }
        catch { }
        return map;
    }

    private static string? FindSmartctl()
    {
        foreach (var p in new[] { "/usr/sbin/smartctl", "/usr/bin/smartctl", "/sbin/smartctl", "/usr/local/sbin/smartctl", "/usr/local/bin/smartctl" })
            if (File.Exists(p)) return p;
        return FindTool("smartctl");
    }

    private static string? FindTool(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            string p = Path.Combine(dir, name);
            if (Path.IsPathRooted(p) && File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>Roda "smartctl --json -a" e preenche o relatório. false = smartctl não conseguiu ler (permissão, ponte USB...).</summary>
    private static bool ReadSmartctl(string exe, DriveReport r)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "--json=c", "-a", r.Device }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string json = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return ApplySmartctlJson(json, p.HasExited ? p.ExitCode : 0, r);
    }

    /// <summary>Interpreta a saída de "smartctl --json -a" (exit = código de saída do smartctl). false = não leu os atributos.</summary>
    internal static bool ApplySmartctlJson(string json, int exit, DriveReport r)
    {
        if (string.IsNullOrWhiteSpace(json)) { r.Notes.Add(L.T("smartctl não devolveu dados.")); return false; }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if ((exit & 0x3) != 0)
        {
            string msg = root.TryGetProperty("smartctl", out var sc) && sc.TryGetProperty("messages", out var msgs) && msgs.GetArrayLength() > 0
                ? msgs[0].GetProperty("string").GetString() ?? "" : L.F("código {0}", exit);
            r.Notes.Add("smartctl: " + msg);
            if ((exit & 0x2) != 0 && !root.TryGetProperty("model_name", out _)) return false;
        }
        r.Sources.Add("smartctl");

        string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long? Lng(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long x) ? x : null;
        bool? B(JsonElement e, string name) => e.TryGetProperty(name, out var v) && (v.ValueKind is JsonValueKind.True or JsonValueKind.False) ? v.GetBoolean() : null;

        if (S(root, "model_name") is { Length: > 0 } model) r.Model = model;
        if (S(root, "serial_number") is { Length: > 0 } serial) r.Serial = serial;
        if (S(root, "firmware_version") is { Length: > 0 } fw) r.Firmware = fw;
        if (root.TryGetProperty("user_capacity", out var cap) && Lng(cap, "bytes") is long bytes) r.CapacityBytes = bytes;
        if (root.TryGetProperty("device", out var device))
        {
            string proto = S(device, "protocol") ?? "";
            if (proto.Length > 0) r.Protocol = proto == "NVMe" ? "NVMe" : proto;
            string type = S(device, "type") ?? "";
            if (type.StartsWith("sat") && r.Interface == "USB") r.Sources.Add("SAT (ponte USB)");
        }
        if (Lng(root, "rotation_rate") is long rpm)
        {
            if (rpm == 0) { r.IsSsd = true; r.Rpm = null; } else if (rpm > 1) { r.IsSsd = false; r.Rpm = (int)rpm; }
        }
        if (root.TryGetProperty("interface_speed", out var spd))
        {
            if (spd.TryGetProperty("current", out var cur) && S(cur, "string") is string cs) r.TransferCurrent ??= cs;
            if (spd.TryGetProperty("max", out var max) && S(max, "string") is string ms) r.TransferSupported ??= ms;
        }
        var std = new List<string>();
        if (root.TryGetProperty("ata_version", out var av) && S(av, "string") is string avs) std.Add(avs);
        if (root.TryGetProperty("sata_version", out var sv) && S(sv, "string") is string svs) std.Add(svs);
        if (root.TryGetProperty("nvme_version", out var nv) && S(nv, "string") is string nvs) std.Add("NVM Express " + nvs);
        if (std.Count > 0) r.Standard = string.Join(" · ", std);
        if (root.TryGetProperty("temperature", out var temp) && Lng(temp, "current") is long tc && tc > 0) r.Temperature = tc;
        if (root.TryGetProperty("power_on_time", out var pot) && Lng(pot, "hours") is long poh) r.PowerOnHours = poh;
        if (Lng(root, "power_cycle_count") is long pcc) r.PowerOnCount = pcc;
        if (root.TryGetProperty("smart_status", out var sst) && B(sst, "passed") is bool passed) r.SmartPassed = passed;

        // Recursos (ATA)
        var feats = new List<DriveFeature>();
        if (root.TryGetProperty("smart_support", out var ss))
            feats.Add(new("S.M.A.R.T.", B(ss, "available"), B(ss, "enabled"), L.T("Autodiagnóstico do disco")));
        if (root.TryGetProperty("trim", out var trim)) feats.Add(new("TRIM", B(trim, "supported"), null, L.T("Avisa o SSD sobre blocos apagados")));
        if (root.TryGetProperty("write_cache", out var wc)) feats.Add(new("Cache de gravação", B(wc, "enabled") != null ? true : null, B(wc, "enabled"), L.T("Cache volátil de gravação")));
        if (root.TryGetProperty("ata_apm", out var apm)) feats.Add(new("APM", true, B(apm, "enabled"), L.T("Gerenciamento avançado de energia")));
        if (root.TryGetProperty("ata_aam", out var aam)) feats.Add(new("AAM", true, B(aam, "enabled"), L.T("Gerenciamento acústico")));
        if (feats.Count > 0) { r.Features.Clear(); r.Features.AddRange(feats); }

        // Tabela ATA
        if (root.TryGetProperty("ata_smart_attributes", out var asa) && asa.TryGetProperty("table", out var table))
        {
            r.Attributes.Clear();
            foreach (var a in table.EnumerateArray())
            {
                int id = (int)(Lng(a, "id") ?? 0);
                ulong raw = a.TryGetProperty("raw", out var rawEl) && rawEl.TryGetProperty("value", out var rv) && rv.TryGetUInt64(out ulong x) ? x : 0;
                bool prefail = a.TryGetProperty("flags", out var fl) && B(fl, "prefailure") == true;
                r.Attributes.Add(new SmartRow
                {
                    Id = id,
                    Name = SmartNames.AtaName(id, S(a, "name")),
                    Current = (int?)Lng(a, "value"),
                    Worst = (int?)Lng(a, "worst"),
                    Threshold = (int?)Lng(a, "thresh"),
                    Raw = raw,
                    RawBytes = 6,
                    PreFail = prefail,
                    Friendly = rawEl.ValueKind == JsonValueKind.Object ? S(rawEl, "string") : null,
                });
            }
            r.SmartRead = r.Attributes.Count > 0;
            long? keepPoh = r.PowerOnHours, keepPc = r.PowerOnCount;
            double? keepT = r.Temperature;
            SmartParser.DeriveFromAtaRows(r);
            // smartctl já interpreta os formatos de cada fabricante: os valores dele têm prioridade
            if (keepPoh != null) r.PowerOnHours = keepPoh;
            if (keepPc != null) r.PowerOnCount = keepPc;
            if (keepT != null) r.Temperature = keepT;
        }

        // Log de saúde NVMe
        if (root.TryGetProperty("nvme_smart_health_information_log", out var nl))
        {
            UInt128 U(string n) => nl.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number
                ? (v.TryGetUInt64(out ulong u) ? u : (UInt128)v.GetDouble()) : UInt128.Zero;
            var h = new NvmeHealth
            {
                CriticalWarning = (byte)(Lng(nl, "critical_warning") ?? 0),
                TemperatureK = Lng(nl, "temperature") is long t ? (int)t + 273 : 0,
                AvailableSpare = (byte)(Lng(nl, "available_spare") ?? 100),
                SpareThreshold = (byte)(Lng(nl, "available_spare_threshold") ?? 0),
                PercentageUsed = (byte)Math.Min(255, Lng(nl, "percentage_used") ?? 0),
                DataUnitsRead = U("data_units_read"),
                DataUnitsWritten = U("data_units_written"),
                HostReads = U("host_reads"),
                HostWrites = U("host_writes"),
                BusyMinutes = U("controller_busy_time"),
                PowerCycles = U("power_cycles"),
                PowerOnHours = U("power_on_hours"),
                UnsafeShutdowns = U("unsafe_shutdowns"),
                MediaErrors = U("media_errors"),
                ErrorLogEntries = U("num_err_log_entries"),
                WarningTempMinutes = (uint)(Lng(nl, "warning_temp_time") ?? 0),
                CriticalTempMinutes = (uint)(Lng(nl, "critical_comp_time") ?? 0),
            };
            SmartParser.ApplyNvmeHealth(h, r);
            if (root.TryGetProperty("nvme_composite_temperature_threshold", out var th))
            {
                if (Lng(th, "warning") is long w && w > 0) r.TempWarning = w;
                if (Lng(th, "critical") is long c && c > 0) r.TempCritical = c;
            }
        }
        return r.SmartRead;
    }
}
