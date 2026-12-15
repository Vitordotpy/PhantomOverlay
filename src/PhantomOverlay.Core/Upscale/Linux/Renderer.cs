namespace PhantomOverlay.Upscale.Linux;

/// <summary>
/// Pipeline do OpenGL (roda na thread do motor, com o contexto dela atual): copia a captura para um anel de 2 quadros,
/// calcula o fluxo óptico entre eles (geração de quadros), monta o quadro do meio e escala para a janela com
/// FSR 1 (EASU + RCAS), NIS ou linear, mantendo a proporção (faixas pretas).
/// </summary>
internal sealed unsafe class Renderer : IDisposable
{
    // Pirâmide do fluxo: nível da luma e tamanho do bloco (pixels da origem) de cada etapa, da mais grossa para a mais fina.
    private static readonly (int Level, int Grid)[] FlowSteps = { (3, 32), (2, 16), (1, 8), (0, 8) };
    private const int LumaLevels = 4, SearchRadius = 8;
    public const int FlowGrid = 8;

    private uint _vao;
    private Prog _copy = null!, _linear = null!, _easu = null!, _rcas = null!, _nis = null!, _luma = null!,
        _search = null!, _refine = null!, _smooth = null!, _interp = null!, _text = null!;
    private uint _coefTex;

    public int SrcW { get; private set; }
    public int SrcH { get; private set; }
    private readonly uint[] _color = new uint[2], _colorFb = new uint[2], _lumaTex = new uint[2], _lumaFb = new uint[2];
    private readonly uint[] _flow = new uint[4], _flowFb = new uint[4];
    private uint _flowMed, _flowMedFb, _mid, _midFb, _upload;
    private int _cur = -1;
    private int _frames; // quadros no anel desde o último redimensionamento

    public int OutW { get; private set; }
    public int OutH { get; private set; }
    /// <summary>Área da imagem escalada dentro da janela (coordenadas com y para baixo).</summary>
    public UpscaleRect Dst { get; private set; }
    private uint _easuTex, _easuFb;
    private int _easuW, _easuH;

    /// <summary>Há dois quadros reais no anel (dá para interpolar).</summary>
    public bool HasPair => _frames >= 2;
    public uint CurrentColor => _cur >= 0 ? _color[_cur] : 0;
    public uint MidColor => _mid;

    private sealed class Prog
    {
        public readonly uint Id;
        private readonly Dictionary<string, int> _u = new();
        public Prog(string fs, string name) { Id = Gl.Program(Shaders.FullscreenVs, fs, name); }
        public int this[string name]
        {
            get
            {
                if (!_u.TryGetValue(name, out int loc)) _u[name] = loc = Gl.Uniform(Id, name);
                return loc;
            }
        }
        public void Use() => Gl.UseProgram(Id);
    }

    public Renderer()
    {
        uint vao;
        Gl.GenVertexArrays(1, &vao);
        _vao = vao;
        Gl.BindVertexArray(_vao);
        _copy = new Prog(Shaders.CopyIn, "copy");
        _linear = new Prog(Shaders.Linear, "linear");
        _easu = new Prog(FsrShaders.Easu, "easu");
        _rcas = new Prog(FsrShaders.Rcas, "rcas");
        _nis = new Prog(NisShaders.Scaler, "nis");
        _luma = new Prog(Shaders.Luma, "luma");
        _search = new Prog(Shaders.FlowSearch, "flow-search");
        _refine = new Prog(Shaders.FlowRefine, "flow-refine");
        _smooth = new Prog(Shaders.FlowSmooth, "flow-smooth");
        _interp = new Prog(Shaders.Interp, "interp");
        _text = new Prog(Shaders.Text, "text");

        // Coeficientes do NIS: 4 x 64 RGBA32F (escala nas colunas 0-1, USM nas 2-3; taps 6 e 7 = 0).
        var coef = new float[64 * 4 * 4];
        for (int ph = 0; ph < 64; ph++)
            for (int i = 0; i < 8; i++)
            {
                coef[(ph * 4 + i / 4) * 4 + i % 4] = i < 6 ? NisShaders.CoefScale[ph * 6 + i] : 0f;
                coef[(ph * 4 + 2 + i / 4) * 4 + i % 4] = i < 6 ? NisShaders.CoefUsm[ph * 6 + i] : 0f;
            }
        _coefTex = Gl.Texture(4, 64, Gl.RGBA32F, Gl.RGBA, Gl.FLOAT, false);
        fixed (float* p = coef) Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, 4, 64, Gl.RGBA, Gl.FLOAT, p);
        Gl.PixelStorei(Gl.UNPACK_ALIGNMENT, 4);
        Gl.PixelStorei(Gl.PACK_ALIGNMENT, 4);
    }

    /// <summary>Recria o que depende do tamanho da janela do jogo.</summary>
    public void ResizeSource(int w, int h)
    {
        if (w == SrcW && h == SrcH) return;
        FreeSource();
        SrcW = w; SrcH = h;
        for (int i = 0; i < 2; i++)
        {
            _color[i] = Gl.Texture(w, h, Gl.RGBA8, Gl.RGBA, Gl.UNSIGNED_BYTE, true);
            _colorFb[i] = Gl.FramebufferFor(_color[i]);
            _lumaTex[i] = Gl.Texture(w, h, Gl.R8, Gl.RED, Gl.UNSIGNED_BYTE, true, LumaLevels);
            _lumaFb[i] = Gl.FramebufferFor(_lumaTex[i]);
        }
        for (int i = 0; i < FlowSteps.Length; i++)
        {
            var (fw, fh) = FlowSize(FlowSteps[i].Grid);
            _flow[i] = Gl.Texture(fw, fh, Gl.RGBA16F, Gl.RGBA, Gl.HALF_FLOAT, false);
            _flowFb[i] = Gl.FramebufferFor(_flow[i]);
        }
        var (mw, mh) = FlowSize(FlowGrid);
        _flowMed = Gl.Texture(mw, mh, Gl.RGBA16F, Gl.RGBA, Gl.HALF_FLOAT, false);
        _flowMedFb = Gl.FramebufferFor(_flowMed);
        _mid = Gl.Texture(w, h, Gl.RGBA8, Gl.RGBA, Gl.UNSIGNED_BYTE, true);
        _midFb = Gl.FramebufferFor(_mid);
        _cur = -1;
        _frames = 0;
        UpdateDst();
    }

    private (int, int) FlowSize(int grid) => ((SrcW + grid - 1) / grid, (SrcH + grid - 1) / grid);

    /// <summary>Tamanho da janela de saída.</summary>
    public void ResizeOutput(int w, int h)
    {
        OutW = w; OutH = h;
        UpdateDst();
    }

    private void UpdateDst()
    {
        if (SrcW <= 0 || SrcH <= 0 || OutW <= 0 || OutH <= 0) return;
        double scale = Math.Min(OutW / (double)SrcW, OutH / (double)SrcH);
        int dw = Math.Max(1, (int)Math.Round(SrcW * scale)), dh = Math.Max(1, (int)Math.Round(SrcH * scale));
        Dst = new UpscaleRect((OutW - dw) / 2, (OutH - dh) / 2, dw, dh);
    }

    /// <summary>Textura de envio pela CPU (captura sem texture_from_pixmap), no tamanho da origem, em BGRA.</summary>
    public void UploadBgra(IntPtr data, int w, int h)
    {
        if (_upload == 0 || w != SrcW || h != SrcH)
        {
            Gl.DeleteTexture(ref _upload);
            _upload = Gl.Texture(w, h, Gl.RGBA8, Gl.BGRA, Gl.UNSIGNED_BYTE, false);
        }
        Gl.BindTexture(Gl.TEXTURE_2D, _upload);
        Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, w, h, Gl.BGRA, Gl.UNSIGNED_BYTE, (void*)data);
    }

    public uint UploadTexture => _upload;

    /// <summary>Copia a captura (já ligada à textura <paramref name="tex"/>) para o próximo lugar do anel.</summary>
    public void CopyIn(uint tex, bool flipSrc, bool withLuma)
    {
        int next = (_cur + 1) & 1;
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, _colorFb[next]);
        Gl.Viewport(0, 0, SrcW, SrcH);
        _copy.Use();
        Bind(0, tex);
        Gl.Uniform1i(_copy["uSrc"], 0);
        Gl.Uniform1i(_copy["uFlipSrc"], flipSrc ? 1 : 0);
        Gl.Uniform2i(_copy["uSize"], SrcW, SrcH);
        Draw();
        _cur = next;
        _frames++;
        if (withLuma) MakeLuma(_cur);
    }

    private void MakeLuma(int slot)
    {
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, _lumaFb[slot]);
        Gl.Viewport(0, 0, SrcW, SrcH);
        _luma.Use();
        Bind(0, _color[slot]);
        Gl.Uniform1i(_luma["uSrc"], 0);
        Draw();
        Gl.BindTexture(Gl.TEXTURE_2D, _lumaTex[slot]);
        Gl.GenerateMipmap(Gl.TEXTURE_2D);
    }

    /// <summary>Garante a luma do quadro anterior (ex.: a geração de quadros acabou de ser ligada).</summary>
    public void EnsurePrevLuma()
    {
        if (_frames >= 2) MakeLuma((_cur + 1) & 1);
    }

    /// <summary>Fluxo óptico do quadro anterior para o atual (pirâmide + suavização guiada pelo custo).</summary>
    public void ComputeFlow()
    {
        int prev = (_cur + 1) & 1;
        for (int i = 0; i < FlowSteps.Length; i++)
        {
            var (level, grid) = FlowSteps[i];
            var (fw, fh) = FlowSize(grid);
            var p = i == 0 ? _search : _refine;
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, _flowFb[i]);
            Gl.Viewport(0, 0, fw, fh);
            p.Use();
            Bind(0, _lumaTex[prev]);
            Bind(1, _lumaTex[_cur]);
            Gl.Uniform1i(p["uPrev"], 0);
            Gl.Uniform1i(p["uCur"], 1);
            Gl.Uniform1i(p["uLevel"], level);
            Gl.Uniform1f(p["uGrid"], grid);
            if (i == 0) Gl.Uniform1i(p["uRadius"], SearchRadius);
            else
            {
                Bind(2, _flow[i - 1]);
                Gl.Uniform1i(p["uParent"], 2);
                Gl.Uniform1f(p["uParentGrid"], FlowSteps[i - 1].Grid);
            }
            Draw();
        }
        var (mw, mh) = FlowSize(FlowGrid);
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, _flowMedFb);
        Gl.Viewport(0, 0, mw, mh);
        _smooth.Use();
        Bind(0, _lumaTex[prev]);
        Bind(1, _lumaTex[_cur]);
        Bind(2, _flow[FlowSteps.Length - 1]);
        Gl.Uniform1i(_smooth["uPrev"], 0);
        Gl.Uniform1i(_smooth["uCur"], 1);
        Gl.Uniform1i(_smooth["uFlow"], 2);
        Gl.Uniform1i(_smooth["uLevel"], 0);
        Gl.Uniform1f(_smooth["uGrid"], FlowGrid);
        Draw();
    }

    /// <summary>Monta o quadro do meio (t entre anterior e atual) em MidColor.</summary>
    public void RenderInterp(float t)
    {
        int prev = (_cur + 1) & 1;
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, _midFb);
        Gl.Viewport(0, 0, SrcW, SrcH);
        _interp.Use();
        Bind(0, _color[prev]);
        Bind(1, _color[_cur]);
        Bind(2, _lumaTex[prev]);
        Bind(3, _lumaTex[_cur]);
        Bind(4, _flowMed);
        Gl.Uniform1i(_interp["uPrevC"], 0);
        Gl.Uniform1i(_interp["uCurC"], 1);
        Gl.Uniform1i(_interp["uPrevL"], 2);
        Gl.Uniform1i(_interp["uCurL"], 3);
        Gl.Uniform1i(_interp["uFlow"], 4);
        Gl.Uniform1f(_interp["uGrid"], FlowGrid);
        Gl.Uniform1f(_interp["uT"], t);
        Draw();
    }

    /// <summary>Escala a textura (tamanho da origem) para a janela, com faixas pretas, no filtro escolhido.</summary>
    public void Present(uint src, UpscaleFilter filter, float sharpness)
    {
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
        Gl.Viewport(0, 0, OutW, OutH);
        Gl.ClearColor(0, 0, 0, 1);
        Gl.Clear(Gl.COLOR_BUFFER_BIT);
        var d = Dst;
        int vx = d.X, vy = OutH - d.Y - d.Height; // origem da área no framebuffer da janela (y para cima)
        // Reduzir (janela do jogo maior que a saída) ou tamanho igual: os filtros de aumento não se aplicam.
        if (d.Width <= SrcW || d.Height <= SrcH) filter = UpscaleFilter.Linear;

        switch (filter)
        {
            case UpscaleFilter.Fsr:
                if (_easuTex == 0 || _easuW != d.Width || _easuH != d.Height)
                {
                    Gl.DeleteFramebuffer(ref _easuFb);
                    Gl.DeleteTexture(ref _easuTex);
                    _easuTex = Gl.Texture(d.Width, d.Height, Gl.RGBA8, Gl.RGBA, Gl.UNSIGNED_BYTE, false);
                    _easuFb = Gl.FramebufferFor(_easuTex);
                    _easuW = d.Width; _easuH = d.Height;
                }
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, _easuFb);
                Gl.Viewport(0, 0, d.Width, d.Height);
                _easu.Use();
                Bind(0, src);
                Gl.Uniform1i(_easu["uSrc"], 0);
                Gl.Uniform2f(_easu["uInSize"], SrcW, SrcH);
                Out(_easu, 0, 0, d.Width, d.Height, false);
                Draw();

                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                Gl.Viewport(vx, vy, d.Width, d.Height);
                _rcas.Use();
                Bind(0, _easuTex);
                Gl.Uniform1i(_rcas["uSrc"], 0);
                // Nitidez 0..1 → "stops" do RCAS: 1 = 0 stops (máxima), 0 → sem nitidez.
                Gl.Uniform1f(_rcas["uSharp"], sharpness <= 0.001f ? 0f : MathF.Pow(2f, -(1f - sharpness) * 2.5f));
                Out(_rcas, vx, vy, d.Width, d.Height, true);
                Draw();
                break;

            case UpscaleFilter.Nis:
                Gl.Viewport(vx, vy, d.Width, d.Height);
                _nis.Use();
                Bind(0, src);
                Bind(1, _coefTex);
                Gl.Uniform1i(_nis["uSrc"], 0);
                Gl.Uniform1i(_nis["uCoef"], 1);
                Gl.Uniform2f(_nis["uInSize"], SrcW, SrcH);
                var c = NisShaders.Config(sharpness);
                Gl.Uniform1f(_nis["kDetectRatio"], c.DetectRatio);
                Gl.Uniform1f(_nis["kDetectThres"], c.DetectThres);
                Gl.Uniform1f(_nis["kMinContrastRatio"], c.MinContrastRatio);
                Gl.Uniform1f(_nis["kRatioNorm"], c.RatioNorm);
                Gl.Uniform1f(_nis["kSharpStartY"], c.SharpStartY);
                Gl.Uniform1f(_nis["kSharpScaleY"], c.SharpScaleY);
                Gl.Uniform1f(_nis["kSharpStrengthMin"], c.SharpStrengthMin);
                Gl.Uniform1f(_nis["kSharpStrengthScale"], c.SharpStrengthScale);
                Gl.Uniform1f(_nis["kSharpLimitMin"], c.SharpLimitMin);
                Gl.Uniform1f(_nis["kSharpLimitScale"], c.SharpLimitScale);
                Out(_nis, vx, vy, d.Width, d.Height, true);
                Draw();
                break;

            default:
                Gl.Viewport(vx, vy, d.Width, d.Height);
                _linear.Use();
                Bind(0, src);
                Gl.Uniform1i(_linear["uSrc"], 0);
                Out(_linear, vx, vy, d.Width, d.Height, true);
                Draw();
                break;
        }
    }

    /// <summary>Texto curto no canto de cima à esquerda da janela (estatísticas).</summary>
    public void DrawText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int n = Math.Min(64, text.Length);
        int* glyphs = stackalloc int[64];
        for (int i = 0; i < n; i++) glyphs[i] = Shaders.Glyph(text[i]);
        float scale = Math.Max(2, OutH / 360); // 3 px a 1080p
        int boxW = (int)((n * 4 + 3) * scale), boxH = (int)(9 * scale);
        int margin = (int)(6 * scale);
        int bx = margin, by = OutH - margin - boxH;
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
        Gl.Viewport(bx, by, boxW, boxH);
        Gl.Enable(Gl.BLEND);
        Gl.BlendFunc(Gl.SRC_ALPHA, Gl.ONE_MINUS_SRC_ALPHA);
        _text.Use();
        Gl.Uniform1iv(_text["uGlyph"], 64, glyphs);
        Gl.Uniform1i(_text["uLen"], n);
        Gl.Uniform2f(_text["uBoxOrigin"], bx, by);
        Gl.Uniform2f(_text["uBox"], boxW, boxH);
        Gl.Uniform1f(_text["uScale"], scale);
        Draw();
        Gl.Disable(Gl.BLEND);
    }

    /// <summary>Lê a janela inteira (RGB, linhas de cima para baixo). Só para testes (PHANTOM_UPSCALE_DUMP).</summary>
    public byte[] ReadWindow()
    {
        var px = new byte[OutW * OutH * 4];
        Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
        fixed (byte* p = px) Gl.ReadPixels(0, 0, OutW, OutH, Gl.RGBA, Gl.UNSIGNED_BYTE, p);
        var rgb = new byte[OutW * OutH * 3];
        for (int y = 0; y < OutH; y++)
        {
            int src = (OutH - 1 - y) * OutW * 4, dst = y * OutW * 3;
            for (int x = 0; x < OutW; x++)
            {
                rgb[dst + x * 3] = px[src + x * 4];
                rgb[dst + x * 3 + 1] = px[src + x * 4 + 1];
                rgb[dst + x * 3 + 2] = px[src + x * 4 + 2];
            }
        }
        return rgb;
    }

    private static void Out(Prog p, float ox, float oy, float w, float h, bool flip)
    {
        Gl.Uniform2f(p["uOrigin"], ox, oy);
        Gl.Uniform2f(p["uOutSize"], w, h);
        Gl.Uniform1i(p["uFlip"], flip ? 1 : 0);
    }

    private static void Bind(int unit, uint tex)
    {
        Gl.ActiveTexture(Gl.TEXTURE0 + (uint)unit);
        Gl.BindTexture(Gl.TEXTURE_2D, tex);
    }

    private void Draw()
    {
        Gl.BindVertexArray(_vao);
        Gl.DrawArrays(Gl.TRIANGLES, 0, 3);
    }

    private void FreeSource()
    {
        for (int i = 0; i < 2; i++)
        {
            Gl.DeleteFramebuffer(ref _colorFb[i]);
            Gl.DeleteTexture(ref _color[i]);
            Gl.DeleteFramebuffer(ref _lumaFb[i]);
            Gl.DeleteTexture(ref _lumaTex[i]);
        }
        for (int i = 0; i < _flow.Length; i++)
        {
            Gl.DeleteFramebuffer(ref _flowFb[i]);
            Gl.DeleteTexture(ref _flow[i]);
        }
        Gl.DeleteFramebuffer(ref _flowMedFb);
        Gl.DeleteTexture(ref _flowMed);
        Gl.DeleteFramebuffer(ref _midFb);
        Gl.DeleteTexture(ref _mid);
        SrcW = SrcH = 0;
    }

    public void Dispose()
    {
        FreeSource();
        Gl.DeleteTexture(ref _upload);
        Gl.DeleteFramebuffer(ref _easuFb);
        Gl.DeleteTexture(ref _easuTex);
        Gl.DeleteTexture(ref _coefTex);
        foreach (var p in new[] { _copy, _linear, _easu, _rcas, _nis, _luma, _search, _refine, _smooth, _interp, _text })
            if (p != null) Gl.DeleteProgram(p.Id);
        if (_vao != 0) { uint v = _vao; Gl.DeleteVertexArrays(1, &v); _vao = 0; }
    }
}
