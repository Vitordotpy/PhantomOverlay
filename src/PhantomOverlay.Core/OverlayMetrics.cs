namespace PhantomOverlay;

/// <summary>Item que pode aparecer no overlay. Group: "FPS", "GPU", "VRAM", "CPU", "RAM" ou "Outros".</summary>
public sealed record OverlayMetric(string Key, string Group, string Label, bool Default);

/// <summary>Um valor dentro de uma linha do overlay (ex.: "65 °C" da GPU). Value = número usado para colorir pelos limites.</summary>
public sealed record OverlaySegment(string Key, string Text, double? Value);

/// <summary>Linha do overlay já pronta para mostrar (ex.: "GPU" · 98%  65 °C  2790 MHz).</summary>
/// <summary>Key = chave da cor do rótulo (OverlayStyle.Labels) quando o texto mostrado é traduzido (ex.: "DISCO").</summary>
public sealed record OverlayLine(string Label, IReadOnlyList<OverlaySegment> Parts, string? Key = null)
{
    public string Value => string.Join("  ", Parts.Select(p => p.Text));
}

/// <summary>
/// Cor e limites de um item. Color = cor normal (null = cor padrão dos valores). Warn/Crit = a partir de quanto o valor fica
/// "atenção"/"crítico" (null = sem limite). Para FPS e 1% low, menor é pior (LowerIsWorse em OverlayMetrics.Rules).
/// </summary>
public sealed class OverlayColorRule
{
    public string? Color { get; set; }
    public double? Warn { get; set; }
    public double? Crit { get; set; }
}

/// <summary>Limites sugeridos de um item que tem valor numérico.</summary>
public sealed record OverlayRuleInfo(string Key, string Unit, double? Warn, double? Crit, bool LowerIsWorse = false);

public enum OverlayLevel { Normal, Warn, Crit }

/// <summary>Catálogo do que o overlay pode mostrar, na ordem em que aparece.</summary>
public static class OverlayMetrics
{
    public static readonly OverlayMetric[] All =
    {
        new("fps", "FPS", "FPS", true),
        new("frametime", "FPS", "Frametime (ms)", true),
        new("low1", "FPS", "1% low", true),
        new("graph", "FPS", "Gráfico de frametime", true),

        new("gpu_load", "GPU", "Uso", true),
        new("gpu_temp", "GPU", "Temperatura", true),
        new("gpu_hotspot", "GPU", "Hotspot", false),
        new("gpu_clock", "GPU", "Clock do núcleo", true),
        new("gpu_memclock", "GPU", "Clock da memória", false),
        new("gpu_power", "GPU", "Consumo", true),
        new("gpu_volt", "GPU", "Tensão do núcleo", false),
        new("gpu_fan", "GPU", "Ventoinha", false),
        new("gpu_perfcap", "GPU", "Limitador (NVIDIA)", false),

        new("vram_used", "VRAM", "Usada (GB)", true),
        new("vram_pct", "VRAM", "Uso (%)", false),
        new("vram_temp", "VRAM", "Temperatura", false),

        new("cpu_load", "CPU", "Uso total", true),
        new("cpu_maxcore", "CPU", "Núcleo mais ocupado", false),
        new("cpu_temp", "CPU", "Temperatura", true),
        new("cpu_clock", "CPU", "Clock (núcleos ativos)", true),
        new("cpu_clockmax", "CPU", "Clock máximo (núcleo)", false),
        new("cpu_power", "CPU", "Consumo", true),

        new("ram_used", "RAM", "Usada (GB)", true),
        new("ram_pct", "RAM", "Uso (%)", false),

        new("disk_active", "Disco", "Uso (tempo ativo)", false),
        new("disk_read", "Disco", "Leitura (MB/s)", false),
        new("disk_write", "Disco", "Escrita (MB/s)", false),

        new("game", "Outros", "Nome do jogo", true),
        new("clock", "Outros", "Hora", false),
    };

    public static HashSet<string> Defaults() => All.Where(m => m.Default).Select(m => m.Key).ToHashSet();

    /// <summary>Itens com valor numérico que dá para colorir, com limites sugeridos.</summary>
    public static readonly OverlayRuleInfo[] Rules =
    {
        new("fps", "FPS", 60, 30, LowerIsWorse: true),
        new("low1", "FPS", 45, 25, LowerIsWorse: true),
        new("frametime", "ms", 20, 33),
        new("gpu_load", "%", null, null),
        new("gpu_temp", "°C", 75, 85),
        new("gpu_hotspot", "°C", 90, 100),
        new("gpu_clock", "MHz", null, null),
        new("gpu_power", "W", null, null),
        new("gpu_fan", "", null, null),
        new("vram_pct", "%", 85, 95),
        new("vram_temp", "°C", 90, 100),
        new("cpu_load", "%", 85, 95),
        new("cpu_maxcore", "%", 95, 100),
        new("cpu_temp", "°C", 80, 90),
        new("cpu_clock", "GHz", null, null),
        new("cpu_power", "W", null, null),
        new("ram_pct", "%", 85, 95),
        new("disk_active", "%", 80, 95),
        new("disk_read", "MB/s", null, null),
        new("disk_write", "MB/s", null, null),
    };

    public static OverlayRuleInfo? RuleInfo(string key) => Rules.FirstOrDefault(r => r.Key == key);

    /// <summary>Nome do item no idioma da interface (os rótulos de All ficam em português e são traduzidos aqui).</summary>
    public static string LabelOf(string key)
    {
        var m = All.FirstOrDefault(x => x.Key == key);
        return m == null ? key : m.Group is "FPS" or "Outros" ? L.T(m.Label) : $"{L.T(m.Group)} · {L.T(m.Label)}";
    }

    /// <summary>Unidade mostrada para os limites: "°C" vira "°F" se o usuário escolheu Fahrenheit (os limites ficam guardados em °C).</summary>
    public static string ShownUnit(OverlayRuleInfo info) => info.Unit == "°C" ? Units.TempUnit : info.Unit;

    /// <summary>Nível do valor pelos limites do usuário (ou os sugeridos).</summary>
    public static OverlayLevel Level(string key, double? value, IReadOnlyDictionary<string, OverlayColorRule> user)
    {
        if (value is not double v) return OverlayLevel.Normal;
        var info = RuleInfo(key);
        if (info == null) return OverlayLevel.Normal;
        user.TryGetValue(key, out var r);
        double? warn = r != null ? r.Warn : info.Warn;
        double? crit = r != null ? r.Crit : info.Crit;
        bool Hit(double? limit) => limit is double l && (info.LowerIsWorse ? v <= l : v >= l);
        if (Hit(crit)) return OverlayLevel.Crit;
        if (Hit(warn)) return OverlayLevel.Warn;
        return OverlayLevel.Normal;
    }
}
