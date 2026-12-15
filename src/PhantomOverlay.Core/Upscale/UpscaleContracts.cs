namespace PhantomOverlay.Upscale;

// Contrato comum dos motores de upscaling por captura (fases 2 e 3, issues #20 e #21).
// O motor captura a janela do jogo, aumenta a resolução na GPU (e opcionalmente gera quadros intermediários) e
// mostra o resultado numa janela própria, sem borda, por cima do jogo, com os cliques atravessando para ele.
// Linux: LinuxUpscaleEngine (X11 + OpenGL). Windows: WindowsUpscaleEngine (Windows.Graphics.Capture + Direct3D 11).
// A tela (UpscalePage) e o serviço do app só conversam com IUpscaleEngine.

/// <summary>Filtro de escala.</summary>
public enum UpscaleFilter
{
    /// <summary>AMD FidelityFX Super Resolution 1 (EASU + RCAS), licença MIT.</summary>
    Fsr,
    /// <summary>NVIDIA Image Scaling (escala + nitidez), licença MIT.</summary>
    Nis,
    /// <summary>Bilinear simples (referência, custo mínimo).</summary>
    Linear,
}

/// <summary>Geração de quadros (fase 3).</summary>
public enum FrameGenMode
{
    Off,
    /// <summary>Um quadro interpolado entre cada par de quadros reais (dobra o FPS exibido).</summary>
    X2,
}

/// <summary>Configuração de um perfil de upscaling (padrão ou por jogo). Serializada nas configurações.</summary>
public sealed class UpscaleSettings
{
    public UpscaleFilter Filter { get; set; } = UpscaleFilter.Fsr;
    /// <summary>Nitidez de 0 (nenhuma) a 1 (máxima). FSR: vira o "stops" do RCAS; NIS: a nitidez dele.</summary>
    public double Sharpness { get; set; } = 0.5;
    public FrameGenMode FrameGen { get; set; } = FrameGenMode.Off;
    /// <summary>Monitor de saída (índice em Screens.All); -1 = o monitor onde está a janela do jogo.</summary>
    public int Monitor { get; set; } = -1;
    /// <summary>Mostrar FPS do motor e latência no canto (além do overlay).</summary>
    public bool ShowStats { get; set; }

    public UpscaleSettings Clone() => (UpscaleSettings)MemberwiseClone();
}

/// <summary>Janela a capturar.</summary>
/// <param name="Pid">Processo do jogo.</param>
/// <param name="Window">Handle nativo: HWND no Windows, Window (XID) do X11 no Linux.</param>
/// <param name="Title">Nome para mostrar.</param>
public sealed record UpscaleTarget(int Pid, nint Window, string Title);

/// <summary>Retângulo de saída em pixels físicos da área total dos monitores.</summary>
public readonly record struct UpscaleRect(int X, int Y, int Width, int Height);

/// <summary>Medições do motor, atualizadas a cada segundo.</summary>
public sealed record UpscaleStats(
    int SourceWidth, int SourceHeight, int OutputWidth, int OutputHeight,
    double CaptureFps,   // quadros novos recebidos do jogo por segundo
    double OutputFps,    // quadros exibidos por segundo (com geração de quadros, ~2x)
    double GpuMs,        // custo do processamento por quadro exibido (escala + nitidez + interpolação)
    double LatencyMs);   // da chegada do quadro capturado até a apresentação (média)

public interface IUpscaleEngine : IDisposable
{
    /// <summary>Nome do motor para mostrar (ex.: "X11 + OpenGL").</summary>
    string Name { get; }

    /// <summary>O motor funciona nesta máquina/sessão? Se não, <paramref name="reason"/> diz por quê (texto já traduzido).</summary>
    bool IsSupported(out string? reason);

    bool Running { get; }

    /// <summary>Medições recentes, ou null se não estiver rodando.</summary>
    UpscaleStats? Stats { get; }

    /// <summary>Começa a capturar e exibir. <paramref name="output"/> null = o monitor de <see cref="UpscaleSettings.Monitor"/>
    /// ou o da janela do jogo. Lança exceção com mensagem traduzida se não der para iniciar.</summary>
    void Start(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output = null);

    /// <summary>Aplica uma configuração nova sem parar (filtro, nitidez, geração de quadros).</summary>
    void Update(UpscaleSettings settings);

    void Stop();

    /// <summary>O motor parou sozinho (janela do jogo fechou, erro da GPU...). Mensagem traduzida. Pode vir de outra thread.</summary>
    event Action<string>? Failed;
}

/// <summary>Fábrica: o motor deste sistema (cada um vive no seu arquivo: LinuxUpscaleEngine.cs, WindowsUpscaleEngine.cs).</summary>
public static class UpscaleEngines
{
    /// <summary>O motor deste sistema, ou null se não houver.</summary>
    public static IUpscaleEngine? Create() =>
        OperatingSystem.IsWindows() ? new WindowsUpscaleEngine()
        : OperatingSystem.IsLinux() ? new LinuxUpscaleEngine()
        : null;
}
