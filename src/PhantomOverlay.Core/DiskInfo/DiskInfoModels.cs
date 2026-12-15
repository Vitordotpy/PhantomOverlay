namespace PhantomOverlay.DiskInfo;

/// <summary>Estado de saúde de um disco ou de um atributo (mesma lógica do CrystalDiskInfo: Bom / Atenção / Ruim).</summary>
public enum HealthStatus { Good, Caution, Bad, Unknown }

public static class HealthText
{
    public static string Of(HealthStatus s) => s switch
    {
        HealthStatus.Good => L.T("Bom"),
        HealthStatus.Caution => L.T("Atenção"),
        HealthStatus.Bad => L.T("Ruim"),
        _ => L.T("Desconhecido"),
    };

    /// <summary>Pior dos dois estados (Desconhecido só vence Bom quando não há nada melhor).</summary>
    public static HealthStatus Worst(HealthStatus a, HealthStatus b)
    {
        static int Rank(HealthStatus s) => s switch { HealthStatus.Bad => 3, HealthStatus.Caution => 2, HealthStatus.Good => 1, _ => 0 };
        return Rank(a) >= Rank(b) ? a : b;
    }
}

/// <summary>Linha da tabela de atributos (ATA S.M.A.R.T. ou campo do log de saúde NVMe).</summary>
public sealed class SmartRow
{
    public int Id { get; init; }
    /// <summary>ID em hexadecimal ("05", "C2"); no NVMe é o número da linha.</summary>
    public string IdHex => Id.ToString("X2");
    public string Name { get; init; } = "";
    public int? Current { get; init; }
    public int? Worst { get; init; }
    public int? Threshold { get; init; }
    /// <summary>Valor bruto (48 bits no ATA, até 128 bits no NVMe).</summary>
    public UInt128 Raw { get; init; }
    /// <summary>Largura do bruto em bytes (6 no ATA) para o hexadecimal.</summary>
    public int RawBytes { get; init; } = 6;
    /// <summary>Texto amigável do bruto quando a unidade é conhecida ("38 °C", "1.234 h").</summary>
    public string? Friendly { get; init; }
    public HealthStatus Status { get; set; } = HealthStatus.Good;
    public bool PreFail { get; init; }

    public string CurrentText => Current?.ToString() ?? "";
    public string WorstText => Worst?.ToString() ?? "";
    public string ThresholdText => Threshold?.ToString() ?? "";
    /// <summary>Hexadecimal com 12 dígitos (como as tabelas ATA); campos NVMe maiores só crescem quando o valor precisa.</summary>
    public string RawHex => Raw.ToString("X" + (RawBytes > 6 && Raw < ((UInt128)1 << 48) ? 12 : Math.Min(32, RawBytes * 2)));
    public string RawDec => Raw.ToString("N0", DiskInfoReader.Culture);
    public string StatusText => HealthText.Of(Status);
    public bool IsBad => Status == HealthStatus.Bad;
    public bool IsCaution => Status == HealthStatus.Caution;
    public bool IsGood => Status == HealthStatus.Good;
    public bool IsUnknown => Status == HealthStatus.Unknown;
}

/// <summary>Recurso do disco: suportado e/ou ativado (null = não informado).</summary>
public sealed record DriveFeature(string Name, bool? Supported, bool? Enabled = null, string? Tip = null)
{
    public bool Active => Supported == true && Enabled != false;
}

/// <summary>Tudo o que foi lido de um disco físico.</summary>
public sealed class DriveReport
{
    public int Index { get; set; }
    /// <summary>\\.\PhysicalDrive0 (Windows) ou /dev/sda (Linux).</summary>
    public string Device { get; set; } = "";
    public string Model { get; set; } = "";
    public string Firmware { get; set; } = "";
    public string Serial { get; set; } = "";
    /// <summary>Barramento/interface: SATA, NVMe, USB, SAS, SCSI...</summary>
    public string Interface { get; set; } = "";
    /// <summary>Protocolo dos comandos de saúde: ATA, NVMe, SCSI.</summary>
    public string Protocol { get; set; } = "";
    public string? TransferCurrent { get; set; }
    public string? TransferSupported { get; set; }
    public string? Standard { get; set; }
    public List<string> Mounts { get; } = new();
    public long CapacityBytes { get; set; }
    public bool? IsSsd { get; set; }
    public int? Rpm { get; set; }
    public long? BufferBytes { get; set; }
    public List<DriveFeature> Features { get; } = new();
    public long? PowerOnHours { get; set; }
    public long? PowerOnCount { get; set; }
    public double? HostReadsBytes { get; set; }
    public double? HostWritesBytes { get; set; }
    public double? NandWritesBytes { get; set; }
    public double? Temperature { get; set; }
    public double? TempWarning { get; set; }
    public double? TempCritical { get; set; }
    public int? HealthPercent { get; set; }
    public HealthStatus Status { get; set; } = HealthStatus.Unknown;
    public List<string> Reasons { get; } = new();
    public List<SmartRow> Attributes { get; } = new();
    /// <summary>Atributos vieram (true) ou só a identificação.</summary>
    public bool SmartRead { get; set; }
    /// <summary>Resultado do autodiagnóstico geral do disco (smartctl: smart_status.passed); null = não informado.</summary>
    public bool? SmartPassed { get; set; }
    public bool IsNvme => Protocol == "NVMe";
    /// <summary>De onde vieram os dados (ATA pass-through, NVMe IOCTL, WMI, smartctl...).</summary>
    public List<string> Sources { get; } = new();
    /// <summary>Avisos técnicos da leitura (o que falhou e por quê).</summary>
    public List<string> Notes { get; } = new();

    /// <summary>Chave estável para guardar preferências por disco (alerta de temperatura).</summary>
    public string Key
    {
        get
        {
            string basis = Serial.Length > 0 ? Model + "|" + Serial : Model + "|" + Index;
            uint h = 2166136261;
            foreach (char c in basis) { h ^= c; h *= 16777619; }
            return h.ToString("X8");
        }
    }

    public string MaskedSerial => Mask(Serial);

    public static string Mask(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= 4) return new string('•', s.Length);
        return new string('•', s.Length - 4) + s[^4..];
    }
}

/// <summary>Resultado de uma leitura completa.</summary>
public sealed class DiskInfoSnapshot
{
    public List<DriveReport> Drives { get; } = new();
    public bool Elevated { get; set; }
    /// <summary>Observação geral (falta de administrador/root, smartctl ausente...).</summary>
    public string? Note { get; set; }
    /// <summary>Linux: a leitura sem root não trouxe os atributos e dá para reler como administrador (pkexec smartctl).</summary>
    public bool CanElevate { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
}
