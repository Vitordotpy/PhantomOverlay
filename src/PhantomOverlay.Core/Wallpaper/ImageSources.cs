using SkiaSharp;

namespace PhantomOverlay.Wallpaper;

/// <summary>Leitura de imagens pelo Skia (o mesmo do Avalonia): JPG, PNG, WebP, BMP, GIF; com a rotação da foto (EXIF).</summary>
internal static class ImageDecode
{
    /// <summary>Imagem parada em RGBA (não pré-multiplicado), reduzida para caber em <paramref name="max"/> pixels de lado.</summary>
    public static SKBitmap Still(string path, int max)
    {
        using var codec = SKCodec.Create(path) ?? throw new InvalidOperationException(L.T("O arquivo não é uma imagem que dê para abrir."));
        var info = codec.Info;
        // Decodifica já reduzida quando o formato permite (JPEG em 1/2, 1/4, 1/8): mais rápido e menos memória.
        float scale = Math.Min(1f, (float)max / Math.Max(info.Width, info.Height));
        var dims = scale < 1 ? codec.GetScaledDimensions(scale) : info.Size;
        var bmp = new SKBitmap(new SKImageInfo(dims.Width, dims.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var r = codec.GetPixels(bmp.Info, bmp.GetPixels());
        if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bmp.Dispose();
            // O codec não reduz nesse tamanho: lê inteira e reduz depois.
            bmp = SKBitmap.Decode(path) ?? throw new InvalidOperationException(L.T("O arquivo não é uma imagem que dê para abrir."));
        }
        bmp = Orient(bmp, codec.EncodedOrigin);
        if (Math.Max(bmp.Width, bmp.Height) > max)
        {
            float s = (float)max / Math.Max(bmp.Width, bmp.Height);
            var small = bmp.Resize(new SKImageInfo(Math.Max(1, (int)(bmp.Width * s)), Math.Max(1, (int)(bmp.Height * s)), SKColorType.Rgba8888, SKAlphaType.Unpremul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            bmp.Dispose();
            bmp = small;
        }
        if (bmp.ColorType != SKColorType.Rgba8888 || bmp.AlphaType != SKAlphaType.Unpremul)
        {
            var c = new SKBitmap(new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            bmp.CopyTo(c, SKColorType.Rgba8888);
            bmp.Dispose();
            bmp = c;
        }
        return bmp;
    }

    private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft || origin == default) return src;
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height, src.ColorType, src.AlphaType));
        using (var c = new SKCanvas(dst))
        {
            c.SetMatrix(OriginMatrix(origin, src.Width, src.Height));
            c.DrawBitmap(src, 0, 0);
        }
        src.Dispose();
        return dst;
    }

    private static SKMatrix OriginMatrix(SKEncodedOrigin o, int w, int h) => o switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}

/// <summary>
/// Imagem parada, com efeito opcional (parallax pelo mouse ou zoom lento, feitos no desenho). Lida numa thread à parte e
/// enviada uma vez para a placa (com mipmaps, para reduzir sem serrilhado).
/// </summary>
internal sealed unsafe class ImageSource : WallSource
{
    private SKBitmap? _pending;
    private uint _tex;
    private (int W, int H) _size;
    private Task? _load;

    public ImageSource(string path, SourceOptions o) : base(path, WallpaperKind.Image, o) { }

    public override bool Ready => _tex != 0 || Error != null;

    public override void Start()
    {
        _load = Task.Run(() =>
        {
            try
            {
                var bmp = ImageDecode.Still(Path, 8192);
                ContentW = bmp.Width; ContentH = bmp.Height;
                Info = $"{L.T("Imagem")} {bmp.Width}×{bmp.Height}";
                Volatile.Write(ref _pending, bmp);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                AppLog.Warn("Wallpaper", $"Imagem {System.IO.Path.GetFileName(Path)}: {ex.Message}");
            }
        });
    }

    public override bool Update(WallpaperGl gl)
    {
        var bmp = Interlocked.Exchange(ref _pending, null);
        if (bmp == null) return false;
        using (bmp)
        {
            var b = bmp;
            if (Math.Max(b.Width, b.Height) > gl.MaxTextureSize)
            {
                float s = (float)gl.MaxTextureSize / Math.Max(b.Width, b.Height);
                b = bmp.Resize(new SKImageInfo((int)(b.Width * s), (int)(b.Height * s), SKColorType.Rgba8888, SKAlphaType.Unpremul), SKSamplingOptions.Default);
            }
            WallpaperGl.Upload(ref _tex, ref _size, b.Width, b.Height, 4, (byte*)b.GetPixels(), b.RowBytes, mipmaps: true);
            if (!ReferenceEquals(b, bmp)) b.Dispose();
        }
        Clock.StartAt(0);
        return true;
    }

    public override void Draw(WallpaperGl gl, in DrawContext dc)
    {
        if (_tex == 0) return;
        gl.DrawRgba(_tex, Xform.For(dc.Fit, _size.W, _size.H, dc.W, dc.H, dc.Zoom, dc.Px, dc.Py));
    }

    public override double NextChange() => _tex == 0 && Error == null ? 0.02 : double.PositiveInfinity;

    public override void Dispose()
    {
        try { _load?.Wait(2000); } catch { }
        Interlocked.Exchange(ref _pending, null)?.Dispose();
        Gles.DeleteTexture(ref _tex);
    }
}

/// <summary>Quadros de uma imagem animada, em ordem; o último volta ao primeiro.</summary>
internal interface IAnimDecoder : IDisposable
{
    int Width { get; }
    int Height { get; }
    int FrameCount { get; }
    /// <summary>Monta o quadro <paramref name="index"/> (em sequência: 0, 1, 2... e de novo 0) e devolve a duração em ms.</summary>
    int Next(int index, SKBitmap canvas);
}

/// <summary>GIF e WebP animados pelo Skia (que já cuida de transparência e de como cada quadro se apaga).</summary>
internal sealed class SkiaAnimDecoder : IAnimDecoder
{
    private readonly SKCodec _codec;
    private readonly SKCodecFrameInfo[] _frames;
    private SKBitmap? _restore;   // conteúdo antes de um quadro "restaurar o anterior"
    private int _restoreBase = -1;

    public SkiaAnimDecoder(string path)
    {
        _codec = SKCodec.Create(path) ?? throw new InvalidOperationException(L.T("O arquivo não é uma imagem que dê para abrir."));
        _frames = _codec.FrameInfo;
    }

    public int Width => _codec.Info.Width;
    public int Height => _codec.Info.Height;
    public int FrameCount => Math.Max(1, _frames.Length);

    public int Next(int index, SKBitmap canvas)
    {
        var info = new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (_frames.Length == 0)
        {
            _codec.GetPixels(info, canvas.GetPixels());
            return 1000;
        }
        var fi = _frames[index];
        int prior = -1;
        if (index > 0 && fi.RequiredFrame != -1)
        {
            var prev = _frames[index - 1];
            if (prev.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious && _restore != null && _restoreBase >= 0)
            {
                // O anterior pede para voltar ao que havia antes dele.
                _restore.CopyTo(canvas);
                prior = _restoreBase;
            }
            else prior = index - 1;
        }
        if (fi.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
        {
            _restore ??= new SKBitmap(info);
            canvas.CopyTo(_restore);
            _restoreBase = index - 1;
        }
        var r = _codec.GetPixels(info, canvas.GetPixels(), new SKCodecOptions(index, prior));
        if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new InvalidOperationException(L.F("Quadro {0} da animação não pôde ser lido ({1}).", index, r));
        // Como os navegadores: quadros de 0 a 10 ms valem 100 ms.
        return fi.Duration <= 10 ? 100 : fi.Duration;
    }

    public void Dispose()
    {
        _restore?.Dispose();
        _codec.Dispose();
    }
}

/// <summary>
/// GIF, WebP e APNG animados. Os quadros são montados numa thread à parte; quando todos cabem em até 256 MB, ficam
/// guardados depois da primeira volta e a animação segue sem decodificar mais nada.
/// </summary>
internal sealed unsafe class AnimatedSource : WallSource
{
    private const long CacheLimit = 256L << 20;
    private const int QueueMax = 3;

    private readonly object _lock = new();
    private readonly Queue<(byte[] Rgba, double T)> _queue = new();
    private List<(byte[] Rgba, int Ms)>? _cache;
    private double _cacheLen;
    private Thread? _thread;
    private volatile bool _stop;
    private uint _tex;
    private (int W, int H) _size;
    private byte[]? _shown;
    private bool _hasFrame;

    public AnimatedSource(string path, SourceOptions o) : base(path, WallpaperKind.Animated, o) { }

    public override bool Ready => _hasFrame || Error != null;

    public override void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Wallpaper-anim", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private static IAnimDecoder Open(string path)
    {
        if (Apng.IsApng(path)) return new ApngDecoder(path);
        return new SkiaAnimDecoder(path);
    }

    private void Loop()
    {
        try
        {
            using var dec = Open(Path);
            int w = dec.Width, h = dec.Height, n = dec.FrameCount;
            ContentW = w; ContentH = h;
            string fmt = System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
            Info = $"{fmt} {w}×{h} · {n} {L.T("quadros")}";
            long bytes = (long)w * h * 4;
            var cache = bytes * n <= CacheLimit ? new List<(byte[], int)>(n) : null;
            using var canvas = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            double t = 0;
            for (int i = 0; !_stop; i = (i + 1) % n)
            {
                if (i == 0) canvas.Erase(SKColors.Transparent);
                int ms = dec.Next(i, canvas);
                var rgba = new byte[bytes];
                System.Runtime.InteropServices.Marshal.Copy(canvas.GetPixels(), rgba, 0, rgba.Length);
                if (cache != null)
                {
                    cache.Add((rgba, ms));
                    if (cache.Count == n)
                    {
                        // Volta completa guardada: a thread termina e o desenho segue pela lista.
                        lock (_lock)
                        {
                            _queue.Enqueue((rgba, t));
                            _cacheLen = cache.Sum(c => c.Item2) / 1000.0;
                            _cache = cache;
                        }
                        return;
                    }
                }
                lock (_lock)
                {
                    while (_queue.Count >= QueueMax && !_stop) Monitor.Wait(_lock, 100);
                    if (_stop) return;
                    _queue.Enqueue((rgba, t));
                }
                t += ms / 1000.0;
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AppLog.Warn("Wallpaper", $"Animação {System.IO.Path.GetFileName(Path)}: {ex.Message}");
        }
    }

    public override bool Update(WallpaperGl gl)
    {
        byte[]? pick = null;
        lock (_lock)
        {
            if (_queue.Count > 0 && !Clock.Started) Clock.StartAt(_queue.Peek().T);
            double now = Clock.Now;
            while (_queue.Count > 0 && _queue.Peek().T <= now + 0.004) pick = _queue.Dequeue().Rgba;
            Monitor.PulseAll(_lock);
            if (pick == null && _queue.Count == 0 && _cache is { Count: > 0 } cache && _cacheLen > 0)
            {
                // Pela lista guardada: o quadro da hora.
                double pos = now % _cacheLen, acc = 0;
                foreach (var (rgba, ms) in cache)
                {
                    acc += ms / 1000.0;
                    if (pos < acc) { pick = rgba; break; }
                }
                pick ??= cache[^1].Rgba;
                if (ReferenceEquals(pick, _shown)) pick = null;
            }
        }
        if (pick == null) return false;
        fixed (byte* p = pick) WallpaperGl.Upload(ref _tex, ref _size, ContentW, ContentH, 4, p, ContentW * 4);
        _shown = pick;
        _hasFrame = true;
        return true;
    }

    public override void Draw(WallpaperGl gl, in DrawContext dc)
    {
        if (_tex == 0) return;
        gl.DrawRgba(_tex, Xform.For(dc.Fit, _size.W, _size.H, dc.W, dc.H, dc.Zoom, dc.Px, dc.Py));
    }

    public override double NextChange()
    {
        if (Error != null && !_hasFrame) return double.PositiveInfinity;
        lock (_lock)
        {
            if (!Clock.Started) return _queue.Count > 0 ? 0 : 0.01;
            if (Clock.Paused) return double.PositiveInfinity;
            if (_queue.Count > 0) return Math.Max(0, _queue.Peek().T - Clock.Now);
            if (_cache is { } cache && _cacheLen > 0)
            {
                double pos = Clock.Now % _cacheLen, acc = 0;
                foreach (var (_, ms) in cache)
                {
                    acc += ms / 1000.0;
                    if (pos < acc) return Math.Max(0.001, acc - pos);
                }
                return 0.001;
            }
            return 0.01;
        }
    }

    public override void Dispose()
    {
        _stop = true;
        lock (_lock) Monitor.PulseAll(_lock);
        _thread?.Join(3000);
        Gles.DeleteTexture(ref _tex);
    }
}

/// <summary>
/// Shader GLSL no estilo "fundo vivo": o arquivo traz <c>void mainImage(out vec4 cor, in vec2 pixel)</c> e recebe
/// iResolution, iTime, iTimeDelta, iFrame, iMouse e iDate (a convenção usada pela comunidade de shaders). Um arquivo com
/// <c>void main()</c> próprio também serve: ele declara a saída e usa os mesmos uniforms. GLSL ES 3.00.
/// </summary>
internal sealed unsafe class ShaderSource : WallSource
{
    private const string Header = @"#version 300 es
precision highp float;
precision highp int;
uniform vec3 iResolution;
uniform float iTime;
uniform float iTimeDelta;
uniform int iFrame;
uniform vec4 iMouse;
uniform vec4 iDate;
";

    private string? _code;
    private uint _prog;
    private bool _compiled;
    private int _uRes, _uTime, _uDelta, _uFrame, _uMouse, _uDate;
    private double _lastT;

    public ShaderSource(string path, SourceOptions o) : base(path, WallpaperKind.Shader, o) { }

    public override bool Ready => _compiled || Error != null;

    public override void Start()
    {
        try
        {
            _code = File.ReadAllText(Path);
            Info = L.T("Shader GLSL");
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    /// <summary>Monta o código completo a partir do arquivo do usuário; devolve também quantas linhas vieram antes dele.</summary>
    public static (string Source, int HeaderLines) Wrap(string user)
    {
        // A versão e a precisão são nossas; o resto é do usuário.
        var lines = user.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimStart().StartsWith("#version") ? "" : l);
        string body = string.Join("\n", lines);
        bool own = !body.Contains("mainImage") && System.Text.RegularExpressions.Regex.IsMatch(body, @"void\s+main\s*\(");
        string head = Header + (own ? "" : "out vec4 phantomFragColor;\n") + "#line 1\n";
        string tail = own ? "" : "\nvoid main() {\n    vec4 c = vec4(0.0, 0.0, 0.0, 1.0);\n    mainImage(c, gl_FragCoord.xy);\n    phantomFragColor = vec4(c.rgb, 1.0);\n}\n";
        return (head + body + tail, head.Count(ch => ch == '\n'));
    }

    public override bool Update(WallpaperGl gl)
    {
        if (!_compiled && Error == null && _code != null)
        {
            _compiled = true;
            try
            {
                _prog = Gles.Program(WallpaperGl.Vs, Wrap(_code).Source);
                _uRes = Gles.Uniform(_prog, "iResolution");
                _uTime = Gles.Uniform(_prog, "iTime");
                _uDelta = Gles.Uniform(_prog, "iTimeDelta");
                _uFrame = Gles.Uniform(_prog, "iFrame");
                _uMouse = Gles.Uniform(_prog, "iMouse");
                _uDate = Gles.Uniform(_prog, "iDate");
                Clock.StartAt(0);
            }
            catch (Exception ex)
            {
                Error = L.F("O shader não compilou: {0}", ex.Message.Length > 600 ? ex.Message[..600] + "…" : ex.Message);
                AppLog.Warn("Wallpaper", $"Shader {System.IO.Path.GetFileName(Path)}: {ex.Message}");
            }
        }
        return _prog != 0 && !Clock.Paused;
    }

    public override void Draw(WallpaperGl gl, in DrawContext dc)
    {
        if (_prog == 0) return;
        double t = Clock.Now;
        Gles.UseProgram(_prog);
        Gles.Uniform3f(_uRes, dc.W, dc.H, 1);
        Gles.Uniform1f(_uTime, (float)t);
        Gles.Uniform1f(_uDelta, (float)Math.Max(0, t - _lastT));
        Gles.Uniform1i(_uFrame, dc.Frame);
        Gles.Uniform4f(_uMouse, dc.MouseX, dc.MouseY, 0, 0);
        var now = DateTime.Now;
        Gles.Uniform4f(_uDate, now.Year, now.Month - 1, now.Day, (float)now.TimeOfDay.TotalSeconds);
        gl.DrawTriangle();
        _lastT = t;
    }

    /// <summary>Sempre animado (no ritmo do limite de FPS).</summary>
    public override double NextChange() => _prog == 0 ? (Error != null ? double.PositiveInfinity : 0) : Clock.Paused ? double.PositiveInfinity : 0;

    public override void Dispose()
    {
        if (_prog != 0) Gles.DeleteProgram(_prog);
        _prog = 0;
    }
}
