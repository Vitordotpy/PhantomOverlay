namespace PhantomOverlay.Wallpaper;

/// <summary>Como a imagem ocupa a tela: preencher (corta as sobras), caber (faixas pretas) ou esticar (deforma).</summary>
public static class WallpaperFit
{
    public const string Fill = "fill", Fit = "fit", Stretch = "stretch";

    /// <summary>
    /// Escala das coordenadas da tela para as da imagem (1 = a imagem inteira cabe no eixo). Maior que 1 = sobra (faixa
    /// preta); menor que 1 = parte da imagem fica de fora.
    /// </summary>
    public static (float X, float Y) Scale(string fit, double cw, double ch, double vw, double vh)
    {
        if (cw <= 0 || ch <= 0 || vw <= 0 || vh <= 0 || fit == Stretch) return (1, 1);
        double ca = cw / ch, va = vw / vh;
        bool wider = ca > va;
        return fit == Fit
            ? (wider ? (1f, (float)(ca / va)) : ((float)(va / ca), 1f))
            : (wider ? ((float)(va / ca), 1f) : (1f, (float)(ca / va)));
    }
}

/// <summary>Efeito de imagem parada: nenhum, parallax pelo mouse ou zoom lento.</summary>
public static class WallpaperEffect
{
    public const string None = "none", Parallax = "parallax", Zoom = "zoom";
}

/// <summary>
/// Programas do OpenGL ES do papel de parede: imagem RGBA, vídeo NV12 e I420 (conversão YUV → RGB na placa) e o
/// triângulo que cobre a tela. Roda na thread de desenho, com o contexto EGL atual.
/// </summary>
internal sealed unsafe class WallpaperGl : IDisposable
{
    public const string Vs = @"#version 300 es
out vec2 vUv;
void main() {
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vUv = vec2(p.x, 1.0 - p.y);
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";

    // uXf: escala (xy) e deslocamento (zw) das coordenadas da tela para as da imagem; fora de [0,1] fica preto.
    private const string Head = @"#version 300 es
precision highp float;
in vec2 vUv;
out vec4 o;
uniform vec4 uXf;
bool place(out vec2 uv) {
    uv = (vUv - 0.5) * uXf.xy + 0.5 + uXf.zw;
    return uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0;
}
";

    private const string RgbaFs = Head + @"uniform sampler2D uTex;
void main() {
    vec2 uv;
    if (!place(uv)) { o = vec4(0.0, 0.0, 0.0, 1.0); return; }
    vec4 c = texture(uTex, uv);
    o = vec4(c.rgb * c.a, 1.0);
}";

    private const string Nv12Fs = Head + @"uniform sampler2D uY;
uniform sampler2D uUV;
uniform mat3 uM;
uniform vec3 uOff;
void main() {
    vec2 uv;
    if (!place(uv)) { o = vec4(0.0, 0.0, 0.0, 1.0); return; }
    vec3 yuv = vec3(texture(uY, uv).r, texture(uUV, uv).rg) - uOff;
    o = vec4(clamp(uM * yuv, 0.0, 1.0), 1.0);
}";

    private const string I420Fs = Head + @"uniform sampler2D uY;
uniform sampler2D uU;
uniform sampler2D uV;
uniform mat3 uM;
uniform vec3 uOff;
void main() {
    vec2 uv;
    if (!place(uv)) { o = vec4(0.0, 0.0, 0.0, 1.0); return; }
    vec3 yuv = vec3(texture(uY, uv).r, texture(uU, uv).r, texture(uV, uv).r) - uOff;
    o = vec4(clamp(uM * yuv, 0.0, 1.0), 1.0);
}";

    private uint _vao;
    private readonly Prog _rgba, _nv12, _i420;

    public int MaxTextureSize { get; }

    private sealed class Prog
    {
        public readonly uint Id;
        public readonly int Xf, T0, T1, T2, M, Off;
        public Prog(string fs)
        {
            Id = Gles.Program(Vs, fs);
            Xf = Gles.Uniform(Id, "uXf");
            T0 = Math.Max(Gles.Uniform(Id, "uTex"), Gles.Uniform(Id, "uY"));
            T1 = Math.Max(Gles.Uniform(Id, "uUV"), Gles.Uniform(Id, "uU"));
            T2 = Gles.Uniform(Id, "uV");
            M = Gles.Uniform(Id, "uM");
            Off = Gles.Uniform(Id, "uOff");
        }
    }

    public WallpaperGl()
    {
        uint vao;
        Gles.GenVertexArrays(1, &vao);
        _vao = vao;
        _rgba = new Prog(RgbaFs);
        _nv12 = new Prog(Nv12Fs);
        _i420 = new Prog(I420Fs);
        int max;
        Gles.GetIntegerv(Gles.MAX_TEXTURE_SIZE, &max);
        MaxTextureSize = max > 0 ? max : 4096;
    }

    /// <summary>Começa um quadro: área de desenho e fundo preto.</summary>
    public void Begin(int w, int h)
    {
        Gles.Viewport(0, 0, w, h);
        Gles.ClearColor(0, 0, 0, 1);
        Gles.Clear(Gles.COLOR_BUFFER_BIT);
        Gles.BindVertexArray(_vao);
    }

    public void DrawTriangle() => Gles.DrawArrays(Gles.TRIANGLES, 0, 3);

    public void DrawRgba(uint tex, Xform xf)
    {
        Gles.UseProgram(_rgba.Id);
        SetXf(_rgba, xf);
        Bind(0, tex, _rgba.T0);
        DrawTriangle();
    }

    public void DrawNv12(uint y, uint uv, Xform xf, YuvMatrix m)
    {
        Gles.UseProgram(_nv12.Id);
        SetXf(_nv12, xf);
        SetMatrix(_nv12, m);
        Bind(0, y, _nv12.T0);
        Bind(1, uv, _nv12.T1);
        DrawTriangle();
    }

    public void DrawI420(uint y, uint u, uint v, Xform xf, YuvMatrix m)
    {
        Gles.UseProgram(_i420.Id);
        SetXf(_i420, xf);
        SetMatrix(_i420, m);
        Bind(0, y, _i420.T0);
        Bind(1, u, _i420.T1);
        Bind(2, v, _i420.T2);
        DrawTriangle();
    }

    private static void SetXf(Prog p, Xform xf) => Gles.Uniform4f(p.Xf, xf.Sx, xf.Sy, xf.Ox, xf.Oy);

    private static void SetMatrix(Prog p, YuvMatrix m)
    {
        float* f = stackalloc float[9];
        for (int i = 0; i < 9; i++) f[i] = m.M[i];
        Gles.UniformMatrix3fv(p.M, 1, 0, f);
        Gles.Uniform3f(p.Off, m.Off0, m.Off1, m.Off2);
    }

    private static void Bind(int unit, uint tex, int loc)
    {
        Gles.ActiveTexture(Gles.TEXTURE0 + (uint)unit);
        Gles.BindTexture(Gles.TEXTURE_2D, tex);
        Gles.Uniform1i(loc, unit);
    }

    /// <summary>
    /// Envia um plano para a textura (recriando-a se o tamanho mudou). <paramref name="stride"/> em bytes;
    /// <paramref name="bpp"/> = bytes por pixel (1 = R8, 2 = RG8, 4 = RGBA8).
    /// </summary>
    public static void Upload(ref uint tex, ref (int W, int H) size, int w, int h, int bpp, byte* data, int stride, bool mipmaps = false)
    {
        if (tex == 0) tex = Gles.NewTexture(mipmaps);
        Gles.BindTexture(Gles.TEXTURE_2D, tex);
        Gles.PixelStorei(Gles.UNPACK_ALIGNMENT, 1);
        Gles.PixelStorei(Gles.UNPACK_ROW_LENGTH, stride / bpp);
        (uint ifmt, uint fmt) = bpp switch { 1 => (Gles.R8, Gles.RED), 2 => (Gles.RG8, Gles.RG), _ => (Gles.RGBA8, Gles.RGBA) };
        if (size.W != w || size.H != h)
        {
            Gles.TexImage2D(Gles.TEXTURE_2D, 0, (int)ifmt, w, h, 0, fmt, Gles.UNSIGNED_BYTE, data);
            size = (w, h);
        }
        else Gles.TexSubImage2D(Gles.TEXTURE_2D, 0, 0, 0, w, h, fmt, Gles.UNSIGNED_BYTE, data);
        Gles.PixelStorei(Gles.UNPACK_ROW_LENGTH, 0);
        if (mipmaps) Gles.GenerateMipmap(Gles.TEXTURE_2D);
    }

    public void Dispose()
    {
        foreach (var p in new[] { _rgba, _nv12, _i420 }) Gles.DeleteProgram(p.Id);
        uint vao = _vao;
        if (vao != 0) Gles.DeleteVertexArrays(1, &vao);
        _vao = 0;
    }
}

/// <summary>Escala e deslocamento das coordenadas da tela para as da imagem (ver WallpaperGl.Head).</summary>
internal readonly record struct Xform(float Sx, float Sy, float Ox, float Oy)
{
    public static readonly Xform Identity = new(1, 1, 0, 0);

    /// <summary>Ajuste + efeito: zoom &gt; 1 aproxima; (px, py) em [-1, 1] desloca até a sobra criada pelo zoom.</summary>
    public static Xform For(string fit, double cw, double ch, double vw, double vh, double zoom = 1, double px = 0, double py = 0)
    {
        var (sx, sy) = WallpaperFit.Scale(fit, cw, ch, vw, vh);
        float z = (float)Math.Max(1, zoom);
        sx /= z; sy /= z;
        // Sobra de cada lado dentro da imagem (só existe quando a escala é menor que 1).
        float mx = Math.Max(0, (1 - sx) / 2), my = Math.Max(0, (1 - sy) / 2);
        return new Xform(sx, sy, (float)(px * mx), (float)(py * my));
    }
}

/// <summary>Matriz YUV → RGB (colunas Y, U, V) e o deslocamento subtraído antes.</summary>
internal readonly record struct YuvMatrix(float[] M, float Off0, float Off1, float Off2)
{
    /// <summary>BT.709 (HD) ou BT.601 (SD), faixa limitada (16-235) ou cheia.</summary>
    public static YuvMatrix For(bool bt709, bool full)
    {
        float ky = full ? 1f : 255f / 219f, kc = full ? 1f : 255f / 224f;
        float rv, gu, gv, bu;
        if (bt709) { rv = 1.5748f; gu = -0.187324f; gv = -0.468124f; bu = 1.8556f; }
        else { rv = 1.402f; gu = -0.344136f; gv = -0.714136f; bu = 1.772f; }
        // Coluna Y, coluna U, coluna V (column-major, como o GLSL espera).
        var m = new[] { ky, ky, ky, 0, gu * kc, bu * kc, rv * kc, gv * kc, 0 };
        return new YuvMatrix(m, full ? 0 : 16f / 255f, 0.5f, 0.5f);
    }
}
