using System.Diagnostics;

namespace PhantomOverlay.Wallpaper;

/// <summary>Relógio de reprodução que para enquanto o papel de parede está pausado (seguro entre threads).</summary>
internal sealed class PlayClock
{
    private readonly object _lock = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _base, _pausedAt;
    private bool _paused, _started;

    /// <summary>Segundos de reprodução (o tempo pausado não conta).</summary>
    public double Now
    {
        get { lock (_lock) return !_started ? 0 : _paused ? _pausedAt : _sw.Elapsed.TotalSeconds - _base; }
    }

    public bool Started { get { lock (_lock) return _started; } }
    public bool Paused { get { lock (_lock) return _paused; } }

    /// <summary>Começa a contar a partir de <paramref name="t"/> (o primeiro quadro), se ainda não começou.</summary>
    public void StartAt(double t)
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            _base = _sw.Elapsed.TotalSeconds - t;
            _pausedAt = t;
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_lock)
        {
            if (paused == _paused) return;
            if (paused) { _pausedAt = !_started ? 0 : _sw.Elapsed.TotalSeconds - _base; _paused = true; }
            else { _base = _sw.Elapsed.TotalSeconds - _pausedAt; _paused = false; }
        }
    }
}

/// <summary>Opções que valem para todas as fontes (mudam sem recriar).</summary>
internal sealed class SourceOptions
{
    public volatile bool Hardware = true;
    public volatile int FpsLimit = 30;
    public volatile bool Sound;
    /// <summary>0 a 100.</summary>
    public volatile int Volume = 50;
}

/// <summary>Como desenhar numa superfície: tamanho, ajuste, efeito e o mouse (para parallax e shaders).</summary>
internal readonly record struct DrawContext(int W, int H, string Fit, double Zoom, double Px, double Py, float MouseX, float MouseY, int Frame);

/// <summary>
/// Conteúdo de um papel de parede (um arquivo). Uma fonte pode ser desenhada em várias superfícies (o mesmo arquivo em
/// dois monitores decodifica uma vez só). Update/Draw rodam na thread de desenho, com o contexto GL atual; a
/// decodificação, quando há, roda numa thread própria.
/// </summary>
internal abstract class WallSource : IDisposable
{
    public string Path { get; }
    public WallpaperKind Kind { get; }
    public PlayClock Clock { get; } = new();
    protected SourceOptions Options { get; }

    /// <summary>Erro para mostrar na tela (já traduzido), ou null.</summary>
    public volatile string? Error;
    /// <summary>Descrição curta para a tela: formato, tamanho, FPS e decodificador.</summary>
    public volatile string Info = "";
    /// <summary>Decodificação pela placa em uso ("NVDEC", "VAAPI", "D3D11VA"...), null = processador ou nada a decodificar.</summary>
    public volatile string? HwDecoder;
    public int ContentW { get; protected set; }
    public int ContentH { get; protected set; }

    protected WallSource(string path, WallpaperKind kind, SourceOptions options)
    {
        Path = path;
        Kind = kind;
        Options = options;
    }

    /// <summary>Começa a preparar o conteúdo (threads de decodificação). Chamado uma vez.</summary>
    public virtual void Start() { }

    public virtual void SetPaused(bool paused) => Clock.SetPaused(paused);

    /// <summary>Envia o quadro novo para a placa, se houver. true = o desenho mudou.</summary>
    public abstract bool Update(WallpaperGl gl);

    /// <summary>Desenha o conteúdo atual (Begin já foi chamado).</summary>
    public abstract void Draw(WallpaperGl gl, in DrawContext dc);

    /// <summary>Segundos até a próxima mudança (0 = já; infinito = parado até algo mudar).</summary>
    public abstract double NextChange();

    /// <summary>Tem algo para desenhar (primeiro quadro pronto ou erro, que vira tela preta).</summary>
    public abstract bool Ready { get; }

    public virtual void Dispose() { }

    public static WallSource Create(string path, WallpaperKind kind, SourceOptions o) => kind switch
    {
        WallpaperKind.Video => new VideoSource(path, o),
        WallpaperKind.Animated => new AnimatedSource(path, o),
        WallpaperKind.Image => new ImageSource(path, o),
        WallpaperKind.Shader => new ShaderSource(path, o),
        _ => new ErrorSource(path, kind, o, L.T("Este tipo de arquivo ainda não pode ser papel de parede.")),
    };
}

/// <summary>Fonte que só mostra preto e um erro (tipo não suportado, arquivo sumido).</summary>
internal sealed class ErrorSource : WallSource
{
    public ErrorSource(string path, WallpaperKind kind, SourceOptions o, string error) : base(path, kind, o) => Error = error;
    public override bool Update(WallpaperGl gl) => false;
    public override void Draw(WallpaperGl gl, in DrawContext dc) { }
    public override double NextChange() => double.PositiveInfinity;
    public override bool Ready => true;
}
