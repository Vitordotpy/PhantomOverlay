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
        sb.AppendLine(" * MB/s = 1.000.000 bytes/s · E/S sem cache, fila assíncrona real");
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
        Block("Leitura", r => r.Read);
        Block("Escrita", r => r.Write);
        sb.AppendLine($"  Perfil: {run.ProfileName}");
        sb.AppendLine($"  Teste: {DiskMarkRunner.SizeText(o.SizeBytes)} (x{o.Passes}) · {o.MeasureSeconds:0} s por passada · intervalo {o.IntervalSeconds:0} s");
        sb.AppendLine($"  Dados: {(o.ZeroFill ? "zerados" : "aleatórios")}");
        sb.AppendLine($"  Destino: {target}" + (string.IsNullOrEmpty(diskModel) ? "" : $" · {diskModel}"));
        sb.AppendLine($"  Data: {run.At:dd/MM/yyyy HH:mm:ss}");
        sb.AppendLine($"  Sistema: {RuntimeInfo()}");
        if (!run.DirectIo || run.Note != null) sb.AppendLine($"  Obs.: {run.Note}");
        if (run.Cancelled) sb.AppendLine("  Obs.: teste interrompido; os números são parciais.");
        return sb.ToString();
    }

    private static string RuntimeInfo()
    {
        try { return System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim(); }
        catch { return Environment.OSVersion.ToString(); }
    }

    /// <summary>Uma linha para o histórico (Settings.BenchRecords, Test = "diskmark").</summary>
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
