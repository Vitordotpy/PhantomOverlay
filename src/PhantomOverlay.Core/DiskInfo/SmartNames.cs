namespace PhantomOverlay.DiskInfo;

/// <summary>Nomes em português dos atributos S.M.A.R.T. (ATA) mais comuns. Atributos de fabricante sem padrão
/// ficam com o nome mais usado; o que não está aqui aparece como "Específico do fabricante".</summary>
public static class SmartNames
{
    private static readonly Dictionary<int, string> Ata = new()
    {
        [0x01] = "Taxa de erros de leitura",
        [0x02] = "Desempenho de transferência",
        [0x03] = "Tempo de aceleração do disco",
        [0x04] = "Partidas/paradas do motor",
        [0x05] = "Setores realocados",
        [0x06] = "Margem do canal de leitura",
        [0x07] = "Taxa de erros de busca",
        [0x08] = "Desempenho do tempo de busca",
        [0x09] = "Horas ligado",
        [0x0A] = "Novas tentativas de aceleração",
        [0x0B] = "Novas tentativas de recalibração",
        [0x0C] = "Ciclos de energia (liga/desliga)",
        [0x0D] = "Taxa de erros de leitura (suave)",
        [0x16] = "Nível de hélio",
        [0x17] = "Limite de hélio",
        [0x18] = "Hélio (pressão)",
        [0xAA] = "Blocos reservados disponíveis",
        [0xAB] = "Falhas de programação",
        [0xAC] = "Falhas de apagamento",
        [0xAD] = "Nivelamento de desgaste",
        [0xAE] = "Perdas de energia inesperadas",
        [0xAF] = "Falhas de programação (pior bloco)",
        [0xB0] = "Falhas de apagamento (pior bloco)",
        [0xB1] = "Nivelamento de desgaste",
        [0xB2] = "Blocos reservados usados (chip)",
        [0xB3] = "Blocos reservados usados (total)",
        [0xB4] = "Blocos reservados não usados",
        [0xB5] = "Falhas de programação (total)",
        [0xB6] = "Falhas de apagamento (total)",
        [0xB7] = "Erros de runtime / downshift SATA",
        [0xB8] = "Erros ponta a ponta",
        [0xBB] = "Erros incorrigíveis informados",
        [0xBC] = "Comandos expirados",
        [0xBD] = "Gravações com cabeça alta",
        [0xBE] = "Temperatura do fluxo de ar",
        [0xBF] = "Erros por choque (sensor G)",
        [0xC0] = "Desligamentos de emergência",
        [0xC1] = "Ciclos de carga/descarga",
        [0xC2] = "Temperatura",
        [0xC3] = "Correções de ECC por hardware",
        [0xC4] = "Eventos de realocação",
        [0xC5] = "Setores pendentes",
        [0xC6] = "Setores incorrigíveis",
        [0xC7] = "Erros de CRC na interface",
        [0xC8] = "Taxa de erros de gravação",
        [0xC9] = "Taxa de erros de leitura (suave)",
        [0xCA] = "Vida restante / marca de dados",
        [0xCB] = "Erros fora do ECC",
        [0xCC] = "Correções de ECC por software",
        [0xCD] = "Taxa de asperezas térmicas",
        [0xCE] = "Altura de voo da cabeça",
        [0xCF] = "Corrente do motor na aceleração",
        [0xD0] = "Zumbido do motor",
        [0xD1] = "Desempenho de busca offline",
        [0xD2] = "Vibração durante gravação",
        [0xD3] = "Vibração durante gravação",
        [0xD4] = "Choque durante gravação",
        [0xDC] = "Deslocamento do disco",
        [0xDD] = "Erros por choque (sensor G)",
        [0xDE] = "Horas com cabeça carregada",
        [0xDF] = "Tentativas de carga/descarga",
        [0xE0] = "Atrito de carga",
        [0xE1] = "Ciclos de carga/descarga (host)",
        [0xE2] = "Tempo de carga",
        [0xE3] = "Torque amplificado",
        [0xE4] = "Ciclos de desligamento",
        [0xE6] = "Amplitude da cabeça / ciclos de vida",
        [0xE7] = "Vida restante do SSD",
        [0xE8] = "Reserva disponível",
        [0xE9] = "Indicador de desgaste da mídia",
        [0xEA] = "Média/máximo de apagamentos",
        [0xEB] = "Blocos bons / recuperações de energia",
        [0xF0] = "Horas de voo da cabeça",
        [0xF1] = "Total gravado pelo host",
        [0xF2] = "Total lido pelo host",
        [0xF3] = "Total gravado (expandido)",
        [0xF4] = "Total lido (expandido)",
        [0xF5] = "Vida restante",
        [0xF6] = "Gravações acumuladas do host",
        [0xF7] = "Páginas programadas pelo host",
        [0xF8] = "Páginas programadas pelo FTL",
        [0xF9] = "Gravações na NAND (GiB)",
        [0xFA] = "Novas tentativas de leitura",
        [0xFB] = "Vida mínima restante",
        [0xFC] = "Recuperações de falha",
        [0xFE] = "Proteção contra queda livre",
    };

    public static string AtaName(int id, string? fallback = null)
        => Ata.TryGetValue(id, out var n) ? L.T(n) : (string.IsNullOrWhiteSpace(fallback) ? L.T("Específico do fabricante") : fallback.Replace('_', ' '));

    /// <summary>Linhas do log de saúde NVMe (ID = ordem da linha, como o CrystalDiskInfo numera). Em português: traduza ao mostrar (L.T).</summary>
    public static readonly string[] Nvme =
    {
        "",
        "Aviso crítico",                         // 01
        "Temperatura composta",                  // 02
        "Reserva disponível",                    // 03
        "Limite da reserva disponível",          // 04
        "Porcentagem usada",                     // 05
        "Unidades de dados lidas",               // 06
        "Unidades de dados gravadas",            // 07
        "Comandos de leitura do host",           // 08
        "Comandos de gravação do host",          // 09
        "Tempo ocupado do controlador (min)",    // 0A
        "Ciclos de energia",                     // 0B
        "Horas ligado",                          // 0C
        "Desligamentos inseguros",               // 0D
        "Erros de mídia e integridade",          // 0E
        "Entradas no log de erros",              // 0F
        "Tempo acima da temp. de aviso (min)",   // 10
        "Tempo acima da temp. crítica (min)",    // 11
    };
}
