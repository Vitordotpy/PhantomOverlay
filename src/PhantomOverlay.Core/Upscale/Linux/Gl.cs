using System.Runtime.InteropServices;
using System.Text;

namespace PhantomOverlay.Upscale.Linux;

/// <summary>GLX (libGL.so.1, que no driver da NVIDIA e no Mesa é o GLVND) por P/Invoke, sem pacote extra.</summary>
internal static unsafe class Glx
{
    private const string Lib = "libGL.so.1";

    public const int GLX_RGBA_TYPE = 0x8014, GLX_DRAWABLE_TYPE = 0x8010, GLX_RENDER_TYPE = 0x8011, GLX_X_RENDERABLE = 0x8012,
        GLX_X_VISUAL_TYPE = 0x22, GLX_TRUE_COLOR = 0x8002, GLX_WINDOW_BIT = 1, GLX_PIXMAP_BIT = 2, GLX_RGBA_BIT = 1,
        GLX_DOUBLEBUFFER = 5, GLX_RED_SIZE = 8, GLX_GREEN_SIZE = 9, GLX_BLUE_SIZE = 10, GLX_ALPHA_SIZE = 11, GLX_DEPTH_SIZE = 12;
    // GLX_EXT_texture_from_pixmap
    public const int GLX_BIND_TO_TEXTURE_RGB_EXT = 0x20D0, GLX_BIND_TO_TEXTURE_RGBA_EXT = 0x20D1, GLX_BIND_TO_TEXTURE_TARGETS_EXT = 0x20D3,
        GLX_Y_INVERTED_EXT = 0x20D4, GLX_TEXTURE_FORMAT_EXT = 0x20D5, GLX_TEXTURE_TARGET_EXT = 0x20D6, GLX_TEXTURE_FORMAT_RGB_EXT = 0x20D9,
        GLX_TEXTURE_FORMAT_RGBA_EXT = 0x20DA, GLX_TEXTURE_2D_BIT_EXT = 2, GLX_TEXTURE_2D_EXT = 0x20DC, GLX_FRONT_LEFT_EXT = 0x20DE;

    [DllImport(Lib)] public static extern int glXQueryExtension(IntPtr d, out int err, out int ev);
    [DllImport(Lib)] public static extern int glXQueryVersion(IntPtr d, out int major, out int minor);
    [DllImport(Lib)] public static extern IntPtr glXQueryExtensionsString(IntPtr d, int screen);
    [DllImport(Lib)] public static extern IntPtr glXChooseFBConfig(IntPtr d, int screen, int* attrs, out int n);
    [DllImport(Lib)] public static extern int glXGetFBConfigAttrib(IntPtr d, IntPtr cfg, int attr, out int value);
    [DllImport(Lib)] public static extern IntPtr glXGetVisualFromFBConfig(IntPtr d, IntPtr cfg);
    [DllImport(Lib)] public static extern IntPtr glXCreateNewContext(IntPtr d, IntPtr cfg, int renderType, IntPtr share, int direct);
    [DllImport(Lib)] public static extern int glXMakeContextCurrent(IntPtr d, ulong draw, ulong read, IntPtr ctx);
    [DllImport(Lib)] public static extern void glXDestroyContext(IntPtr d, IntPtr ctx);
    [DllImport(Lib)] public static extern void glXSwapBuffers(IntPtr d, ulong drawable);
    [DllImport(Lib)] public static extern ulong glXCreateWindow(IntPtr d, IntPtr cfg, ulong win, int* attrs);
    [DllImport(Lib)] public static extern void glXDestroyWindow(IntPtr d, ulong win);
    [DllImport(Lib)] public static extern ulong glXCreatePixmap(IntPtr d, IntPtr cfg, ulong pixmap, int* attrs);
    [DllImport(Lib)] public static extern void glXDestroyPixmap(IntPtr d, ulong pixmap);
    [DllImport(Lib)] public static extern IntPtr glXGetProcAddressARB(string name);

    public static string Extensions(IntPtr d) => Marshal.PtrToStringAnsi(glXQueryExtensionsString(d, Xn.XDefaultScreen(d))) ?? "";

    public static delegate* unmanaged<IntPtr, ulong, int, IntPtr, void> BindTexImage;
    public static delegate* unmanaged<IntPtr, ulong, int, void> ReleaseTexImage;
    public static delegate* unmanaged<IntPtr, ulong, int, void> SwapIntervalEXT;
    public static delegate* unmanaged<uint, int> SwapIntervalMESA;
    public static delegate* unmanaged<int, int> SwapIntervalSGI;

    public static void LoadExtensions()
    {
        BindTexImage = (delegate* unmanaged<IntPtr, ulong, int, IntPtr, void>)glXGetProcAddressARB("glXBindTexImageEXT");
        ReleaseTexImage = (delegate* unmanaged<IntPtr, ulong, int, void>)glXGetProcAddressARB("glXReleaseTexImageEXT");
        SwapIntervalEXT = (delegate* unmanaged<IntPtr, ulong, int, void>)glXGetProcAddressARB("glXSwapIntervalEXT");
        SwapIntervalMESA = (delegate* unmanaged<uint, int>)glXGetProcAddressARB("glXSwapIntervalMESA");
        SwapIntervalSGI = (delegate* unmanaged<int, int>)glXGetProcAddressARB("glXSwapIntervalSGI");
    }
}

/// <summary>Funções do OpenGL 3.3 carregadas por glXGetProcAddress (ponteiros de função, sem delegates).</summary>
internal static unsafe class Gl
{
    public const uint TEXTURE_2D = 0x0DE1, TEXTURE_MIN_FILTER = 0x2801, TEXTURE_MAG_FILTER = 0x2800, LINEAR = 0x2601, NEAREST = 0x2600,
        LINEAR_MIPMAP_NEAREST = 0x2701, NEAREST_MIPMAP_NEAREST = 0x2700, TEXTURE_WRAP_S = 0x2802, TEXTURE_WRAP_T = 0x2803,
        CLAMP_TO_EDGE = 0x812F, TEXTURE_MAX_LEVEL = 0x813D, TEXTURE_BASE_LEVEL = 0x813C,
        RGBA8 = 0x8058, RGBA = 0x1908, BGRA = 0x80E1, UNSIGNED_BYTE = 0x1401, R8 = 0x8229, RED = 0x1903, RGBA16F = 0x881A,
        RGBA32F = 0x8814, FLOAT = 0x1406, HALF_FLOAT = 0x140B,
        FRAMEBUFFER = 0x8D40, COLOR_ATTACHMENT0 = 0x8CE0, FRAMEBUFFER_COMPLETE = 0x8CD5, TRIANGLES = 4, COLOR_BUFFER_BIT = 0x4000,
        VERTEX_SHADER = 0x8B31, FRAGMENT_SHADER = 0x8B30, COMPILE_STATUS = 0x8B81, LINK_STATUS = 0x8B82, INFO_LOG_LENGTH = 0x8B84,
        TEXTURE0 = 0x84C0, TIME_ELAPSED = 0x88BF, QUERY_RESULT = 0x8866, QUERY_RESULT_AVAILABLE = 0x8867,
        VERSION = 0x1F02, RENDERER = 0x1F01, BLEND = 0x0BE2, SRC_ALPHA = 0x0302, ONE_MINUS_SRC_ALPHA = 0x0303,
        UNPACK_ALIGNMENT = 0x0CF5, UNPACK_ROW_LENGTH = 0x0CF2, PACK_ALIGNMENT = 0x0D05, SCISSOR_TEST = 0x0C11, RGB = 0x1907;

    public static delegate* unmanaged<uint, byte*> GetString;
    public static delegate* unmanaged<uint> GetError;
    public static delegate* unmanaged<int, int, int, int, void> Viewport;
    public static delegate* unmanaged<int, int, int, int, void> Scissor;
    public static delegate* unmanaged<float, float, float, float, void> ClearColor;
    public static delegate* unmanaged<uint, void> Clear;
    public static delegate* unmanaged<uint, void> Enable;
    public static delegate* unmanaged<uint, void> Disable;
    public static delegate* unmanaged<uint, uint, void> BlendFunc;
    public static delegate* unmanaged<int, uint*, void> GenTextures;
    public static delegate* unmanaged<int, uint*, void> DeleteTextures;
    public static delegate* unmanaged<uint, uint, void> BindTexture;
    public static delegate* unmanaged<uint, uint, int, void> TexParameteri;
    public static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexImage2D;
    public static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> TexSubImage2D;
    public static delegate* unmanaged<uint, void> ActiveTexture;
    public static delegate* unmanaged<uint, void> GenerateMipmap;
    public static delegate* unmanaged<uint, int, void> PixelStorei;
    public static delegate* unmanaged<int, int, int, int, uint, uint, void*, void> ReadPixels;
    public static delegate* unmanaged<int, uint*, void> GenFramebuffers;
    public static delegate* unmanaged<int, uint*, void> DeleteFramebuffers;
    public static delegate* unmanaged<uint, uint, void> BindFramebuffer;
    public static delegate* unmanaged<uint, uint, uint, uint, int, void> FramebufferTexture2D;
    public static delegate* unmanaged<uint, uint> CheckFramebufferStatus;
    public static delegate* unmanaged<uint, uint> CreateShader;
    public static delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
    public static delegate* unmanaged<uint, void> CompileShader;
    public static delegate* unmanaged<uint, uint, int*, void> GetShaderiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog;
    public static delegate* unmanaged<uint> CreateProgram;
    public static delegate* unmanaged<uint, uint, void> AttachShader;
    public static delegate* unmanaged<uint, void> LinkProgram;
    public static delegate* unmanaged<uint, uint, int*, void> GetProgramiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetProgramInfoLog;
    public static delegate* unmanaged<uint, void> DeleteShader;
    public static delegate* unmanaged<uint, void> DeleteProgram;
    public static delegate* unmanaged<uint, void> UseProgram;
    public static delegate* unmanaged<uint, byte*, int> GetUniformLocation;
    public static delegate* unmanaged<int, int, void> Uniform1i;
    public static delegate* unmanaged<int, float, void> Uniform1f;
    public static delegate* unmanaged<int, float, float, void> Uniform2f;
    public static delegate* unmanaged<int, int, int, void> Uniform2i;
    public static delegate* unmanaged<int, float, float, float, float, void> Uniform4f;
    public static delegate* unmanaged<int, int, int*, void> Uniform1iv;
    public static delegate* unmanaged<int, uint*, void> GenVertexArrays;
    public static delegate* unmanaged<int, uint*, void> DeleteVertexArrays;
    public static delegate* unmanaged<uint, void> BindVertexArray;
    public static delegate* unmanaged<uint, int, int, void> DrawArrays;
    public static delegate* unmanaged<int, uint*, void> GenQueries;
    public static delegate* unmanaged<int, uint*, void> DeleteQueries;
    public static delegate* unmanaged<uint, uint, void> BeginQuery;
    public static delegate* unmanaged<uint, void> EndQuery;
    public static delegate* unmanaged<uint, uint, ulong*, void> GetQueryObjectui64v;
    public static delegate* unmanaged<uint, uint, int*, void> GetQueryObjectiv;
    public static delegate* unmanaged<void> Finish;
    public static delegate* unmanaged<void> Flush;

    private static IntPtr P(string name)
    {
        IntPtr p = Glx.glXGetProcAddressARB(name);
        if (p == IntPtr.Zero) throw new InvalidOperationException("OpenGL: " + name);
        return p;
    }

    /// <summary>Carrega as funções (precisa de um contexto atual para valer em todas as implementações).</summary>
    public static void Load()
    {
        GetString = (delegate* unmanaged<uint, byte*>)P("glGetString");
        GetError = (delegate* unmanaged<uint>)P("glGetError");
        Viewport = (delegate* unmanaged<int, int, int, int, void>)P("glViewport");
        Scissor = (delegate* unmanaged<int, int, int, int, void>)P("glScissor");
        ClearColor = (delegate* unmanaged<float, float, float, float, void>)P("glClearColor");
        Clear = (delegate* unmanaged<uint, void>)P("glClear");
        Enable = (delegate* unmanaged<uint, void>)P("glEnable");
        Disable = (delegate* unmanaged<uint, void>)P("glDisable");
        BlendFunc = (delegate* unmanaged<uint, uint, void>)P("glBlendFunc");
        GenTextures = (delegate* unmanaged<int, uint*, void>)P("glGenTextures");
        DeleteTextures = (delegate* unmanaged<int, uint*, void>)P("glDeleteTextures");
        BindTexture = (delegate* unmanaged<uint, uint, void>)P("glBindTexture");
        TexParameteri = (delegate* unmanaged<uint, uint, int, void>)P("glTexParameteri");
        TexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)P("glTexImage2D");
        TexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)P("glTexSubImage2D");
        ActiveTexture = (delegate* unmanaged<uint, void>)P("glActiveTexture");
        GenerateMipmap = (delegate* unmanaged<uint, void>)P("glGenerateMipmap");
        PixelStorei = (delegate* unmanaged<uint, int, void>)P("glPixelStorei");
        ReadPixels = (delegate* unmanaged<int, int, int, int, uint, uint, void*, void>)P("glReadPixels");
        GenFramebuffers = (delegate* unmanaged<int, uint*, void>)P("glGenFramebuffers");
        DeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)P("glDeleteFramebuffers");
        BindFramebuffer = (delegate* unmanaged<uint, uint, void>)P("glBindFramebuffer");
        FramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)P("glFramebufferTexture2D");
        CheckFramebufferStatus = (delegate* unmanaged<uint, uint>)P("glCheckFramebufferStatus");
        CreateShader = (delegate* unmanaged<uint, uint>)P("glCreateShader");
        ShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)P("glShaderSource");
        CompileShader = (delegate* unmanaged<uint, void>)P("glCompileShader");
        GetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)P("glGetShaderiv");
        GetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)P("glGetShaderInfoLog");
        CreateProgram = (delegate* unmanaged<uint>)P("glCreateProgram");
        AttachShader = (delegate* unmanaged<uint, uint, void>)P("glAttachShader");
        LinkProgram = (delegate* unmanaged<uint, void>)P("glLinkProgram");
        GetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)P("glGetProgramiv");
        GetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)P("glGetProgramInfoLog");
        DeleteShader = (delegate* unmanaged<uint, void>)P("glDeleteShader");
        DeleteProgram = (delegate* unmanaged<uint, void>)P("glDeleteProgram");
        UseProgram = (delegate* unmanaged<uint, void>)P("glUseProgram");
        GetUniformLocation = (delegate* unmanaged<uint, byte*, int>)P("glGetUniformLocation");
        Uniform1i = (delegate* unmanaged<int, int, void>)P("glUniform1i");
        Uniform1f = (delegate* unmanaged<int, float, void>)P("glUniform1f");
        Uniform2f = (delegate* unmanaged<int, float, float, void>)P("glUniform2f");
        Uniform2i = (delegate* unmanaged<int, int, int, void>)P("glUniform2i");
        Uniform4f = (delegate* unmanaged<int, float, float, float, float, void>)P("glUniform4f");
        Uniform1iv = (delegate* unmanaged<int, int, int*, void>)P("glUniform1iv");
        GenVertexArrays = (delegate* unmanaged<int, uint*, void>)P("glGenVertexArrays");
        DeleteVertexArrays = (delegate* unmanaged<int, uint*, void>)P("glDeleteVertexArrays");
        BindVertexArray = (delegate* unmanaged<uint, void>)P("glBindVertexArray");
        DrawArrays = (delegate* unmanaged<uint, int, int, void>)P("glDrawArrays");
        GenQueries = (delegate* unmanaged<int, uint*, void>)P("glGenQueries");
        DeleteQueries = (delegate* unmanaged<int, uint*, void>)P("glDeleteQueries");
        BeginQuery = (delegate* unmanaged<uint, uint, void>)P("glBeginQuery");
        EndQuery = (delegate* unmanaged<uint, void>)P("glEndQuery");
        GetQueryObjectui64v = (delegate* unmanaged<uint, uint, ulong*, void>)P("glGetQueryObjectui64v");
        GetQueryObjectiv = (delegate* unmanaged<uint, uint, int*, void>)P("glGetQueryObjectiv");
        Finish = (delegate* unmanaged<void>)P("glFinish");
        Flush = (delegate* unmanaged<void>)P("glFlush");
    }

    public static string Str(uint name) => Marshal.PtrToStringAnsi((IntPtr)GetString(name)) ?? "";

    public static uint GenTexture() { uint t; GenTextures(1, &t); return t; }
    public static void DeleteTexture(ref uint t) { if (t == 0) return; fixed (uint* p = &t) DeleteTextures(1, p); t = 0; }
    public static uint GenFramebuffer() { uint f; GenFramebuffers(1, &f); return f; }
    public static void DeleteFramebuffer(ref uint f) { if (f == 0) return; fixed (uint* p = &f) DeleteFramebuffers(1, p); f = 0; }

    public static int Uniform(uint program, string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* b = bytes) return GetUniformLocation(program, b);
    }

    /// <summary>Compila e liga um programa (vértice + fragmento); lança exceção com o log do compilador se falhar.</summary>
    public static uint Program(string vs, string fs, string name)
    {
        uint v = Compile(VERTEX_SHADER, vs, name), f = Compile(FRAGMENT_SHADER, fs, name);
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
            string log = ProgramLog(p);
            DeleteProgram(p);
            throw new InvalidOperationException($"GLSL ({name}): {log}");
        }
        return p;
    }

    private static uint Compile(uint type, string src, string name)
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
        if (ok == 0)
        {
            int n;
            GetShaderiv(s, INFO_LOG_LENGTH, &n);
            var buf = new byte[Math.Max(1, n)];
            fixed (byte* b = buf) GetShaderInfoLog(s, buf.Length, null, b);
            DeleteShader(s);
            throw new InvalidOperationException($"GLSL ({name}): {Encoding.UTF8.GetString(buf).TrimEnd('\0')}");
        }
        return s;
    }

    private static string ProgramLog(uint p)
    {
        int n;
        GetProgramiv(p, INFO_LOG_LENGTH, &n);
        var buf = new byte[Math.Max(1, n)];
        fixed (byte* b = buf) GetProgramInfoLog(p, buf.Length, null, b);
        return Encoding.UTF8.GetString(buf).TrimEnd('\0');
    }

    /// <summary>Textura 2D com filtro e borda presa.</summary>
    public static uint Texture(int w, int h, uint internalFormat, uint format, uint type, bool linear, int levels = 1)
    {
        uint t = GenTexture();
        BindTexture(TEXTURE_2D, t);
        for (int l = 0; l < levels; l++)
            TexImage2D(TEXTURE_2D, l, (int)internalFormat, Math.Max(1, w >> l), Math.Max(1, h >> l), 0, format, type, null);
        TexParameteri(TEXTURE_2D, TEXTURE_BASE_LEVEL, 0);
        TexParameteri(TEXTURE_2D, TEXTURE_MAX_LEVEL, levels - 1);
        TexParameteri(TEXTURE_2D, TEXTURE_MIN_FILTER, (int)(levels > 1 ? (linear ? LINEAR_MIPMAP_NEAREST : NEAREST_MIPMAP_NEAREST) : linear ? LINEAR : NEAREST));
        TexParameteri(TEXTURE_2D, TEXTURE_MAG_FILTER, (int)(linear ? LINEAR : NEAREST));
        TexParameteri(TEXTURE_2D, TEXTURE_WRAP_S, (int)CLAMP_TO_EDGE);
        TexParameteri(TEXTURE_2D, TEXTURE_WRAP_T, (int)CLAMP_TO_EDGE);
        return t;
    }

    /// <summary>Framebuffer que desenha na textura (nível 0).</summary>
    public static uint FramebufferFor(uint tex)
    {
        uint f = GenFramebuffer();
        BindFramebuffer(FRAMEBUFFER, f);
        FramebufferTexture2D(FRAMEBUFFER, COLOR_ATTACHMENT0, TEXTURE_2D, tex, 0);
        uint st = CheckFramebufferStatus(FRAMEBUFFER);
        BindFramebuffer(FRAMEBUFFER, 0);
        if (st != FRAMEBUFFER_COMPLETE) throw new InvalidOperationException($"OpenGL: framebuffer incompleto (0x{st:X})");
        return f;
    }
}
