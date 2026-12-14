using System.Management;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay;

/// <summary>
/// Bateria (desgaste, ciclos, carga) e energia (fonte, plano, consumo dos sensores). Lê o WMI do Windows; nada é alterado.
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

    public static List<DiskHealthCard> Read(IEnumerable<SensorRow>? sensors = null)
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

            double? wear = design is > 0 && fullCap is > 0 ? Math.Max(0, 100.0 * (1 - (double)fullCap.Value / design.Value)) : null;
            var reasons = new List<string>();
            var verdict = DiskVerdict.Good;
            string label = L.T("SAUDÁVEL");
            if (wear == null) { verdict = DiskVerdict.Unknown; label = L.T("SEM DADOS"); reasons.Add(L.T("O Windows não informou a capacidade de projeto ou a atual, então o desgaste não pôde ser calculado.")); }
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
            Add(L.T("Estado"), Status(bstat) is var s1 && s1 != "—" ? s1 : (charging ? L.T("Carregando") : discharging ? L.T("Descarregando") : null));
            long? run = Num(w, "EstimatedRunTime");
            if (run is > 0 and < 71582788 && !onAc) Add(L.T("Autonomia estimada"), $"{run / 60}h {run % 60:00}min");
            Add(L.T("Capacidade de projeto"), design != null ? $"{design / 1000.0:0.0} Wh" : null);
            Add(L.T("Capacidade máxima atual"), fullCap != null ? $"{fullCap / 1000.0:0.0} Wh" : null);
            Add(L.T("Desgaste"), wear != null ? $"{wear:0.0}%" : null);
            Add(L.T("Ciclos de carga"), cycles?.ToString());
            long? volt = Num(lv, "Voltage");
            if (volt is > 0) Add(L.T("Tensão"), $"{volt / 1000.0:0.00} V");
            long? cr = Num(lv, "ChargeRate"), dr = Num(lv, "DischargeRate");
            if (charging && cr is > 0) Add(L.T("Potência de carga"), $"{cr / 1000.0:0.0} W");
            if (discharging && dr is > 0) Add(L.T("Consumo atual"), $"{dr / 1000.0:0.0} W");
            Add(L.T("Fabricante"), S(st, "ManufactureName"));
            Add(L.T("Modelo"), S(st, "DeviceName") ?? S(w, "Name"));
            Add(L.T("Química"), Chemistry(Num(w, "Chemistry")) is var ch && ch != "—" ? ch : null);

            cards.Add(new DiskHealthCard
            {
                Title = count > 1 ? L.F("Bateria {0}", i + 1) : L.T("Bateria"),
                Meta = (S(st, "ManufactureName") ?? "") + (pct != null ? " · " + L.F("{0}% de carga", pct) : ""),
                Verdict = verdict, Label = label,
                Reasons = string.Join(" ", reasons),
                Metrics = m,
            });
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
        if (sensors != null)
            foreach (var s in sensors.Where(x => x.Type == SensorType.Power && x.RawValue.GetValueOrDefault() > 0).Take(6))
                em.Add(new($"{s.Hardware} · {s.Name}", s.Value));
        string advice = plan != null && !plan.Contains("alto", StringComparison.OrdinalIgnoreCase) && !plan.Contains("high", StringComparison.OrdinalIgnoreCase)
            && !plan.Contains("máximo", StringComparison.OrdinalIgnoreCase) && !plan.Contains("ultimate", StringComparison.OrdinalIgnoreCase)
            ? " " + L.T("Para jogos e benchmarks, o plano Alto desempenho (aba OTIMIZAÇÃO) evita que o PC diminua o clock.") : "";
        cards.Add(new DiskHealthCard
        {
            Title = L.T("Energia"),
            Meta = count == 0 ? L.T("Nenhuma bateria detectada") : L.T("Fonte, plano e consumo"),
            Verdict = DiskVerdict.Good, Label = L.T("EM USO"),
            Reasons = (plan != null ? L.F("Plano de energia ativo: {0}.", plan) : L.T("Plano de energia não identificado.")) + advice
                      + (count == 0 ? " " + L.T("O consumo da fonte (PSU) não é medido pelo Windows; os valores abaixo são dos sensores de CPU e GPU.") : ""),
            Metrics = em,
        });
        return cards;
    }
}
