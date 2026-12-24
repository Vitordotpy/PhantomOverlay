using System.Runtime.InteropServices;
using System.Text;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// EGL + OpenGL ES 3.0 do papel de parede, nos dois sistemas com o mesmo código de desenho:
/// no Linux, a libEGL do sistema (GLVND: driver da NVIDIA ou Mesa); no Windows, o ANGLE (av_libglesv2.dll, que já vem
/// com o Avalonia e traduz para Direct3D 11). Funções pegas por ponteiro (eglGetProcAddress), sem pacote extra.
/// </summary>
internal static unsafe class Egl
{
    public const int SURFACE_TYPE = 0x3033, WINDOW_BIT = 4, PBUFFER_BIT = 1, RENDERABLE_TYPE = 0x3040, OPENGL_ES3_BIT = 0x40,
        RED_SIZE = 0x3024, GREEN_SIZE = 0x3023, BLUE_SIZE = 0x3022, ALPHA_SIZE = 0x3021, NONE = 0x3038,
        CONTEXT_CLIENT_VERSION = 0x3098, OPENGL_ES_API = 0x30A0, NATIVE_VISUAL_ID = 0x302E, WIDTH = 0x3057, HEIGHT = 0x3056,
        PLATFORM_X11_KHR = 0x31D5, VENDOR = 0x3053, VERSION = 0x3054, EXTENSIONS = 0x3055, SUCCESS = 0x3000, CONFIG_ID = 0x3028;

    public static delegate* unmanaged<nint, nint> GetDisplay;
    public static delegate* unmanaged<int, nint, nint*, nint> GetPlatformDisplayEXT;
    public static delegate* unmanaged<nint, int*, int*, int> Initialize;
    public static delegate* unmanaged<nint, int> Terminate;
    public static delegate* unmanaged<int, int> BindAPI;
    public static delegate* unmanaged<nint, int*, nint*, int, int*, int> ChooseConfig;
    public static delegate* unmanaged<nint, nint, int, int*, int> GetConfigAttrib;
    public static delegate* unmanaged<nint, nint, nint, int*, nint> CreateContext;
    public static delegate* unmanaged<nint, nint, int> DestroyContext;
    public static delegate* unmanaged<nint, nint, nint, int*, nint> CreateWindowSurface;
    public static delegate* unmanaged<nint, nint, int*, nint> CreatePbufferSurface;
    public static delegate* unmanaged<nint, nint, int> DestroySurface;
    public static delegate* unmanaged<nint, nint, nint, nint, int> MakeCurrent;
    public static delegate* unmanaged<nint, nint, int> SwapBuffers;
    public static delegate* unmanaged<nint, int, int> SwapInterval;
    public static delegate* unmanaged<int> GetError;
    public static delegate* unmanaged<nint, int, byte*> QueryString;
    public static delegate* unmanaged<byte*, nint> GetProcAddress;

    private static readonly object _lock = new();
    private static bool _tried;
    private static string? _error;

    /// <summary>Carrega a EGL e as funções do GLES uma vez. false = indisponível (motivo em <paramref name="error"/>).</summary>
    public static bool TryLoad(out string? error)
    {
        lock (_lock)
        {
            if (!_tried)
            {
                _tried = true;
                try { Load(); }
                catch (Exception ex) { _error = ex.Message; }
            }
            error = _error;
            return _error == null;
        }
    }

    private static void Load()
    {
        nint lib;
        if (OperatingSystem.IsWindows())
        {
            string angle = Path.Combine(AppContext.BaseDirectory, "av_libglesv2.dll");
            if (!NativeLibrary.TryLoad(angle, out lib) && !NativeLibrary.TryLoad("av_libglesv2.dll", out lib))
                throw new InvalidOperationException(L.T("O ANGLE (av_libglesv2.dll) não foi encontrado na pasta do app."));
        }
        else if (!NativeLibrary.TryLoad("libEGL.so.1", out lib))
            throw new InvalidOperationException(L.T("A biblioteca EGL (libEGL.so.1) não foi encontrada. Instale o driver de vídeo (Mesa ou NVIDIA)."));

        nint F(string n) => NativeLibrary.TryGetExport(lib, n, out nint p) ? p : throw new InvalidOperationException("EGL: falta " + n);
        GetProcAddress = (delegate* unmanaged<byte*, nint>)F("eglGetProcAddress");
        GetDisplay = (delegate* unmanaged<nint, nint>)F("eglGetDisplay");
        Initialize = (delegate* unmanaged<nint, int*, int*, int>)F("eglInitialize");
        Terminate = (delegate* unmanaged<nint, int>)F("eglTerminate");
        BindAPI = (delegate* unmanaged<int, int>)F("eglBindAPI");
        ChooseConfig = (delegate* unmanaged<nint, int*, nint*, int, int*, int>)F("eglChooseConfig");
        GetConfigAttrib = (delegate* unmanaged<nint, nint, int, int*, int>)F("eglGetConfigAttrib");
        CreateContext = (delegate* unmanaged<nint, nint, nint, int*, nint>)F("eglCreateContext");
        DestroyContext = (delegate* unmanaged<nint, nint, int>)F("eglDestroyContext");
        CreateWindowSurface = (delegate* unmanaged<nint, nint, nint, int*, nint>)F("eglCreateWindowSurface");
        CreatePbufferSurface = (delegate* unmanaged<nint, nint, int*, nint>)F("eglCreatePbufferSurface");
        DestroySurface = (delegate* unmanaged<nint, nint, int>)F("eglDestroySurface");
        MakeCurrent = (delegate* unmanaged<nint, nint, nint, nint, int>)F("eglMakeCurrent");
        SwapBuffers = (delegate* unmanaged<nint, nint, int>)F("eglSwapBuffers");
        SwapInterval = (delegate* unmanaged<nint, int, int>)F("eglSwapInterval");
        GetError = (delegate* unmanaged<int>)F("eglGetError");
        QueryString = (delegate* unmanaged<nint, int, byte*>)F("eglQueryString");
        GetPlatformDisplayEXT = (delegate* unmanaged<int, nint, nint*, nint>)Proc("eglGetPlatformDisplayEXT");
        Gles.Load(Proc);
    }

    public static nint Proc(string name)
    {
        Span<byte> b = stackalloc byte[128];
        int n = Encoding.ASCII.GetBytes(name, b);
        b[n] = 0;
        fixed (byte* p = b) return GetProcAddress(p);
    }

    public static string Str(nint display, int what) => Marshal.PtrToStringAnsi((nint)QueryString(display, what)) ?? "";

    public static string LastError() => $"0x{GetError():X}";
}

/// <summary>
/// Uma conexão EGL com um contexto GLES 3.0. As superfícies (janelas do papel de parede ou um pbuffer para miniaturas)
/// usam a mesma configuração, então o contexto troca de uma para a outra sem recriar texturas.
/// </summary>
internal sealed unsafe class EglContext : IDisposable
{
    public nint Display { get; private set; }
    public nint Config { get; private set; }
    public nint Context { get; private set; }
    /// <summary>Visual X11 que a configuração pede para a janela (0 = qualquer).</summary>
    public int NativeVisualId { get; private set; }
    public string Description { get; private set; } = "";
    private nint _pbuffer;

    /// <summary>
    /// <paramref name="nativeDisplay"/>: no Linux, o Display* do Xlib; no Windows, 0 (o ANGLE usa o Direct3D 11).
    /// <paramref name="window"/>: false = só pbuffer (miniaturas, sem janela).
    /// </summary>
    public EglContext(nint nativeDisplay, bool window)
    {
        if (!Egl.TryLoad(out var why)) throw new InvalidOperationException(why);
        nint d = 0;
        if (OperatingSystem.IsLinux() && nativeDisplay != 0 && Egl.GetPlatformDisplayEXT != null)
            d = Egl.GetPlatformDisplayEXT(Egl.PLATFORM_X11_KHR, nativeDisplay, null);
        if (d == 0) d = Egl.GetDisplay(nativeDisplay);
        if (d == 0) throw new InvalidOperationException("eglGetDisplay: " + Egl.LastError());
        int major, minor;
        if (Egl.Initialize(d, &major, &minor) == 0) throw new InvalidOperationException("eglInitialize: " + Egl.LastError());
        Display = d;
        if (Egl.BindAPI(Egl.OPENGL_ES_API) == 0) throw new InvalidOperationException("eglBindAPI: " + Egl.LastError());

        int* attrs = stackalloc int[]
        {
            Egl.SURFACE_TYPE, window ? Egl.WINDOW_BIT | Egl.PBUFFER_BIT : Egl.PBUFFER_BIT, Egl.RENDERABLE_TYPE, Egl.OPENGL_ES3_BIT,
            Egl.RED_SIZE, 8, Egl.GREEN_SIZE, 8, Egl.BLUE_SIZE, 8, Egl.NONE,
        };
        nint* cfgs = stackalloc nint[64];
        int n;
        if (Egl.ChooseConfig(d, attrs, cfgs, 64, &n) == 0 || n == 0)
            throw new InvalidOperationException(L.T("A placa de vídeo não oferece OpenGL ES 3.0 por EGL."));
        // Prefere sem alfa (a janela é opaca) e a primeira (a EGL ordena da melhor para a pior).
        nint cfg = cfgs[0];
        for (int i = 0; i < n; i++)
        {
            int a;
            Egl.GetConfigAttrib(d, cfgs[i], Egl.ALPHA_SIZE, &a);
            if (a == 0) { cfg = cfgs[i]; break; }
        }
        Config = cfg;
        int vis;
        Egl.GetConfigAttrib(d, cfg, Egl.NATIVE_VISUAL_ID, &vis);
        NativeVisualId = vis;

        int* ctxAttrs = stackalloc int[] { Egl.CONTEXT_CLIENT_VERSION, 3, Egl.NONE };
        Context = Egl.CreateContext(d, cfg, 0, ctxAttrs);
        if (Context == 0) throw new InvalidOperationException("eglCreateContext: " + Egl.LastError());
        // Contexto atual com um pbuffer pequeno: dá para criar texturas e programas antes de haver janela.
        int* pb = stackalloc int[] { Egl.WIDTH, 16, Egl.HEIGHT, 16, Egl.NONE };
        _pbuffer = Egl.CreatePbufferSurface(d, cfg, pb);
        MakeCurrent(_pbuffer);
        Description = $"EGL {major}.{minor} ({Egl.Str(d, Egl.VENDOR)}) · {Gles.Str(Gles.RENDERER)} · {Gles.Str(Gles.VERSION)}";
    }

    public nint CreateWindowSurface(nint nativeWindow)
    {
        int* attrs = stackalloc int[] { Egl.NONE };
        nint s = Egl.CreateWindowSurface(Display, Config, nativeWindow, attrs);
        if (s == 0) throw new InvalidOperationException("eglCreateWindowSurface: " + Egl.LastError());
        return s;
    }

    public nint CreatePbuffer(int w, int h)
    {
        int* attrs = stackalloc int[] { Egl.WIDTH, w, Egl.HEIGHT, h, Egl.NONE };
        nint s = Egl.CreatePbufferSurface(Display, Config, attrs);
        if (s == 0) throw new InvalidOperationException("eglCreatePbufferSurface: " + Egl.LastError());
        return s;
    }

    public void DestroySurface(nint s)
    {
        if (s == 0) return;
        if (Egl.MakeCurrent(Display, _pbuffer, _pbuffer, Context) == 0) Egl.MakeCurrent(Display, 0, 0, Context);
        Egl.DestroySurface(Display, s);
    }

    /// <summary>Torna a superfície atual (0 = o pbuffer interno).</summary>
    public void MakeCurrent(nint surface)
    {
        nint s = surface == 0 ? _pbuffer : surface;
        if (Egl.MakeCurrent(Display, s, s, Context) == 0) throw new InvalidOperationException("eglMakeCurrent: " + Egl.LastError());
    }

    public bool Swap(nint surface) => Egl.SwapBuffers(Display, surface) != 0;

    public void Dispose()
    {
        if (Display == 0) return;
        Egl.MakeCurrent(Display, 0, 0, 0);
        if (_pbuffer != 0) Egl.DestroySurface(Display, _pbuffer);
        if (Context != 0) Egl.DestroyContext(Display, Context);
        // No Windows a EGLDisplay padrão do ANGLE é uma só no processo (miniaturas e motor): terminar derrubaria a outra.
        // No Linux ela é da nossa conexão X, que fecha logo depois.
        if (!OperatingSystem.IsWindows()) Egl.Terminate(Display);
        Display = 0;
    }
}

/// <summary>Funções do OpenGL ES 3.0 usadas pelo papel de parede (ponteiros carregados pela EGL).</summary>
internal static unsafe class Gles
{
    public const uint TEXTURE_2D = 0x0DE1, TEXTURE_MIN_FILTER = 0x2801, TEXTURE_MAG_FILTER = 0x2800, LINEAR = 0x2601,
        LINEAR_MIPMAP_LINEAR = 0x2703, TEXTURE_WRAP_S = 0x2802, TEXTURE_WRAP_T = 0x2803, CLAMP_TO_EDGE = 0x812F,
        RGBA8 = 0x8058, RGBA = 0x1908, UNSIGNED_BYTE = 0x1401, R8 = 0x8229, RED = 0x1903, RG8 = 0x822B, RG = 0x8227,
        TRIANGLES = 4, COLOR_BUFFER_BIT = 0x4000, VERTEX_SHADER = 0x8B31, FRAGMENT_SHADER = 0x8B30, COMPILE_STATUS = 0x8B81,
        LINK_STATUS = 0x8B82, INFO_LOG_LENGTH = 0x8B84, TEXTURE0 = 0x84C0, VERSION = 0x1F02, RENDERER = 0x1F01,
        UNPACK_ALIGNMENT = 0x0CF5, UNPACK_ROW_LENGTH = 0x0CF2, PACK_ALIGNMENT = 0x0D05, MAX_TEXTURE_SIZE = 0x0D33;

    public static delegate* unmanaged<uint, byte*> GetString;
    public static delegate* unmanaged<uint> GetError;
    public static delegate* unmanaged<uint, int*, void> GetIntegerv;
    public static delegate* unmanaged<int, int, int, int, void> Viewport;
    public static delegate* unmanaged<float, float, float, float, void> ClearColor;
    public static delegate* unmanaged<uint, void> Clear;
    public static delegate* unmanaged<void> Finish;
    public static delegate* unmanaged<void> Flush;
    public static delegate* unmanaged<int, uint*, void> GenTextures;
    public static delegate* unmanaged<int, uint*, void> DeleteTextures;
    public static delegate* unmanaged<uint, uint, void> BindTexture;
    public static delegate* unmanaged<uint, uint, int, void> TexParameteri;
    public static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexImage2D;
    public static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexSubImage2D;
    public static delegate* unmanaged<uint, void> GenerateMipmap;
    public static delegate* unmanaged<uint, int, void> PixelStorei;
    public static delegate* unmanaged<uint, void> ActiveTexture;
    public static delegate* unmanaged<int, int, int, int, uint, uint, void*, void> ReadPixels;
    public static delegate* unmanaged<uint, uint> CreateShader;
    public static delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
    public static delegate* unmanaged<uint, void> CompileShader;
    public static delegate* unmanaged<uint, uint, int*, void> GetShaderiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog;
    public static delegate* unmanaged<uint, void> DeleteShader;
    public static delegate* unmanaged<uint> CreateProgram;
    public static delegate* unmanaged<uint, uint, void> AttachShader;
    public static delegate* unmanaged<uint, void> LinkProgram;
    public static delegate* unmanaged<uint, uint, int*, void> GetProgramiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetProgramInfoLog;
    public static delegate* unmanaged<uint, void> DeleteProgram;
    public static delegate* unmanaged<uint, void> UseProgram;
    public static delegate* unmanaged<uint, byte*, int> GetUniformLocation;
    public static delegate* unmanaged<int, int, void> Uniform1i;
    public static delegate* unmanaged<int, float, void> Uniform1f;
    public static delegate* unmanaged<int, float, float, void> Uniform2f;
    public static delegate* unmanaged<int, float, float, float, void> Uniform3f;
    public static delegate* unmanaged<int, float, float, float, float, void> Uniform4f;
    public static delegate* unmanaged<int, int, byte, float*, void> UniformMatrix3fv;
    public static delegate* unmanaged<int, uint*, void> GenVertexArrays;
    public static delegate* unmanaged<int, uint*, void> DeleteVertexArrays;
    public static delegate* unmanaged<uint, void> BindVertexArray;
    public static delegate* unmanaged<uint, int, int, void> DrawArrays;

    public static void Load(Func<string, nint> proc)
    {
        nint F(string n) { nint p = proc(n); return p != 0 ? p : throw new InvalidOperationException("GLES: falta " + n); }
        GetString = (delegate* unmanaged<uint, byte*>)F("glGetString");
        GetError = (delegate* unmanaged<uint>)F("glGetError");
        GetIntegerv = (delegate* unmanaged<uint, int*, void>)F("glGetIntegerv");
        Viewport = (delegate* unmanaged<int, int, int, int, void>)F("glViewport");
        ClearColor = (delegate* unmanaged<float, float, float, float, void>)F("glClearColor");
        Clear = (delegate* unmanaged<uint, void>)F("glClear");
        Finish = (delegate* unmanaged<void>)F("glFinish");
        Flush = (delegate* unmanaged<void>)F("glFlush");
        GenTextures = (delegate* unmanaged<int, uint*, void>)F("glGenTextures");
        DeleteTextures = (delegate* unmanaged<int, uint*, void>)F("glDeleteTextures");
        BindTexture = (delegate* unmanaged<uint, uint, void>)F("glBindTexture");
        TexParameteri = (delegate* unmanaged<uint, uint, int, void>)F("glTexParameteri");
        TexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)F("glTexImage2D");
        TexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)F("glTexSubImage2D");
        GenerateMipmap = (delegate* unmanaged<uint, void>)F("glGenerateMipmap");
        PixelStorei = (delegate* unmanaged<uint, int, void>)F("glPixelStorei");
        ActiveTexture = (delegate* unmanaged<uint, void>)F("glActiveTexture");
        ReadPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)F("glReadPixels");
        CreateShader = (delegate* unmanaged<uint, uint>)F("glCreateShader");
        ShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)F("glShaderSource");
        CompileShader = (delegate* unmanaged<uint, void>)F("glCompileShader");
        GetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)F("glGetShaderiv");
        GetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)F("glGetShaderInfoLog");
        DeleteShader = (delegate* unmanaged<uint, void>)F("glDeleteShader");
        CreateProgram = (delegate* unmanaged<uint>)F("glCreateProgram");
        AttachShader = (delegate* unmanaged<uint, uint, void>)F("glAttachShader");
        LinkProgram = (delegate* unmanaged<uint, void>)F("glLinkProgram");
        GetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)F("glGetProgramiv");
        GetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)F("glGetProgramInfoLog");
        DeleteProgram = (delegate* unmanaged<uint, void>)F("glDeleteProgram");
        UseProgram = (delegate* unmanaged<uint, void>)F("glUseProgram");
        GetUniformLocation = (delegate* unmanaged<uint, byte*, int>)F("glGetUniformLocation");
        Uniform1i = (delegate* unmanaged<int, int, void>)F("glUniform1i");
        Uniform1f = (delegate* unmanaged<int, float, void>)F("glUniform1f");
        Uniform2f = (delegate* unmanaged<int, float, float, void>)F("glUniform2f");
        Uniform3f = (delegate* unmanaged<int, float, float, float, void>)F("glUniform3f");
        Uniform4f = (delegate* unmanaged<int, float, float, float, float, void>)F("glUniform4f");
        UniformMatrix3fv = (delegate* unmanaged<int, int, byte, float*, void>)F("glUniformMatrix3fv");
        GenVertexArrays = (delegate* unmanaged<int, uint*, void>)F("glGenVertexArrays");
        DeleteVertexArrays = (delegate* unmanaged<int, uint*, void>)F("glDeleteVertexArrays");
        BindVertexArray = (delegate* unmanaged<uint, void>)F("glBindVertexArray");
        DrawArrays = (delegate* unmanaged<uint, int, int, void>)F("glDrawArrays");
    }

    public static string Str(uint name) => Marshal.PtrToStringAnsi((nint)GetString(name)) ?? "";

    public static int Uniform(uint prog, string name)
    {
        Span<byte> b = stackalloc byte[64];
        int n = Encoding.ASCII.GetBytes(name, b);
        b[n] = 0;
        fixed (byte* p = b) return GetUniformLocation(prog, p);
    }

    /// <summary>Compila e liga um programa; erro = exceção com o log do compilador (linhas do código do usuário, se for o caso).</summary>
    public static uint Program(string vs, string fs)
    {
        uint v = Compile(VERTEX_SHADER, vs), f = 0;
        try { f = Compile(FRAGMENT_SHADER, fs); }
        catch { DeleteShader(v); throw; }
        uint p = CreateProgram();
        AttachShader(p, v);
        AttachShader(p, f);
        LinkProgram(p);
        DeleteShader(v);
        DeleteShader(f);
        int ok;
        GetProgramiv(p, LINK_STATUS, &ok);
        if (ok == 0)
        {
            string log = Log(p, true);
            DeleteProgram(p);
            throw new InvalidOperationException(log);
        }
        return p;
    }

    private static uint Compile(uint type, string src)
    {
        uint s = CreateShader(type);
        var bytes = Encoding.UTF8.GetBytes(src);
        fixed (byte* b = bytes)
        {
            byte* pb = b;
            int len = bytes.Length;
            ShaderSource(s, 1, &pb, &len);
        }
        CompileShader(s);
        int ok;
        GetShaderiv(s, COMPILE_STATUS, &ok);
        if (ok != 0) return s;
        string log = Log(s, false);
        DeleteShader(s);
        throw new InvalidOperationException(log);
    }

    private static string Log(uint obj, bool program)
    {
        int n;
        if (program) GetProgramiv(obj, INFO_LOG_LENGTH, &n); else GetShaderiv(obj, INFO_LOG_LENGTH, &n);
        var buf = new byte[Math.Max(1, n)];
        fixed (byte* b = buf)
            if (program) GetProgramInfoLog(obj, buf.Length, null, b); else GetShaderInfoLog(obj, buf.Length, null, b);
        return Encoding.UTF8.GetString(buf).TrimEnd('\0').Trim();
    }

    public static uint NewTexture(bool mipmaps = false)
    {
        uint t;
        GenTextures(1, &t);
        BindTexture(TEXTURE_2D, t);
        TexParameteri(TEXTURE_2D, TEXTURE_MIN_FILTER, (int)(mipmaps ? LINEAR_MIPMAP_LINEAR : LINEAR));
        TexParameteri(TEXTURE_2D, TEXTURE_MAG_FILTER, (int)LINEAR);
        TexParameteri(TEXTURE_2D, TEXTURE_WRAP_S, (int)CLAMP_TO_EDGE);
        TexParameteri(TEXTURE_2D, TEXTURE_WRAP_T, (int)CLAMP_TO_EDGE);
        return t;
    }

    public static void DeleteTexture(ref uint t)
    {
        if (t == 0) return;
        uint x = t;
        DeleteTextures(1, &x);
        t = 0;
    }
}
