using System.Buffers.Binary;
using System.Text;

namespace PhantomOverlay.DiskInfo;

/// <summary>Dados do log de saúde NVMe (página 0x02), já decodificados. Também preenchido a partir do smartctl no Linux.</summary>
public sealed class NvmeHealth
{
    public byte CriticalWarning;
    public int TemperatureK;
    public byte AvailableSpare, SpareThreshold, PercentageUsed;
    public UInt128 DataUnitsRead, DataUnitsWritten, HostReads, HostWrites, BusyMinutes, PowerCycles, PowerOnHours,
                   UnsafeShutdowns, MediaErrors, ErrorLogEntries;
    public uint WarningTempMinutes, CriticalTempMinutes;
    public int[] SensorsK = Array.Empty<int>();

    public static NvmeHealth FromLog(byte[] b)
    {
        UInt128 U128(int o) => BinaryPrimitives.ReadUInt128LittleEndian(b.AsSpan(o, 16));
        var h = new NvmeHealth
        {
            CriticalWarning = b[0],
            TemperatureK = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(1, 2)),
            AvailableSpare = b[3],
            SpareThreshold = b[4],
            PercentageUsed = b[5],
            DataUnitsRead = U128(32),
            DataUnitsWritten = U128(48),
            HostReads = U128(64),
            HostWrites = U128(80),
            BusyMinutes = U128(96),
            PowerCycles = U128(112),
            PowerOnHours = U128(128),
            UnsafeShutdowns = U128(144),
            MediaErrors = U128(160),
            ErrorLogEntries = U128(176),
            WarningTempMinutes = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(192, 4)),
            CriticalTempMinutes = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(196, 4)),
        };
        var sensors = new List<int>();
        for (int i = 0; i < 8; i++)
        {
            int k = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(200 + i * 2, 2));
            if (k > 0) sensors.Add(k);
        }
        h.SensorsK = sensors.ToArray();
        return h;
    }
}

/// <summary>Decodifica IDENTIFY (ATA e NVMe), a tabela S.M.A.R.T. e calcula o estado de saúde como o CrystalDiskInfo.</summary>
public static class SmartParser
{
    // ======================= ATA IDENTIFY DEVICE =======================

    private static ushort W(byte[] id, int word) => (ushort)(id[word * 2] | (id[word * 2 + 1] << 8));
    private static bool Bit(ushort w, int bit) => (w & (1 << bit)) != 0;
    private static bool ValidWord(ushort w) => w != 0 && w != 0xFFFF;

    /// <summary>Texto ATA: cada palavra guarda dois caracteres com os bytes trocados.</summary>
    public static string AtaString(byte[] id, int firstWord, int words)
    {
        var sb = new StringBuilder(words * 2);
        for (int i = 0; i < words; i++)
        {
            ushort w = W(id, firstWord + i);
            sb.Append((char)(w >> 8)).Append((char)(w & 0xFF));
        }
        return Clean(sb.ToString());
    }

    public static string Clean(string s)
    {
        var chars = s.Where(c => c >= 0x20 && c < 0x7F).ToArray();
        return new string(chars).Trim();
    }

    public static void ParseAtaIdentify(byte[] id, DriveReport r)
    {
        if (id.Length < 512) return;
        string model = AtaString(id, 27, 20), serial = AtaString(id, 10, 10), fw = AtaString(id, 23, 4);
        if (model.Length > 0) r.Model = model;
        if (serial.Length > 0) r.Serial = serial;
        if (fw.Length > 0) r.Firmware = fw;
        if (string.IsNullOrEmpty(r.Protocol)) r.Protocol = "ATA";

        ushort w76 = W(id, 76), w77 = W(id, 77), w78 = W(id, 78), w79 = W(id, 79), w80 = W(id, 80);
        ushort w82 = W(id, 82), w83 = W(id, 83), w85 = W(id, 85), w86 = W(id, 86), w169 = W(id, 169), w217 = W(id, 217), w222 = W(id, 222);
        bool w83Valid = (w83 & 0xC000) == 0x4000;

        // Capacidade
        long sectors = w83Valid && Bit(w83, 10)
            ? (long)(W(id, 100) | ((ulong)W(id, 101) << 16) | ((ulong)W(id, 102) << 32) | ((ulong)W(id, 103) << 48))
            : W(id, 60) | ((long)W(id, 61) << 16);
        ushort w106 = W(id, 106);
        long logical = 512;
        if ((w106 & 0xC000) == 0x4000 && Bit(w106, 12))
        {
            long words = W(id, 117) | ((long)W(id, 118) << 16);
            if (words > 0) logical = words * 2;
        }
        if (sectors > 0 && r.CapacityBytes <= 0) r.CapacityBytes = sectors * logical;

        // Rotação: 1 = SSD (sem partes móveis); 0x0401..0xFFFE = RPM
        if (w217 == 1) { r.IsSsd = true; r.Rpm = null; }
        else if (w217 >= 0x0401 && w217 < 0xFFFF) { r.IsSsd = false; r.Rpm = w217; }

        // Buffer (palavra 21, obsoleta; só discos antigos informam)
        ushort w21 = W(id, 21);
        if (ValidWord(w21) && w21 < 0x8000) r.BufferBytes = w21 * 512L;

        // Interface e modo de transferência
        bool sata = ValidWord(w76);
        if (sata)
        {
            int max = Bit(w76, 3) ? 3 : Bit(w76, 2) ? 2 : Bit(w76, 1) ? 1 : 0;
            int cur = (w77 >> 1) & 0x7;
            if (max > 0) r.TransferSupported = SataGen(max);
            if (cur is >= 1 and <= 3) r.TransferCurrent = SataGen(cur);
            if (string.IsNullOrEmpty(r.Interface)) r.Interface = "SATA";
        }
        else
        {
            ushort w88 = W(id, 88);
            int sup = -1, sel = -1;
            for (int i = 0; i < 7; i++) { if (Bit(w88, i)) sup = i; if (Bit(w88, i + 8)) sel = i; }
            int[] speeds = { 16, 25, 33, 44, 66, 100, 133 };
            if (sup >= 0) r.TransferSupported = $"UDMA/{speeds[sup]}";
            if (sel >= 0) r.TransferCurrent = $"UDMA/{speeds[sel]}";
            if (string.IsNullOrEmpty(r.Interface)) r.Interface = "PATA";
        }

        // Padrão (ATA/ACS e versão SATA)
        string? ata = null;
        if (ValidWord(w80))
        {
            string[] names = { "", "", "", "", "ATA/ATAPI-4", "ATA/ATAPI-5", "ATA/ATAPI-6", "ATA/ATAPI-7", "ATA8-ACS", "ACS-2", "ACS-3", "ACS-4", "ACS-5" };
            for (int b = 12; b >= 4; b--) if (Bit(w80, b)) { ata = names[b]; break; }
        }
        string? sataVer = null;
        if (ValidWord(w222) && (w222 >> 12) == 1)
        {
            string[] names = { "ATA8-AST", "SATA 1.0a", "SATA II Ext", "SATA 2.5", "SATA 2.6", "SATA 3.0", "SATA 3.1", "SATA 3.2", "SATA 3.3", "SATA 3.4", "SATA 3.5" };
            for (int b = 10; b >= 0; b--) if (Bit(w222, b)) { sataVer = names[b]; break; }
        }
        var std = new[] { ata, sataVer }.Where(x => x != null).ToList();
        if (std.Count > 0) r.Standard = string.Join(" · ", std);

        // Recursos
        r.Features.Clear();
        r.Features.Add(new("S.M.A.R.T.", Bit(w82, 0), Bit(w85, 0), L.T("Autodiagnóstico do disco")));
        r.Features.Add(new("48-bit LBA", w83Valid && Bit(w83, 10), null, L.T("Endereçamento de discos acima de 128 GB")));
        r.Features.Add(new("NCQ", sata && Bit(w76, 8), null, L.T("Native Command Queuing: várias requisições em fila")));
        r.Features.Add(new("TRIM", ValidWord(w169) && Bit(w169, 0), null, L.T("Avisa o SSD sobre blocos apagados")));
        r.Features.Add(new("APM", w83Valid && Bit(w83, 3), Bit(w86, 3), L.T("Gerenciamento avançado de energia")));
        r.Features.Add(new("AAM", w83Valid && Bit(w83, 9), Bit(w86, 9), L.T("Gerenciamento acústico")));
        r.Features.Add(new("DevSleep", sata && ValidWord(w78) && Bit(w78, 8), ValidWord(w79) && Bit(w79, 8), L.T("Modo de sono profundo do SATA")));
        r.Features.Add(new("Cache de gravação", Bit(w82, 5), Bit(w85, 5), L.T("Cache volátil de gravação")));
    }

    public static string SataGen(int gen) => gen switch
    {
        1 => L.T("SATA I · 1,5 Gb/s"),
        2 => L.T("SATA II · 3,0 Gb/s"),
        3 => L.T("SATA III · 6,0 Gb/s"),
        _ => "SATA",
    };

    // ======================= ATA S.M.A.R.T. =======================

    /// <summary>Tabela de atributos (SMART READ DATA, 512 bytes) + limites (SMART READ THRESHOLDS, opcional).</summary>
    public static void ParseAtaSmart(byte[] data, byte[]? thresholds, DriveReport r)
    {
        if (data.Length < 362) return;
        var th = new Dictionary<int, int>();
        if (thresholds != null && thresholds.Length >= 362)
            for (int i = 0; i < 30; i++)
            {
                int o = 2 + i * 12;
                if (thresholds[o] != 0) th[thresholds[o]] = thresholds[o + 1];
            }

        r.Attributes.Clear();
        for (int i = 0; i < 30; i++)
        {
            int o = 2 + i * 12;
            int id = data[o];
            if (id == 0) continue;
            ushort flags = (ushort)(data[o + 1] | (data[o + 2] << 8));
            ulong raw = 0;
            for (int k = 5; k >= 0; k--) raw = (raw << 8) | data[o + 5 + k];
            r.Attributes.Add(new SmartRow
            {
                Id = id,
                Name = SmartNames.AtaName(id),
                Current = data[o + 3],
                Worst = data[o + 4],
                Threshold = th.TryGetValue(id, out int t) ? t : (thresholds != null ? 0 : null),
                Raw = raw,
                RawBytes = 6,
                PreFail = (flags & 1) != 0,
                Friendly = Friendly(id, raw),
            });
        }
        r.SmartRead = r.Attributes.Count > 0;
        DeriveFromAtaRows(r);
    }

    private static string? Friendly(int id, ulong raw) => id switch
    {
        0x09 => $"{raw & 0xFFFFFFFF:N0} h",
        0xC2 or 0xBE => (raw & 0xFF) is > 0 and < 128 ? Units.FormatTemp(raw & 0xFF) : null,
        _ => null,
    };

    /// <summary>Horas, ciclos, temperatura, total gravado e vida útil a partir dos atributos ATA (vale para Windows e smartctl).</summary>
    public static void DeriveFromAtaRows(DriveReport r)
    {
        SmartRow? A(int id) => r.Attributes.FirstOrDefault(a => a.Id == id);
        ulong Low32(SmartRow a) => (ulong)(a.Raw & 0xFFFFFFFF);

        if (A(0x09) is { } poh)
        {
            ulong h = Low32(poh);
            if (h > 1_000_000) h = (ulong)(poh.Raw & 0xFFFF); // alguns guardam minutos/ms nos bytes altos
            r.PowerOnHours = (long)h;
        }
        if (A(0x0C) is { } pc) r.PowerOnCount = (long)Low32(pc);

        foreach (int tid in new[] { 0xC2, 0xBE })
            if (A(tid) is { } t && (int)(t.Raw & 0xFF) is > 0 and < 128) { r.Temperature = (int)(t.Raw & 0xFF); break; }

        string m = r.Model.ToUpperInvariant();
        bool intel = m.StartsWith("INTEL");
        bool sandforce = m.Contains("KINGSTON") || m.Contains("SANDFORCE") || m.Contains("OCZ") || m.Contains("CORSAIR FORCE");
        const double GiB = 1024.0 * 1024 * 1024;
        double unit = intel ? 32.0 * 1024 * 1024 : sandforce ? GiB : 512.0;
        // Vários controladores (Phison, Silicon Motion, Maxio...) contam em GiB e não em setores: se em setores
        // daria menos de 1 GB depois de centenas de horas ligado (impossível num disco em uso), assume GiB.
        var f1 = A(0xF1);
        if (unit == 512.0 && f1 != null && f1.Raw > 0 && (double)f1.Raw * 512 < 1e9 && r.PowerOnHours > 100) unit = GiB;
        if (f1 != null && f1.Raw > 0) r.HostWritesBytes = (double)f1.Raw * unit;
        else if (A(0xF6) is { } w6 && w6.Raw > 0) r.HostWritesBytes = (double)w6.Raw * 512;
        if (A(0xF2) is { } rd && rd.Raw > 0) r.HostReadsBytes = (double)rd.Raw * unit;
        if (intel && A(0xF9) is { } n && n.Raw > 0) r.NandWritesBytes = (double)n.Raw * GiB;
        else if (unit == GiB && A(0xE9) is { } n2 && n2.Raw > 0 && (f1 == null || n2.Raw >= f1.Raw))
            r.NandWritesBytes = (double)n2.Raw * GiB; // gravações na NAND nunca são menores que as do host

        // Vida útil restante (SSD): primeiro atributo de desgaste conhecido, valor normalizado 0..100
        if (r.IsSsd == true)
        {
            var order = new List<int> { 0xE7, 0xA9, 0xB1, 0xAD, 0xCA, 0xF5 };
            if (intel) order.Insert(0, 0xE9);
            foreach (int id in order)
                if (A(id) is { Current: int c } && c is > 0 and <= 100)
                {
                    r.HealthPercent = c;
                    r.IsSsd ??= true;
                    break;
                }
        }
    }

    // ======================= NVMe =======================

    public static void ParseNvmeIdentify(byte[] id, DriveReport r)
    {
        if (id.Length < 4096) return;
        string sn = Clean(Encoding.ASCII.GetString(id, 4, 20));
        string mn = Clean(Encoding.ASCII.GetString(id, 24, 40));
        string fr = Clean(Encoding.ASCII.GetString(id, 64, 8));
        if (mn.Length > 0) r.Model = mn;
        if (sn.Length > 0) r.Serial = sn;
        if (fr.Length > 0) r.Firmware = fr;
        r.Protocol = "NVMe";
        r.IsSsd = true;
        r.Rpm = null;

        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(id.AsSpan(80, 4));
        if (ver != 0) r.Standard = $"NVM Express {ver >> 16}.{(ver >> 8) & 0xFF}" + ((ver & 0xFF) != 0 ? $".{ver & 0xFF}" : "");

        int wctemp = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(266, 2));
        int cctemp = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(268, 2));
        if (wctemp > 273) r.TempWarning = wctemp - 273;
        if (cctemp > 273) r.TempCritical = cctemp - 273;

        UInt128 tnvm = BinaryPrimitives.ReadUInt128LittleEndian(id.AsSpan(280, 16));
        if (tnvm > 0 && tnvm < (UInt128)long.MaxValue && r.CapacityBytes <= 0) r.CapacityBytes = (long)tnvm;

        ushort oncs = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(520, 2));
        byte vwc = id[525];
        byte apsta = id[265];
        r.Features.Clear();
        r.Features.Add(new("S.M.A.R.T.", true, true, L.T("Log de saúde NVMe")));
        r.Features.Add(new("TRIM", (oncs & 0x4) != 0, null, L.T("Dataset Management (desalocação)")));
        r.Features.Add(new("Cache de gravação", (vwc & 1) != 0, null, L.T("Cache volátil de gravação")));
        r.Features.Add(new("APST", (apsta & 1) != 0, null, L.T("Transição autônoma de estados de energia")));
        r.Features.Add(new("Gravação sem cópia", (oncs & 0x8) != 0, null, "Write Zeroes"));
    }

    /// <summary>Linhas e totais a partir do log de saúde NVMe.</summary>
    public static void ApplyNvmeHealth(NvmeHealth h, DriveReport r)
    {
        r.Protocol = "NVMe";
        r.IsSsd = true;
        r.Attributes.Clear();
        void Row(int id, UInt128 raw, int bytes, string? friendly = null)
            => r.Attributes.Add(new SmartRow { Id = id, Name = L.T(SmartNames.Nvme[id]), Raw = raw, RawBytes = bytes, Friendly = friendly });

        int tC = h.TemperatureK > 0 ? h.TemperatureK - 273 : 0;
        Row(0x01, h.CriticalWarning, 1, h.CriticalWarning == 0 ? L.T("nenhum") : CriticalWarningText(h.CriticalWarning));
        Row(0x02, (UInt128)h.TemperatureK, 2, h.TemperatureK > 0 ? Units.FormatTemp(tC) : null);
        Row(0x03, h.AvailableSpare, 1, $"{h.AvailableSpare}%");
        Row(0x04, h.SpareThreshold, 1, $"{h.SpareThreshold}%");
        Row(0x05, h.PercentageUsed, 1, $"{h.PercentageUsed}%");
        Row(0x06, h.DataUnitsRead, 16, FormatBytes((double)h.DataUnitsRead * 512000));
        Row(0x07, h.DataUnitsWritten, 16, FormatBytes((double)h.DataUnitsWritten * 512000));
        Row(0x08, h.HostReads, 16);
        Row(0x09, h.HostWrites, 16);
        Row(0x0A, h.BusyMinutes, 16);
        Row(0x0B, h.PowerCycles, 16);
        Row(0x0C, h.PowerOnHours, 16, ((double)h.PowerOnHours).ToString("N0", DiskInfoReader.Culture) + " h");
        Row(0x0D, h.UnsafeShutdowns, 16);
        Row(0x0E, h.MediaErrors, 16);
        Row(0x0F, h.ErrorLogEntries, 16);
        Row(0x10, h.WarningTempMinutes, 4);
        Row(0x11, h.CriticalTempMinutes, 4);
        r.SmartRead = true;

        if (h.TemperatureK > 0) r.Temperature = tC;
        r.PowerOnHours = (long)Math.Min((double)h.PowerOnHours, long.MaxValue);
        r.PowerOnCount = (long)Math.Min((double)h.PowerCycles, long.MaxValue);
        r.HostReadsBytes = (double)h.DataUnitsRead * 512000;
        r.HostWritesBytes = (double)h.DataUnitsWritten * 512000;
        r.HealthPercent = Math.Max(0, 100 - Math.Min(100, (int)h.PercentageUsed));
    }

    public static string CriticalWarningText(byte cw)
    {
        var parts = new List<string>();
        if ((cw & 0x01) != 0) parts.Add(L.T("reserva abaixo do limite"));
        if ((cw & 0x02) != 0) parts.Add(L.T("temperatura fora do limite"));
        if ((cw & 0x04) != 0) parts.Add(L.T("confiabilidade degradada"));
        if ((cw & 0x08) != 0) parts.Add(L.T("mídia somente leitura"));
        if ((cw & 0x10) != 0) parts.Add(L.T("falha no backup do cache"));
        if ((cw & 0x20) != 0) parts.Add(L.T("memória persistente somente leitura"));
        return string.Join(", ", parts);
    }

    // ======================= Avaliação (como o CrystalDiskInfo) =======================

    /// <summary>Limite de vida útil restante (%) a partir do qual o SSD fica em "Atenção".</summary>
    public const int LifeCaution = 10;

    /// <summary>
    /// Bom / Atenção / Ruim:
    /// ATA — valor atual abaixo do limite → Ruim; setores realocados (05), pendentes (C5) ou incorrigíveis (C6) com
    /// bruto &gt; 0 → Atenção; vida útil do SSD ≤ 10% → Atenção.
    /// NVMe — bits de aviso crítico → Ruim (só temperatura → Atenção); reserva disponível abaixo do limite → Ruim;
    /// porcentagem usada deixando ≤ 10% de vida → Atenção.
    /// Sem atributos: usa a avaliação do sistema (falha prevista / HealthStatus) quando houver.
    /// </summary>
    public static void Evaluate(DriveReport r, int? windowsHealth = null, bool? predictFailure = null)
    {
        r.Reasons.Clear();
        var status = r.SmartRead ? HealthStatus.Good : HealthStatus.Unknown;

        if (r.SmartRead && !r.IsNvme)
        {
            foreach (var a in r.Attributes)
            {
                a.Status = HealthStatus.Good;
                ulong low = (ulong)(a.Raw & 0xFFFFFFFF);
                if (a.Threshold is int t && t is > 0 and < 0xFE && a.Current is int c && c < t)
                {
                    a.Status = HealthStatus.Bad;
                    r.Reasons.Add(L.F("{0} ({1}) abaixo do limite: {2} < {3}.", a.Name, a.IdHex, c, t));
                }
                else if (a.Id is 0x05 or 0xC5 or 0xC6 && low > 0)
                {
                    a.Status = HealthStatus.Caution;
                    r.Reasons.Add($"{a.Name} ({a.IdHex}): {low.ToString("N0", DiskInfoReader.Culture)}.");
                }
                status = HealthText.Worst(status, a.Status);
            }
            if (r.HealthPercent is int life && life <= LifeCaution)
            {
                status = HealthText.Worst(status, HealthStatus.Caution);
                r.Reasons.Add(L.F("Vida útil restante de {0}%: planeje a troca do SSD.", life));
            }
        }
        else if (r.SmartRead && r.IsNvme)
        {
            SmartRow? Row(int id) => r.Attributes.FirstOrDefault(x => x.Id == id);
            byte cw = (byte)(Row(0x01)?.Raw ?? UInt128.Zero);
            int spare = (int)(Row(0x03)?.Raw ?? (UInt128)100u), spareTh = (int)(Row(0x04)?.Raw ?? UInt128.Zero);
            int used = (int)(Row(0x05)?.Raw ?? UInt128.Zero);
            foreach (var a in r.Attributes) a.Status = HealthStatus.Good;

            if (cw != 0)
            {
                var s = (cw & ~0x02) != 0 ? HealthStatus.Bad : HealthStatus.Caution;
                if (Row(0x01) is { } row) row.Status = s;
                status = HealthText.Worst(status, s);
                r.Reasons.Add(L.F("Aviso crítico do controlador: {0}.", CriticalWarningText(cw)));
            }
            if (spareTh > 0 && spareTh <= 100 && spare < spareTh)
            {
                if (Row(0x03) is { } row) row.Status = HealthStatus.Bad;
                status = HealthText.Worst(status, HealthStatus.Bad);
                r.Reasons.Add(L.F("Reserva disponível ({0}%) abaixo do limite ({1}%).", spare, spareTh));
            }
            int life = Math.Max(0, 100 - Math.Min(100, used));
            if (life <= LifeCaution)
            {
                if (Row(0x05) is { } row) row.Status = HealthStatus.Caution;
                status = HealthText.Worst(status, HealthStatus.Caution);
                r.Reasons.Add(L.F("Porcentagem usada de {0}%: o SSD está perto do fim da vida útil estimada.", used));
            }
        }

        if (predictFailure == true)
        {
            status = HealthStatus.Bad;
            r.Reasons.Add(L.T("O disco informa falha prevista (S.M.A.R.T.). Faça backup agora."));
        }
        if (!r.SmartRead && windowsHealth is int wh)
        {
            var s = wh switch { 0 => HealthStatus.Good, 1 => HealthStatus.Caution, 2 => HealthStatus.Bad, _ => HealthStatus.Unknown };
            status = HealthText.Worst(status, s);
            if (s != HealthStatus.Unknown)
                r.Reasons.Add(L.F("Avaliação do Windows: {0} (sem a tabela de atributos).", HealthText.Of(s).ToLowerInvariant()));
        }

        r.Status = status;
        if (r.Reasons.Count == 0)
            r.Reasons.Add(status switch
            {
                HealthStatus.Good => L.T("Nenhum problema nos atributos lidos."),
                _ => L.T("Sem dados de saúde para este disco."),
            });
    }

    public static string FormatBytes(double bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        int i = 0;
        while (bytes >= 1000 && i < u.Length - 1) { bytes /= 1000; i++; }
        return bytes.ToString(i >= 3 ? "0.##" : "0.#", DiskInfoReader.Culture) + " " + u[i];
    }
}
