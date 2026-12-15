using System.Management;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay;

/// <summary>
/// Bateria (desgaste, ciclos, carga) e energia (fonte, plano, consumo dos sensores). Lê o WMI no Windows e o
/// /sys/class/power_supply no Linux; nada é alterado.
/// Em PC de mesa não há bateria: aparece só o cartão de energia.
/// </summary>
public static class BatteryInfo
{
    private static List<Dictionary<string, object?>> Q(string scope, string cls)
    {
        var list = new List<Dictionary<string, object?>>();
        try
        {
            using var s = new ManagementObjectSearcher(scope, "SELECT * FROM " + cls);
            foreach (ManagementObject o in s.Get())
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (PropertyData p in o.Properties) d[p.Name] = p.Value;
                list.Add(d);
                o.Dispose();
            }
        }
        catch { }
        return list;
    }

    private static Dictionary<string, object?>? At(List<Dictionary<string, object?>> l, int i) => i < l.Count ? l[i] : null;

    private static long? Num(Dictionary<string, object?>? d, string k)
    {
        if (d != null && d.TryGetValue(k, out var v) && v != null)
            try { return Convert.ToInt64(v); } catch { }
        return null;
    }

    private static bool? B(Dictionary<string, object?>? d, string k)
    {
        if (d != null && d.TryGetValue(k, out var v) && v is bool b) return b;
        return null;
    }

    private static string? S(Dictionary<string, object?>? d, string k)
        => d != null && d.TryGetValue(k, out var v) && v is string s && s.Trim().Length > 0 ? s.Trim() : null;

    private static string Chemistry(long? c) => c switch
    {
        3 => L.T("Chumbo-ácido"), 4 => "NiCd", 5 => "NiMH", 6 => L.T("Íon-lítio"), 7 => L.T("Zinco-ar"), 8 => L.T("Polímero de lítio"), _ => "—"
    };

    private static string Status(long? s) => s switch
    {
        1 => L.T("Descarregando"), 2 => L.T("Na tomada"), 3 => L.T("Totalmente carregada"), 4 => L.T("Carga baixa"), 5 => L.T("Carga crítica"),
        6 or 7 or 8 or 9 => L.T("Carregando"), 11 => L.T("Parcialmente carregada"), _ => "—"
    };

    /// <summary>Dados de uma bateria já nas unidades da tela (Wh, V, W), lidos do WMI (Windows) ou do sysfs (Linux).</summary>
    private sealed class Batt
    {
        public double? DesignWh, FullWh, NowWh, Volt, ChargeW, DischargeW;
        public long? Cycles, Pct, RunMin;
        public string? State, Maker, Model, Chem;
    }

    public static List<DiskHealthCard> Read(IEnumerable<SensorRow>? sensors = null)
        => OperatingSystem.IsLinux() ? ReadLinux(sensors) : ReadWindows(sensors);

    private static List<DiskHealthCard> ReadWindows(IEnumerable<SensorRow>? sensors)
    {
        var cards = new List<DiskHealthCard>();
        var win = Q(@"root\cimv2", "Win32_Battery");
        var stat = Q(@"root\WMI", "BatteryStaticData");
        var full = Q(@"root\WMI", "BatteryFullChargedCapacity");
        var cyc = Q(@"root\WMI", "BatteryCycleCount");
        var live = Q(@"root\WMI", "BatteryStatus");
        int count = Math.Max(win.Count, stat.Count);
        bool onAc = false;

        for (int i = 0; i < count; i++)
        {
            var w = At(win, i); var st = At(stat, i); var fu = At(full, i); var cy = At(cyc, i); var lv = At(live, i);
            long? design = Num(st, "DesignedCapacity");
            long? fullCap = Num(fu, "FullChargedCapacity");
            long? cycles = Num(cy, "CycleCount");
            if (cycles == 0) cycles = null; // muitos fabricantes não informam (vem 0)
            long? pct = Num(w, "EstimatedChargeRemaining");
            long? bstat = Num(w, "BatteryStatus");
            bool? ac = B(lv, "PowerOnline");
            bool charging = B(lv, "Charging") == true;
            bool discharging = B(lv, "Discharging") == true;
            if (ac == true) onAc = true;
            else if (ac == null && bstat is 2 or 3 or 6 or 7 or 8 or 9) onAc = true;

            long? run = Num(w, "EstimatedRunTime");
            long? volt = Num(lv, "Voltage");
            long? cr = Num(lv, "ChargeRate"), dr = Num(lv, "DischargeRate");
            var b = new Batt
            {
                DesignWh = design / 1000.0,
                FullWh = fullCap / 1000.0,
                Cycles = cycles,
                Pct = pct,
                State = Status(bstat) is var s1 && s1 != "—" ? s1 : (charging ? L.T("Carregando") : discharging ? L.T("Descarregando") : null),
                RunMin = run is > 0 and < 71582788 ? run : null,
                Volt = volt is > 0 ? volt / 1000.0 : null,
                ChargeW = charging && cr is > 0 ? cr / 1000.0 : null,
                DischargeW = discharging && dr is > 0 ? dr / 1000.0 : null,
                Maker = S(st, "ManufactureName"),
                Model = S(st, "DeviceName") ?? S(w, "Name"),
                Chem = Chemistry(Num(w, "Chemistry")) is var ch && ch != "—" ? ch : null,
            };
            cards.Add(BatteryCard(b, i, count, onAc,
                L.T("O sistema não informou a capacidade de projeto ou a atual, então o desgaste não pôde ser calculado.")));
        }

        // Cartão de energia (existe em qualquer PC)
        string? plan = null;
        foreach (var p in Q(@"root\cimv2\power", "Win32_PowerPlan"))
            if (B(p, "IsActive") == true) { plan = S(p, "ElementName"); break; }
        var em = new List<KeyValuePair<string, string>>
        {
            new(L.T("Fonte de energia"), count == 0 ? L.T("Tomada (PC de mesa)") : onAc ? L.T("Tomada") : L.T("Bateria")),
        };
        if (plan != null) em.Add(new(L.T("Plano de energia"), plan));
        AddPowerSensors(em, sensors);
        string advice = plan != null && !plan.Contains("alto", StringComparison.OrdinalIgnoreCase) && !plan.Contains("high", StringComparison.OrdinalIgnoreCase)
            && !plan.Contains("máximo", StringComparison.OrdinalIgnoreCase) && !plan.Contains("ultimate", StringComparison.OrdinalIgnoreCase)
            ? " " + L.T("Para jogos e benchmarks, o plano Alto desempenho (aba OTIMIZAÇÃO) evita que o PC diminua o clock.") : "";
        cards.Add(new DiskHealthCard
        {
            Title = L.T("Energia"),
            Meta = count == 0 ? L.T("Nenhuma bateria detectada") : L.T("Fonte, plano e consumo"),
            Verdict = DiskVerdict.Good, Label = L.T("EM USO"),
            Reasons = (plan != null ? L.F("Plano de energia ativo: {0}.", plan) : L.T("Plano de energia não identificado.")) + advice
                      + (count == 0 ? " " + L.T("O consumo da fonte (PSU) não é medido pelo sistema; os valores abaixo são dos sensores de CPU e GPU.") : ""),
            Metrics = em,
        });
        return cards;
    }

    private static void AddPowerSensors(List<KeyValuePair<string, string>> em, IEnumerable<SensorRow>? sensors)
    {
        if (sensors == null) return;
        foreach (var s in sensors.Where(x => x.Type == SensorType.Power && x.RawValue.GetValueOrDefault() > 0).Take(6))
            em.Add(new($"{s.Hardware} · {s.Name}", s.Value));
    }

    /// <summary>Cartão de uma bateria (mesmos textos no Windows e no Linux). noData = motivo quando não dá para calcular o desgaste.</summary>
    private static DiskHealthCard BatteryCard(Batt b, int i, int count, bool onAc, string noData)
    {
        double? design = b.DesignWh, fullCap = b.FullWh;
        long? cycles = b.Cycles, pct = b.Pct;
        double? wear = design is > 0 && fullCap is > 0 ? Math.Max(0, 100.0 * (1 - fullCap.Value / design.Value)) : null;
        var reasons = new List<string>();
        var verdict = DiskVerdict.Good;
        string label = L.T("SAUDÁVEL");
        if (wear == null) { verdict = DiskVerdict.Unknown; label = L.T("SEM DADOS"); reasons.Add(noData); }
        else if (wear >= 50) { verdict = DiskVerdict.Critical; label = L.T("DESGASTADA"); reasons.Add(L.F("Perdeu {0:0}% da capacidade original: a autonomia é metade do que era. Vale trocar a bateria.", wear)); }
        else if (wear >= 30) { verdict = DiskVerdict.Warning; label = L.T("ATENÇÃO"); reasons.Add(L.F("Perdeu {0:0}% da capacidade original. Ainda funciona, mas a autonomia já caiu bastante.", wear)); }
        else if (wear >= 15) reasons.Add(L.F("Desgaste de {0:0}%, normal para uma bateria com uso.", wear));
        else reasons.Add(L.F("Desgaste de apenas {0:0}%: bateria em ótimo estado.", wear));
        if (cycles is >= 1000 && verdict == DiskVerdict.Good) { verdict = DiskVerdict.Warning; label = L.T("ATENÇÃO"); }
        if (cycles is >= 800) reasons.Add(L.F("{0} ciclos de carga: perto do fim da vida útil típica das baterias de íon-lítio (500 a 1000).", cycles));
        if (pct is < 20 && !onAc) reasons.Add(L.T("Carga baixa e fora da tomada."));

        var m = new List<KeyValuePair<string, string>>();
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) m.Add(new(k, v)); }
        Add(L.T("Carga atual"), pct != null ? $"{pct}%" : null);
        Add(L.T("Estado"), b.State);
        if (b.RunMin is long run && !onAc) Add(L.T("Autonomia estimada"), $"{run / 60}h {run % 60:00}min");
        Add(L.T("Capacidade de projeto"), design != null ? $"{design:0.0} Wh" : null);
        Add(L.T("Capacidade máxima atual"), fullCap != null ? $"{fullCap:0.0} Wh" : null);
        Add(L.T("Desgaste"), wear != null ? $"{wear:0.0}%" : null);
        Add(L.T("Ciclos de carga"), cycles?.ToString());
        if (b.Volt is > 0) Add(L.T("Tensão"), $"{b.Volt:0.00} V");
        if (b.ChargeW is > 0) Add(L.T("Potência de carga"), $"{b.ChargeW:0.0} W");
        if (b.DischargeW is > 0) Add(L.T("Consumo atual"), $"{b.DischargeW:0.0} W");
        Add(L.T("Fabricante"), b.Maker);
        Add(L.T("Modelo"), b.Model);
        Add(L.T("Química"), b.Chem);

        return new DiskHealthCard
        {
            Title = count > 1 ? L.F("Bateria {0}", i + 1) : L.T("Bateria"),
            Meta = (b.Maker ?? "") + (pct != null ? " · " + L.F("{0}% de carga", pct) : ""),
            Verdict = verdict, Label = label,
            Reasons = string.Join(" ", reasons),
            Metrics = m,
        };
    }

    // ================= Linux: /sys/class/power_supply =================

    /// <summary>Raiz do sysfs das fontes de energia. Interno: os testes apontam para uma pasta falsa com baterias.</summary>
    internal static string PowerSupplyRoot { get; set; } = "/sys/class/power_supply";

    private static string? SysText(string dir, string file)
    {
        try
        {
            string p = Path.Combine(dir, file);
            if (!File.Exists(p)) return null;
            string v = File.ReadAllText(p).Trim();
            return v.Length > 0 ? v : null;
        }
        catch { return null; }
    }

    private static long? SysNum(string dir, string file)
        => long.TryParse(SysText(dir, file), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long v) ? v : null;

    private static string? LinuxState(string? s) => s switch
    {
        "Charging" => L.T("Carregando"),
        "Discharging" => L.T("Descarregando"),
        "Full" => L.T("Totalmente carregada"),
        "Not charging" => L.T("Na tomada"),
        _ => null,
    };

    private static string? LinuxChemistry(string? t) => t switch
    {
        "Li-ion" => L.T("Íon-lítio"),
        "Li-poly" => L.T("Polímero de lítio"),
        "LiFe" => "LiFePO4",
        "LiMn" => "LiMn",
        "NiMH" => "NiMH",
        "NiCd" => "NiCd",
        _ => null,
    };

    /// <summary>
    /// Baterias (type=Battery, sem as de mouse/controle, que têm scope=Device) e tomada (type=Mains: AC*, ADP*...).
    /// energy_* vem em µWh; charge_* em µAh e vira Wh com a tensão de projeto (ou a atual).
    /// </summary>
    private static (List<Batt> Batts, bool OnAc) ReadPowerSupply()
    {
        var batts = new List<Batt>();
        bool? ac = null;
        bool batteryOnAc = false;
        string root = PowerSupplyRoot;
        string[] dirs;
        try { dirs = Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>(); }
        catch { dirs = Array.Empty<string>(); }

        foreach (var dir in dirs.Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(dir);
            string? type = SysText(dir, "type");
            bool isMains = type == "Mains" || (type == null && (name.StartsWith("AC") || name.StartsWith("ADP")));
            bool isBattery = type == "Battery" ? SysText(dir, "scope") != "Device" : type == null && name.StartsWith("BAT");
            if (isMains)
            {
                long? online = SysNum(dir, "online");
                if (online == 1) ac = true;
                else if (online == 0) ac ??= false;
                continue;
            }
            if (!isBattery || SysNum(dir, "present") == 0) continue;

            double? vDesign = SysNum(dir, "voltage_min_design") is > 0 and long vd ? vd / 1e6 : null;
            double? vNow = SysNum(dir, "voltage_now") is > 0 and long vn ? vn / 1e6 : null;
            double? Wh(string kind)
            {
                if (SysNum(dir, $"energy_{kind}") is > 0 and long e) return e / 1e6;          // µWh → Wh
                if (SysNum(dir, $"charge_{kind}") is > 0 and long c && (vDesign ?? vNow) is double v)
                    return c / 1e6 * v;                                                           // µAh × V → Wh
                return null;
            }
            double? design = Wh("full_design"), full = Wh("full"), now = Wh("now");

            string? status = SysText(dir, "status");
            bool charging = status == "Charging", discharging = status == "Discharging";
            if (status is "Charging" or "Full" or "Not charging") batteryOnAc = true;

            double? watts = SysNum(dir, "power_now") is long pw && pw != 0 ? Math.Abs(pw) / 1e6
                          : SysNum(dir, "current_now") is long cu && cu != 0 && vNow is double vv ? Math.Abs(cu) / 1e6 * vv : null;

            long? pct = SysNum(dir, "capacity");
            if (pct == null && now is > 0 && full is > 0) pct = (long)Math.Round(100 * now.Value / full.Value);
            if (pct is long pp) pct = Math.Clamp(pp, 0, 100);

            long? run = null;
            if (discharging && watts is > 0.1 && now is > 0)
            {
                double min = now.Value / watts.Value * 60;
                if (min is > 0 and < 100 * 60) run = (long)Math.Round(min);
            }
            long? cycles = SysNum(dir, "cycle_count");
            if (cycles is <= 0) cycles = null; // muitos firmwares não informam (vem 0)

            batts.Add(new Batt
            {
                DesignWh = design,
                FullWh = full,
                NowWh = now,
                Cycles = cycles,
                Pct = pct,
                State = LinuxState(status),
                RunMin = run,
                Volt = vNow,
                ChargeW = charging ? watts : null,
                DischargeW = discharging ? watts : null,
                Maker = SysText(dir, "manufacturer"),
                Model = SysText(dir, "model_name"),
                Chem = LinuxChemistry(SysText(dir, "technology")),
            });
        }
        return (batts, ac ?? batteryOnAc);
    }

    /// <summary>Perfil de energia ativo: power-profiles-daemon (powerprofilesctl) ou, sem ele, o platform_profile do ACPI.</summary>
    private static (string? Raw, string? Text) LinuxPowerProfile()
    {
        string? raw = null;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powerprofilesctl", "get")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p != null)
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                if (p.WaitForExit(3000) && p.ExitCode == 0) raw = outTask.Result.Trim();
                else try { p.Kill(); } catch { }
            }
        }
        catch { /* sem power-profiles-daemon */ }
        if (string.IsNullOrEmpty(raw)) raw = SysText("/sys/firmware/acpi", "platform_profile");
        if (string.IsNullOrEmpty(raw)) return (null, null);
        string? friendly = raw switch
        {
            "performance" => L.T("Desempenho"),
            "balanced" => L.T("Equilibrado"),
            "power-saver" or "low-power" or "quiet" => L.T("Economia de energia"),
            _ => null,
        };
        return (raw, friendly != null ? $"{friendly} ({raw})" : raw);
    }

    private static List<DiskHealthCard> ReadLinux(IEnumerable<SensorRow>? sensors)
    {
        var cards = new List<DiskHealthCard>();
        var (batts, onAc) = ReadPowerSupply();
        int count = batts.Count;
        for (int i = 0; i < count; i++)
            cards.Add(BatteryCard(batts[i], i, count, onAc,
                L.T("O sistema não informou a capacidade de projeto ou a atual, então o desgaste não pôde ser calculado.")));

        var (raw, plan) = LinuxPowerProfile();
        var em = new List<KeyValuePair<string, string>>
        {
            new(L.T("Fonte de energia"), count == 0 ? L.T("Tomada (PC de mesa)") : onAc ? L.T("Tomada") : L.T("Bateria")),
        };
        if (plan != null) em.Add(new(L.T("Perfil de energia"), plan));
        AddPowerSensors(em, sensors);
        string advice = raw != null && raw != "performance"
            ? " " + L.T("Para jogos e benchmarks, o perfil Desempenho (powerprofilesctl set performance) evita que o PC diminua o clock.") : "";
        cards.Add(new DiskHealthCard
        {
            Title = L.T("Energia"),
            Meta = count == 0 ? L.T("Nenhuma bateria detectada") : L.T("Fonte, plano e consumo"),
            Verdict = DiskVerdict.Good, Label = L.T("EM USO"),
            Reasons = (plan != null ? L.F("Perfil de energia ativo: {0}.", plan) : L.T("Perfil de energia não identificado.")) + advice
                      + (count == 0 ? " " + L.T("O consumo da fonte (PSU) não é medido pelo sistema; os valores abaixo são dos sensores de CPU e GPU.") : ""),
            Metrics = em,
        });
        return cards;
    }
}
