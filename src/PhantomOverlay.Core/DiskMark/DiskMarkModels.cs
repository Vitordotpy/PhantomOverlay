using System.Globalization;

namespace PhantomOverlay.DiskMark;

/// <summary>Um teste: sequencial ou aleatório, tamanho do bloco, fila (requisições pendentes por thread) e threads.</summary>
public sealed record DmTest(bool Sequential, int BlockBytes, int Queue, int Threads)
{
    public string BlockText => BlockBytes >= 1 << 20 ? $"{BlockBytes >> 20}M" : $"{BlockBytes >> 10}K";
    /// <summary>"SEQ1M", "RND4K".</summary>
    public string Name => (Sequential ? "SEQ" : "RND") + BlockText;
    /// <summary>"Q8T1".</summary>
    public string QueueText => $"Q{Queue}T{Threads}";
    public string Full => $"{Name} {QueueText}";

    public static DmTest Seq(int kib, int q, int t) => new(true, kib * 1024, q, t);
    public static DmTest Rnd(int kib, int q, int t) => new(false, kib * 1024, q, t);
}

/// <summary>Nome e descrição ficam em português (o nome vai para o histórico); traduza ao mostrar com L.T.</summary>
public sealed record DmProfile(string Name, string Description, DmTest[] Tests);

public static class DmProfiles
{
    public static readonly DmProfile[] All =
    {
        new("Padrão", "Sequencial 1 MiB (fila 8 e fila 1) e aleatório 4 KiB (fila 32 × 16 threads e fila 1).", new[]
        {
            DmTest.Seq(1024, 8, 1), DmTest.Seq(1024, 1, 1), DmTest.Rnd(4, 32, 16), DmTest.Rnd(4, 1, 1),
        }),
        new("Desempenho NVMe", "Filas longas para SSDs NVMe: sequencial 1 MiB Q8 e 128 KiB Q32, aleatório 4 KiB Q32×16 e Q1.", new[]
        {
            DmTest.Seq(1024, 8, 1), DmTest.Seq(128, 32, 1), DmTest.Rnd(4, 32, 16), DmTest.Rnd(4, 1, 1),
        }),
        new("Real", "Uso do dia a dia: uma requisição por vez (sequencial 1 MiB e aleatório 4 KiB).", new[]
        {
            DmTest.Seq(1024, 1, 1), DmTest.Rnd(4, 1, 1),
        }),
        new("Pico", "Máximo que o disco entrega: sequencial 1 MiB Q8 e aleatório 4 KiB Q32×16.", new[]
        {
            DmTest.Seq(1024, 8, 1), DmTest.Rnd(4, 32, 16),
        }),
    };
}

/// <summary>Unidade de exibição dos resultados.</summary>
public enum DmUnit { MBps, GBps, Iops, LatencyUs }

public sealed class DmOptions
{
    /// <summary>Pasta onde o arquivo temporário é criado (ex.: "C:\" ou "/home/user").</summary>
    public string Folder { get; set; } = "";
    public long SizeBytes { get; set; } = 1L << 30;
    public int Passes { get; set; } = 5;
    /// <summary>Duração de cada passada (s).</summary>
    public double MeasureSeconds { get; set; } = 5;
    /// <summary>Pausa entre os testes (s), para o disco esfriar e esvaziar o cache SLC.</summary>
    public double IntervalSeconds { get; set; } = 5;
    /// <summary>true = dados zerados (comprimíveis); false = aleatórios (como os dados reais).</summary>
    public bool ZeroFill { get; set; }
    public bool Read { get; set; } = true;
    public bool Write { get; set; } = true;
}

/// <summary>Melhor passada de leitura e de escrita de um teste.</summary>
public sealed class DmResult
{
    public required DmTest Test { get; init; }
    public DmMeasure? Read { get; set; }
    public DmMeasure? Write { get; set; }
}

/// <summary>Uma medição: bytes/s, operações/s e latência média por operação.</summary>
public sealed record DmMeasure(double BytesPerSec, double Iops, double LatencyUs)
{
    public double MBps => BytesPerSec / 1e6;

    public double Value(DmUnit u) => u switch
    {
        DmUnit.MBps => BytesPerSec / 1e6,
        DmUnit.GBps => BytesPerSec / 1e9,
        DmUnit.Iops => Iops,
        _ => LatencyUs,
    };

    public string Text(DmUnit u) => Format(Value(u), u);

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Cultura dos números mostrados: pt-BR em português; nos outros idiomas, a do sistema (como L.F).</summary>
    public static CultureInfo Culture => L.Active ? CultureInfo.CurrentCulture : PtBr;

    private static CultureInfo Pt => Culture;

    public static string Format(double v, DmUnit u) => u switch
    {
        DmUnit.MBps => v.ToString(v >= 1000 ? "N0" : "N2", Pt),
        DmUnit.GBps => v.ToString("N3", Pt),
        DmUnit.Iops => v.ToString("N0", Pt),
        _ => v.ToString(v >= 1000 ? "N0" : "N1", Pt),
    };

    public static string UnitText(DmUnit u) => u switch
    {
        DmUnit.MBps => "MB/s", DmUnit.GBps => "GB/s", DmUnit.Iops => "IOPS", _ => "μs",
    };
}

/// <summary>Progresso para a tela.</summary>
public sealed record DmProgress(string Phase, double Fraction, DmTest? Test = null, bool? Write = null, int Pass = 0);
