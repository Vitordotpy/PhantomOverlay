namespace PhantomOverlay.Upscale.Linux;

/// <summary>
/// Captura da janela do jogo pelo XComposite: a janela é redirecionada (modo automático, o servidor continua desenhando
/// ela na tela) e o conteúdo fica num pixmap só dela, que vira textura sem cópia pela GLX_EXT_texture_from_pixmap.
/// Quadros novos chegam como DamageNotify (XDamage). Sem a extensão da GLX, o pixmap é lido pela CPU (xcb_get_image),
/// bem mais lento. O pixmap precisa ser renomeado sempre que a janela muda de tamanho ou volta a aparecer.
/// </summary>
internal sealed unsafe class X11Capture : IDisposable
{
    private readonly IntPtr _d;
    private readonly ulong _win;
    private readonly bool _tfp;
    private ulong _damage, _pixmap, _glxPixmap;
    private uint _tex;
    private IntPtr _fbConfig;
    private int _fbDepth = -1;
    private bool _bound;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Depth { get; private set; }
    /// <summary>A textura da GLX já vem com a linha 0 no topo (GLX_Y_INVERTED_EXT).</summary>
    public bool YInverted { get; private set; }
    public bool ZeroCopy => _tfp;
    public ulong DamageHandle => _damage;

    public X11Capture(IntPtr d, ulong window, bool tfp)
    {
        _d = d;
        _win = window;
        _tfp = tfp;
        // Avisos de tamanho, sumiço e fechamento da janela do jogo (cada cliente tem sua própria máscara nela).
        Xn.XSelectInput(d, window, Xn.StructureNotifyMask);
        Xn.XCompositeRedirectWindow(d, window, Xn.CompositeRedirectAutomatic);
        _damage = Xn.XDamageCreate(d, window, Xn.XDamageReportNonEmpty);
        Xn.XSync(d, 0);
    }

    /// <summary>
    /// (Re)cria o pixmap da janela. false = a janela está invisível (minimizada) ou não existe mais (Gone = true).
    /// </summary>
    public bool Rebind(out bool gone)
    {
        gone = false;
        ReleasePixmap();
        var viewable = Xn.Viewable(_d, _win);
        if (viewable == null) { gone = true; return false; }
        if (viewable == false) return false;
        var g = Xn.Geometry(_d, _win);
        if (g == null) { gone = true; return false; }
        if (g.Value.W <= 0 || g.Value.H <= 0) return false;
        _pixmap = Xn.XCompositeNameWindowPixmap(_d, _win);
        Xn.XSync(_d, 0);
        if (_pixmap == 0) return false;
        Width = g.Value.W; Height = g.Value.H; Depth = g.Value.Depth;
        if (_tfp)
        {
            ChooseConfig(Depth);
            int* attrs = stackalloc int[]
            {
                Glx.GLX_TEXTURE_TARGET_EXT, Glx.GLX_TEXTURE_2D_EXT,
                Glx.GLX_TEXTURE_FORMAT_EXT, Depth == 32 ? Glx.GLX_TEXTURE_FORMAT_RGBA_EXT : Glx.GLX_TEXTURE_FORMAT_RGB_EXT,
                0,
            };
            _glxPixmap = Glx.glXCreatePixmap(_d, _fbConfig, _pixmap, attrs);
            if (_glxPixmap == 0) throw new UpscaleException(L.T("O driver de vídeo recusou a captura da janela do jogo (GLX)."));
            if (_tex == 0) _tex = Gl.Texture(1, 1, Gl.RGBA8, Gl.RGBA, Gl.UNSIGNED_BYTE, false);
        }
        return true;
    }

    /// <summary>FBConfig que liga um pixmap dessa profundidade como textura 2D.</summary>
    private void ChooseConfig(int depth)
    {
        if (_fbDepth == depth && _fbConfig != IntPtr.Zero) return;
        IntPtr found = IntPtr.Zero;
        foreach (bool single in new[] { true, false })
        {
            int[] attrs =
            {
                Glx.GLX_DRAWABLE_TYPE, Glx.GLX_PIXMAP_BIT,
                depth == 32 ? Glx.GLX_BIND_TO_TEXTURE_RGBA_EXT : Glx.GLX_BIND_TO_TEXTURE_RGB_EXT, 1,
                Glx.GLX_BIND_TO_TEXTURE_TARGETS_EXT, Glx.GLX_TEXTURE_2D_BIT_EXT,
                single ? Glx.GLX_DOUBLEBUFFER : 0, 0,
                0,
            };
            IntPtr list;
            int n;
            fixed (int* a = attrs) list = Glx.glXChooseFBConfig(_d, Xn.XDefaultScreen(_d), a, out n);
            if (list == IntPtr.Zero) continue;
            try
            {
                for (int i = 0; i < n && found == IntPtr.Zero; i++)
                {
                    IntPtr cfg = ((IntPtr*)list)[i];
                    IntPtr vi = Glx.glXGetVisualFromFBConfig(_d, cfg);
                    if (vi == IntPtr.Zero) continue;
                    int vd = *(int*)((byte*)vi + Xn.XVisualInfoDepth);
                    Xn.XFree(vi);
                    if (vd == depth) found = cfg;
                }
            }
            finally { Xn.XFree(list); }
            if (found != IntPtr.Zero) break;
        }
        if (found == IntPtr.Zero)
            throw new UpscaleException(L.F("O driver de vídeo não sabe usar uma janela de {0} bits como textura.", depth));
        Glx.glXGetFBConfigAttrib(_d, found, Glx.GLX_Y_INVERTED_EXT, out int inv);
        YInverted = inv != 0;
        _fbConfig = found;
        _fbDepth = depth;
    }

    /// <summary>Liga o quadro atual à textura da unidade 0 e devolve a textura e se ela tem y para cima.</summary>
    public (uint Tex, bool FlipY) Acquire(Renderer r)
    {
        if (_tfp)
        {
            Gl.ActiveTexture(Gl.TEXTURE0);
            Gl.BindTexture(Gl.TEXTURE_2D, _tex);
            Glx.BindTexImage(_d, _glxPixmap, Glx.GLX_FRONT_LEFT_EXT, IntPtr.Zero);
            _bound = true;
            return (_tex, !YInverted);
        }
        // Sem texture_from_pixmap: lê o pixmap pela CPU (formato ZPixmap, 32 bits por pixel em BGRX).
        var c = Xn.XGetXCBConnection(_d);
        Xn.XFlush(_d);
        IntPtr reply = Xn.xcb_get_image_reply(c, Xn.xcb_get_image(c, 2, (uint)_pixmap, 0, 0, (ushort)Width, (ushort)Height, 0xFFFFFFFF), out IntPtr err);
        if (err != IntPtr.Zero) Xn.free(err);
        if (reply == IntPtr.Zero) return (0, false);
        try
        {
            if (Xn.xcb_get_image_data_length(reply) < Width * Height * 4) return (0, false);
            r.UploadBgra(Xn.xcb_get_image_data(reply), Width, Height);
        }
        finally { Xn.free(reply); }
        return (r.UploadTexture, false);
    }

    public void ReleaseFrame()
    {
        if (!_bound) return;
        Gl.ActiveTexture(Gl.TEXTURE0);
        Gl.BindTexture(Gl.TEXTURE_2D, _tex);
        Glx.ReleaseTexImage(_d, _glxPixmap, Glx.GLX_FRONT_LEFT_EXT);
        _bound = false;
    }

    /// <summary>Rearma o aviso de quadro novo (DamageNotify só volta depois de esvaziar a área danificada).</summary>
    public void Subtract() => Xn.XDamageSubtract(_d, _damage, 0, 0);

    private void ReleasePixmap()
    {
        ReleaseFrame();
        if (_glxPixmap != 0) { Glx.glXDestroyPixmap(_d, _glxPixmap); _glxPixmap = 0; }
        if (_pixmap != 0) { Xn.XFreePixmap(_d, _pixmap); _pixmap = 0; }
    }

    public void Dispose()
    {
        try { ReleasePixmap(); } catch { }
        Gl.DeleteTexture(ref _tex);
        // O Damage some sozinho com a janela; destruir um que já sumiu daria erro do X.
        if (_damage != 0 && Xn.Viewable(_d, _win) != null) Xn.XDamageDestroy(_d, _damage);
        _damage = 0;
        // O redirecionamento automático é desfeito pelo servidor ao fechar a conexão (XCloseDisplay).
    }
}

/// <summary>Falha do motor com mensagem já traduzida para o usuário.</summary>
internal sealed class UpscaleException(string message) : Exception(message);
