using System.Globalization;
using System.Text;

namespace PhantomOverlay.DiskInfo;

/// <summary>Ponto de entrada da tela Disk Info: lê todos os discos físicos (Windows ou Linux) e monta o relatório em texto.</summary>
public static class DiskInfoReader
{
    /// <summary>Leitura completa (lenta: chame fora da thread da interface). sensors = Hub.Monitor.Rows (opcional).</summary>
    public static DiskInfoSnapshot ReadAll(IEnumerable<SensorRow>? sensors = null)
    {
        if (OperatingSystem.IsWindows()) return WinDiskReader.Read(sensors);
        if (OperatingSystem.IsLinux()) return LinuxDiskReader.Read();
        return new DiskInfoSnapshot { Note = L.T("Sistema não suportado para leitura S.M.A.R.T.") };
    }

    /// <summary>Linux: relê todos os discos como administrador (pkexec smartctl; pede a senha uma vez). Lento: fora da thread da interface.</summary>
    public static DiskInfoSnapshot ReadAllElevated()
        => OperatingSystem.IsLinux() ? LinuxDiskReader.ReadElevated() : throw new PlatformNotSupportedException();

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Cultura dos números mostrados: pt-BR em português; nos outros idiomas, a do sistema (como L.F).</summary>
    public static CultureInfo Culture => L.Active ? CultureInfo.CurrentCulture : PtBr;

    private static CultureInfo Pt => Culture;

    public static string Capacity(long bytes) => bytes > 0 ? SmartParser.FormatBytes(bytes) : "—";

    public static string Bytes(double? b) => b is double v && v > 0 ? SmartParser.FormatBytes(v) : "—";

    public static string Hours(long? h) => h is long v ? string.Format(Pt, L.T("{0:N0} h ({1:N0} dias)"), v, v / 24.0) : "—";

    public static string Rotation(DriveReport d) => d.IsSsd == true ? L.T("SSD (sem partes móveis)") : d.Rpm is int rpm ? $"{rpm.ToString("N0", Pt)} RPM" : d.IsSsd == false ? "HDD" : "—";

    public static string Transfer(DriveReport d)
    {
        if (d.TransferCurrent == null && d.TransferSupported == null) return "—";
        if (d.TransferSupported == null || d.TransferCurrent == d.TransferSupported) return d.TransferCurrent ?? d.TransferSupported!;
        return L.F("{0} (suporta {1})", d.TransferCurrent ?? "?", d.TransferSupported);
    }

    public static string Temp(double? t) => t is double ? Units.FormatTemp(t) : "—";

    public static string FeaturesText(DriveReport d)
        => d.Features.Count == 0 ? "—"
           : string.Join(", ", d.Features.Where(f => f.Supported == true).Select(f => L.T(f.Name) + (f.Enabled == false ? L.T(" (desligado)") : "")));

    /// <summary>
    /// Rótulo de campo traduzido (relatório e tela). Palavras com outro sentido em outras telas usam chave própria:
    /// "Padrão" é a norma do disco (ATA/NVMe) e "Unidades" são as letras de unidade.
    /// </summary>
    public static string Label(string k) => !L.Active ? k : k switch
    {
        "Padrão" => L.T("Padrão (norma do disco)"),
        "Unidades" => L.T("Unidades (letras)"),
        _ => L.T(k),
    };

    /// <summary>Barramento e protocolo ("NVMe", "USB · ATA"), traduzidos para mostrar.</summary>
    public static string InterfaceText(DriveReport d)
        => string.Join(" · ", new[] { d.Interface, d.Protocol != d.Interface ? d.Protocol : "" }.Where(x => x.Length > 0).Select(L.T));

    /// <summary>De onde vieram os dados, traduzido para mostrar (a lista guarda o texto original para comparações).</summary>
    public static string SourcesText(DriveReport d) => string.Join(", ", d.Sources.Distinct().Select(L.T));

    /// <summary>Relatório em texto (área de transferência). Série mascarada a menos que showSerial.</summary>
    public static string Report(DiskInfoSnapshot snap, bool showSerial, string appVersion = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($" PhantomOverlay · Disk Info {appVersion}".TrimEnd());
        sb.AppendLine($" {snap.At:dd/MM/yyyy HH:mm:ss} · {Environment.MachineName} · {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}" +
                      (snap.Elevated ? L.T(" · administrador") : L.T(" · sem administrador")));
        sb.AppendLine("------------------------------------------------------------");
        if (!string.IsNullOrEmpty(snap.Note)) { sb.AppendLine(); sb.AppendLine(" " + L.T("Obs.:") + " " + snap.Note); }

        foreach (var d in snap.Drives)
        {
            sb.AppendLine();
            sb.AppendLine($"== ({d.Index + 1}) {d.Model} ==");
            void Line(string k, string? v) { if (!string.IsNullOrEmpty(v) && v != "—") sb.AppendLine($"  {Label(k),-26}: {v}"); }
            Line("Dispositivo", d.Device);
            Line("Firmware", d.Firmware);
            Line("Número de série", showSerial ? d.Serial : d.MaskedSerial);
            Line("Interface", InterfaceText(d));
            Line("Modo de transferência", Transfer(d));
            Line("Padrão", d.Standard);
            Line("Unidades", string.Join(" ", d.Mounts));
            Line("Capacidade", Capacity(d.CapacityBytes));
            Line("Rotação", Rotation(d));
            Line("Buffer", d.BufferBytes is long bb ? SmartParser.FormatBytes(bb) : null);
            Line("Recursos", FeaturesText(d));
            Line("Horas ligado", Hours(d.PowerOnHours));
            Line("Vezes ligado", d.PowerOnCount?.ToString("N0", Pt));
            Line("Leituras do host", Bytes(d.HostReadsBytes));
            Line("Gravações do host", Bytes(d.HostWritesBytes));
            Line("Gravações na NAND", Bytes(d.NandWritesBytes));
            Line("Temperatura", Temp(d.Temperature) + (d.TempWarning != null || d.TempCritical != null
                ? L.F(" (aviso {0}, crítico {1})", Temp(d.TempWarning), Temp(d.TempCritical)) : ""));
            Line("Saúde", HealthText.Of(d.Status) + (d.HealthPercent is int hp ? $" ({hp}%)" : ""));
            Line("Motivo", string.Join(" ", d.Reasons));
            Line("Fonte dos dados", SourcesText(d));
            foreach (var n in d.Notes) Line("Obs.", n);

            if (d.Attributes.Count > 0)
            {
                sb.AppendLine();
                if (d.IsNvme)
                {
                    sb.AppendLine("  " + L.T("ID  Estado        Valor bruto                       Atributo"));
                    foreach (var a in d.Attributes)
                        sb.AppendLine($"  {a.IdHex}  {a.StatusText,-12}  {a.RawHex,-32}  {a.Name}" + (a.Friendly != null ? $" ({a.Friendly})" : ""));
                }
                else
                {
                    sb.AppendLine("  " + L.T("ID  Estado        Atual  Pior  Limite  Bruto (hex)    Atributo"));
                    foreach (var a in d.Attributes)
                        sb.AppendLine($"  {a.IdHex}  {a.StatusText,-12}  {a.CurrentText,5}  {a.WorstText,4}  {a.ThresholdText,6}  {a.RawHex,-13}  {a.Name}");
                }
            }
        }
        return sb.ToString();
    }
}
