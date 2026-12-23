namespace PhantomOverlay.Soundpad;

/// <summary>Um som do soundpad. O arquivo é uma cópia em SoundpadSettings.SoundsFolder (o original pode ser movido).</summary>
public sealed class SoundpadSound
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Nome do arquivo dentro da pasta dos sons.</summary>
    public string File { get; set; } = "";
    /// <summary>Tecla global (KeyCombo em texto), ou null.</summary>
    public string? Key { get; set; }
    /// <summary>Volume deste som, em % (0 a 200).</summary>
    public double Volume { get; set; } = 100;
    public double Seconds { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string FullPath => Path.Combine(SoundpadSettings.SoundsFolder, Path.GetFileName(File));
}

public sealed class SoundpadSettings
{
    /// <summary>Ligado: volta ligado ao abrir o app (o microfone virtual fica mudo com ele desligado).</summary>
    public bool Enabled { get; set; }
    /// <summary>Microfone real: null = o padrão do sistema, "" = nenhum (só os sons), ou o id do dispositivo.</summary>
    public string? MicId { get; set; }
    /// <summary>Cabo de áudio virtual (Windows): null = escolher sozinho.</summary>
    public string? CableId { get; set; }
    /// <summary>Onde o usuário ouve os sons: null = a saída padrão, "" = não ouvir, ou o id do dispositivo.</summary>
    public string? MonitorId { get; set; }
    public double MicVolume { get; set; } = 100;
    public double SoundVolume { get; set; } = 80;
    public double MonitorVolume { get; set; } = 50;
    /// <summary>Tocar um som para os outros.</summary>
    public bool OneAtATime { get; set; } = true;
    /// <summary>A tecla de um som que está tocando para o som (em vez de recomeçar).</summary>
    public bool PressAgainStops { get; set; } = true;
    /// <summary>Tecla que para todos os sons.</summary>
    public string? StopKey { get; set; }
    public List<SoundpadSound> Sounds { get; set; } = new();

    public static string SoundsFolder => Path.Combine(AppSettings.Folder, "soundpad");
}
