using System.Globalization;
using System.Text;

namespace PhantomOverlay.DiskMark;

/// <summary>Resumo em texto (área de transferência e histórico).</summary>
public static class DiskMarkText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Texto completo: cabeçalho próprio + linhas de leitura/escrita em MB/s, IOPS e latência.</summary>
    public static string Summary(DmRun run, string target, string diskModel, string appVersion = "")
    {
        var o = run.Options;
        var sb = new StringBuilder();
        sb.AppendLine("------------------------------------------------------------------------------");
        sb.AppendLine($" PhantomOverlay · Disk Mark {appVersion}".TrimEnd());
        sb.AppendLine("------------------------------------------------------------------------------");
        sb.AppendLine(" " + L.T("* MB/s = 1.000.000 bytes/s · E/S sem cache, fila assíncrona real"));
        sb.AppendLine();
        void Block(string title, Func<DmResult, DmMeasure?> pick)
        {
            sb.AppendLine($"[{title}]");
            foreach (var r in run.Results)
            {
                if (pick(r) is not { } m) continue;
                sb.AppendLine(string.Format(Inv, "  {0,-8} {1,-9}: {2,10:0.000} MB/s [{3,10:0.0} IOPS] <{4,10:0.00} us>",
                                            r.Test.Name, $"({r.Test.QueueText})", m.MBps, m.Iops, m.LatencyUs));
            }
            sb.AppendLine();
        }
        Block(L.T("Leitura"), r => r.Read);
        Block(L.T("Escrita"), r => r.Write);
        sb.AppendLine("  " + L.F("Perfil: {0}", L.T(run.ProfileName)));
        sb.AppendLine("  " + L.F("Teste: {0} (x{1}) · {2:0} s por passada · intervalo {3:0} s", DiskMarkRunner.SizeText(o.SizeBytes), o.Passes, o.MeasureSeconds, o.IntervalSeconds));
        sb.AppendLine("  " + L.F("Dados: {0}", o.ZeroFill ? L.T("zerados") : L.T("aleatórios")));
        sb.AppendLine("  " + L.F("Destino: {0}", target) + (string.IsNullOrEmpty(diskModel) ? "" : $" · {diskModel}"));
        sb.AppendLine("  " + L.F("Data: {0:dd/MM/yyyy HH:mm:ss}", run.At));
        sb.AppendLine("  " + L.F("Sistema: {0}", RuntimeInfo()));
        if (!run.DirectIo || run.Note != null) sb.AppendLine("  " + L.F("Obs.: {0}", run.Note));
        if (run.Cancelled) sb.AppendLine("  " + L.T("Obs.: teste interrompido; os números são parciais."));
        return sb.ToString();
    }

    private static string RuntimeInfo()
    {
        try { return System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim(); }
        catch { return Environment.OSVersion.ToString(); }
    }

    /// <summary>
    /// Linha do histórico (gravada em português por OneLine) no idioma da tela: "L x / E y" e o nome do perfil.
    /// </summary>
    public static string LocalizeLine(string line)
    {
        if (!L.Active || string.IsNullOrEmpty(line)) return line;
        line = System.Text.RegularExpressions.Regex.Replace(line, @"(?<=Q\d+T\d+ )L (\S+) / E (\S+)",
            m => L.F("L {0} / E {1}", m.Groups[1].Value, m.Groups[2].Value));
        int cut = line.LastIndexOf(" · ", StringComparison.Ordinal);
        if (cut >= 0)
        {
            string last = line[(cut + 3)..];
            if (DmProfiles.All.Any(p => p.Name == last)) line = line[..(cut + 3)] + L.T(last);
        }
        return line;
    }

    /// <summary>Uma linha para o histórico (Settings.BenchRecords, Test = "diskmark"). Fica em português (LocalizeLine ao mostrar).</summary>
    public static string OneLine(DmRun run, string target)
    {
        var parts = new List<string> { target };
        foreach (var r in run.Results)
        {
            if (r.Read == null && r.Write == null) continue;
            string rd = r.Read != null ? r.Read.MBps.ToString(r.Read.MBps >= 100 ? "0" : "0.0", Inv) : "—";
            string wr = r.Write != null ? r.Write.MBps.ToString(r.Write.MBps >= 100 ? "0" : "0.0", Inv) : "—";
            parts.Add($"{r.Test.Full} L {rd} / E {wr}");
        }
        parts.Add($"MB/s · {DiskMarkRunner.SizeText(run.Options.SizeBytes)}×{run.Options.Passes} · {run.ProfileName}");
        return string.Join(" · ", parts);
    }

    /// <summary>Nota do histórico: leitura sequencial do primeiro teste (MB/s).</summary>
    public static double Score(DmRun run) => run.Results.FirstOrDefault(r => r.Read != null)?.Read?.MBps
                                              ?? run.Results.FirstOrDefault(r => r.Write != null)?.Write?.MBps ?? 0;
}
