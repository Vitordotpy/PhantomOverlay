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
        return new DiskInfoSnapshot { Note = "Sistema não suportado para leitura S.M.A.R.T." };
    }

    private static readonly CultureInfo Pt = CultureInfo.GetCultureInfo("pt-BR");

    public static string Capacity(long bytes) => bytes > 0 ? SmartParser.FormatBytes(bytes) : "—";

    public static string Bytes(double? b) => b is double v && v > 0 ? SmartParser.FormatBytes(v) : "—";

    public static string Hours(long? h) => h is long v ? $"{v.ToString("N0", Pt)} h ({(v / 24.0).ToString("N0", Pt)} dias)" : "—";

    public static string Rotation(DriveReport d) => d.IsSsd == true ? "SSD (sem partes móveis)" : d.Rpm is int rpm ? $"{rpm.ToString("N0", Pt)} RPM" : d.IsSsd == false ? "HDD" : "—";

    public static string Transfer(DriveReport d)
    {
        if (d.TransferCurrent == null && d.TransferSupported == null) return "—";
        if (d.TransferSupported == null || d.TransferCurrent == d.TransferSupported) return d.TransferCurrent ?? d.TransferSupported!;
        return $"{d.TransferCurrent ?? "?"} (suporta {d.TransferSupported})";
    }

    public static string Temp(double? t) => t is double v ? $"{v.ToString("0", Pt)} °C" : "—";

    public static string FeaturesText(DriveReport d)
        => d.Features.Count == 0 ? "—"
           : string.Join(", ", d.Features.Where(f => f.Supported == true).Select(f => f.Name + (f.Enabled == false ? " (desligado)" : "")));

    /// <summary>Relatório em texto (área de transferência). Série mascarada a menos que showSerial.</summary>
    public static string Report(DiskInfoSnapshot snap, bool showSerial, string appVersion = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($" PhantomOverlay · Disk Info {appVersion}".TrimEnd());
        sb.AppendLine($" {snap.At:dd/MM/yyyy HH:mm:ss} · {Environment.MachineName} · {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}" +
                      (snap.Elevated ? " · administrador" : " · sem administrador"));
        sb.AppendLine("------------------------------------------------------------");
        if (!string.IsNullOrEmpty(snap.Note)) { sb.AppendLine(); sb.AppendLine(" Obs.: " + snap.Note); }

        foreach (var d in snap.Drives)
        {
            sb.AppendLine();
            sb.AppendLine($"== ({d.Index + 1}) {d.Model} ==");
            void L(string k, string? v) { if (!string.IsNullOrEmpty(v) && v != "—") sb.AppendLine($"  {k,-26}: {v}"); }
            L("Dispositivo", d.Device);
            L("Firmware", d.Firmware);
            L("Número de série", showSerial ? d.Serial : d.MaskedSerial);
            L("Interface", string.Join(" · ", new[] { d.Interface, d.Protocol != d.Interface ? d.Protocol : "" }.Where(x => x.Length > 0)));
            L("Modo de transferência", Transfer(d));
            L("Padrão", d.Standard);
            L("Unidades", string.Join(" ", d.Mounts));
            L("Capacidade", Capacity(d.CapacityBytes));
            L("Rotação", Rotation(d));
            L("Buffer", d.BufferBytes is long bb ? SmartParser.FormatBytes(bb) : null);
            L("Recursos", FeaturesText(d));
            L("Horas ligado", Hours(d.PowerOnHours));
            L("Vezes ligado", d.PowerOnCount?.ToString("N0", Pt));
            L("Leituras do host", Bytes(d.HostReadsBytes));
            L("Gravações do host", Bytes(d.HostWritesBytes));
            L("Gravações na NAND", Bytes(d.NandWritesBytes));
            L("Temperatura", Temp(d.Temperature) + (d.TempWarning != null || d.TempCritical != null
                ? $" (aviso {Temp(d.TempWarning)}, crítico {Temp(d.TempCritical)})" : ""));
            L("Saúde", HealthText.Of(d.Status) + (d.HealthPercent is int hp ? $" ({hp}%)" : ""));
            L("Motivo", string.Join(" ", d.Reasons));
            L("Fonte dos dados", string.Join(", ", d.Sources.Distinct()));
            foreach (var n in d.Notes) L("Obs.", n);

            if (d.Attributes.Count > 0)
            {
                sb.AppendLine();
                if (d.IsNvme)
                {
                    sb.AppendLine("  ID  Estado        Valor bruto                       Atributo");
                    foreach (var a in d.Attributes)
                        sb.AppendLine($"  {a.IdHex}  {a.StatusText,-12}  {a.RawHex,-32}  {a.Name}" + (a.Friendly != null ? $" ({a.Friendly})" : ""));
                }
                else
                {
                    sb.AppendLine("  ID  Estado        Atual  Pior  Limite  Bruto (hex)    Atributo");
                    foreach (var a in d.Attributes)
                        sb.AppendLine($"  {a.IdHex}  {a.StatusText,-12}  {a.CurrentText,5}  {a.WorstText,4}  {a.ThresholdText,6}  {a.RawHex,-13}  {a.Name}");
                }
            }
        }
        return sb.ToString();
    }
}
