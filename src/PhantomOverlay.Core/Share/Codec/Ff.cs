using System.Runtime.InteropServices;

namespace PhantomOverlay.Share.Codec;

/// <summary>
/// Ligação mínima com as bibliotecas do FFmpeg 8.1 que vão junto do app (libavutil 60, libavcodec 62, libswscale 9,
/// compiladas por tools/build_ffmpeg.sh, LGPL; a libavformat 62 e a libswresample 6 do papel de parede ficam em
/// Wallpaper/FfMedia). Só o que o compartilhamento de tela usa: codificar H.264 pela placa de vídeo
/// (NVENC, VAAPI, AMF, Media Foundation), decodificar H.264 (com aceleração quando houver) e converter cores (swscale).
///
/// As funções são pegas por <see cref="NativeLibrary"/> a partir da pasta do app (sem DllImport, para não mexer na
/// resolução das outras bibliotecas nativas do Core). A libavutil é carregada primeiro: as outras dependem dela pelo
/// nome (soname no Linux, nome do módulo no Windows) e o carregador reaproveita a que já está aberta.
///
/// Deslocamentos dos campos das structs: gerados com offsetof() nos cabeçalhos do FFmpeg 8.1.4, iguais no Linux (gcc) e
/// no Windows (llvm-mingw). Se a versão das bibliotecas mudar, confira com o programa descrito em tools/build_ffmpeg.sh.
/// </summary>
internal static unsafe class Ff
{
    public const int AvutilMajor = 60, AvcodecMajor = 62, SwscaleMajor = 9, SwresampleMajor = 6;

    // AVPixelFormat
    public const int PixYuv420p = 0, PixNv12 = 23, PixBgra = 28, PixBgr0 = 121, PixVaapi = 44, PixCuda = 117, PixD3d11 = 171, PixDxva2 = 51, PixNone = -1;
    // AVHWDeviceType
    public const int HwCuda = 2, HwVaapi = 3, HwDxva2 = 4, HwD3d11va = 7;
    public const int CodecIdH264 = 27;
    public const int PictI = 1;
    public const int FrameFlagCorrupt = 1, FrameFlagKey = 2, PktFlagKey = 1;
    public const int CodecFlagLowDelay = 1 << 19, CodecFlag2Fast = 1;
    public const int OptSearchChildren = 1;
    public const int SwsFastBilinear = 1, SwsBilinear = 2, SwsPoint = 16;
    public const int EAGAIN = -11; // AVERROR(EAGAIN): EAGAIN = 11 na glibc e na CRT do Windows
    public const int AVERROR_EOF = -541478725;

    // ---- Deslocamentos (bytes) ----
    public static class Cc // AVCodecContext
    {
        public const int BitRate = 56, Flags = 64, Flags2 = 68, TimeBase = 84, PktTimebase = 92, Framerate = 100, Width = 112, Height = 116,
            PixFmt = 136, Colorspace = 152, ColorRange = 156, GetFormat = 192, MaxBFrames = 200, GopSize = 332, RcBufferSize = 448,
            RcMaxRate = 464, HwFramesCtx = 552, HwDeviceCtx = 560, ThreadCount = 656, ThreadType = 660;
    }
    public static class Fr // AVFrame
    {
        public const int Data = 0, Linesize = 64, Width = 104, Height = 108, Format = 116, PictType = 120, Pts = 136, Flags = 276,
            ColorRange = 280, Colorspace = 292, HwFramesCtx = 328;
    }
    public static class Pk // AVPacket
    {
        public const int Pts = 8, Data = 24, Size = 32, Flags = 40;
    }
    public static class Hwf // AVHWFramesContext
    {
        public const int InitialPoolSize = 56, Format = 60, SwFormat = 64, Width = 68, Height = 72;
    }
    public const int BufData = 8; // AVBufferRef.data

    public static T Get<T>(void* obj, int off) where T : unmanaged => *(T*)((byte*)obj + off);
    public static void Set<T>(void* obj, int off, T v) where T : unmanaged => *(T*)((byte*)obj + off) = v;

    // ---- Funções ----
    public static delegate* unmanaged[Cdecl]<uint> avutil_version;
    public static delegate* unmanaged[Cdecl]<uint> avcodec_version;
    public static delegate* unmanaged[Cdecl]<uint> swscale_version;
    public static delegate* unmanaged[Cdecl]<int, void> av_log_set_level;
    public static delegate* unmanaged[Cdecl]<int, byte*, nuint, int> av_strerror;
    public static delegate* unmanaged[Cdecl]<void*> av_frame_alloc;
    public static delegate* unmanaged[Cdecl]<void**, void> av_frame_free;
    public static delegate* unmanaged[Cdecl]<void*, int, int> av_frame_get_buffer;
    public static delegate* unmanaged[Cdecl]<void*, int> av_frame_make_writable;
    public static delegate* unmanaged[Cdecl]<void*, void> av_frame_unref;
    public static delegate* unmanaged[Cdecl]<void*, void*> av_buffer_ref;
    public static delegate* unmanaged[Cdecl]<void**, void> av_buffer_unref;
    public static delegate* unmanaged[Cdecl]<void**, int, byte*, void*, int, int> av_hwdevice_ctx_create;
    public static delegate* unmanaged[Cdecl]<void*, void*> av_hwframe_ctx_alloc;
    public static delegate* unmanaged[Cdecl]<void*, int> av_hwframe_ctx_init;
    public static delegate* unmanaged[Cdecl]<void*, void*, int, int> av_hwframe_get_buffer;
    public static delegate* unmanaged[Cdecl]<void*, void*, int, int> av_hwframe_transfer_data;
    public static delegate* unmanaged[Cdecl]<void*, byte*, byte*, int, int> av_opt_set;
    public static delegate* unmanaged[Cdecl]<void*, byte*, long, int, int> av_opt_set_int;

    public static delegate* unmanaged[Cdecl]<byte*, void*> avcodec_find_encoder_by_name;
    public static delegate* unmanaged[Cdecl]<int, void*> avcodec_find_decoder;
    public static delegate* unmanaged[Cdecl]<void*, void*> avcodec_alloc_context3;
    public static delegate* unmanaged[Cdecl]<void**, void> avcodec_free_context;
    public static delegate* unmanaged[Cdecl]<void*, void*, void**, int> avcodec_open2;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> avcodec_send_frame;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> avcodec_receive_packet;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> avcodec_send_packet;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> avcodec_receive_frame;
    public static delegate* unmanaged[Cdecl]<void*, void> avcodec_flush_buffers;
    public static delegate* unmanaged[Cdecl]<void*> av_packet_alloc;
    public static delegate* unmanaged[Cdecl]<void**, void> av_packet_free;
    public static delegate* unmanaged[Cdecl]<void*, void> av_packet_unref;

    public static delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, void*, void*, double*, void*> sws_getContext;
    public static delegate* unmanaged[Cdecl]<void*, byte**, int*, int, int, byte**, int*, int> sws_scale;
    public static delegate* unmanaged[Cdecl]<void*, void> sws_freeContext;

    private static readonly object _lock = new();
    private static bool _tried;
    private static string? _error;

    /// <summary>Pasta onde ficam as bibliotecas (a do app; PHANTOM_FFMPEG_DIR troca, para testes).</summary>
    public static string Folder => Environment.GetEnvironmentVariable("PHANTOM_FFMPEG_DIR") is { Length: > 0 } d ? d : AppContext.BaseDirectory;

    /// <summary>Carrega as bibliotecas uma vez. false = indisponível, com o motivo (já traduzido) em <paramref name="error"/>.</summary>
    public static bool TryLoad(out string? error)
    {
        lock (_lock)
        {
            if (!_tried)
            {
                _tried = true;
                try { Load(); }
                catch (Exception ex) { _error = L.F("As bibliotecas de vídeo (FFmpeg) não carregaram: {0}", ex.Message); }
            }
            error = _error;
            return _error == null;
        }
    }

    private static string LibName(string name, int major) =>
        OperatingSystem.IsWindows() ? $"{name}-{major}.dll" : OperatingSystem.IsMacOS() ? $"lib{name}.{major}.dylib" : $"lib{name}.so.{major}";

    private static void Load()
    {
        // Linux: a libavutil e a libavcodec dependem da libva (VAAPI), e a libva-drm da libdrm. Primeiro a do sistema (que
        // acha os drivers da distribuição); sem ela, a cópia que vai junto (do Ubuntu 22.04), para o resto funcionar.
        if (OperatingSystem.IsLinux())
            foreach (var va in new[] { "libdrm.so.2", "libva.so.2", "libva-drm.so.2" })
                if (!NativeLibrary.TryLoad(va, out _)) NativeLibrary.TryLoad(Path.Combine(Folder, va), out _);
        nint util = NativeLibrary.Load(Path.Combine(Folder, LibName("avutil", AvutilMajor)));
        // A libavcodec depende da libswresample (o decodificador Opus do papel de parede usa): carregada antes, pelo
        // caminho, para o Linux achar pelo soname.
        NativeLibrary.Load(Path.Combine(Folder, LibName("swresample", SwresampleMajor)));
        nint sws = NativeLibrary.Load(Path.Combine(Folder, LibName("swscale", SwscaleMajor)));
        nint codec = NativeLibrary.Load(Path.Combine(Folder, LibName("avcodec", AvcodecMajor)));
        nint F(nint lib, string n) => NativeLibrary.GetExport(lib, n);

        avutil_version = (delegate* unmanaged[Cdecl]<uint>)F(util, "avutil_version");
        av_log_set_level = (delegate* unmanaged[Cdecl]<int, void>)F(util, "av_log_set_level");
        av_strerror = (delegate* unmanaged[Cdecl]<int, byte*, nuint, int>)F(util, "av_strerror");
        av_frame_alloc = (delegate* unmanaged[Cdecl]<void*>)F(util, "av_frame_alloc");
        av_frame_free = (delegate* unmanaged[Cdecl]<void**, void>)F(util, "av_frame_free");
        av_frame_get_buffer = (delegate* unmanaged[Cdecl]<void*, int, int>)F(util, "av_frame_get_buffer");
        av_frame_make_writable = (delegate* unmanaged[Cdecl]<void*, int>)F(util, "av_frame_make_writable");
        av_frame_unref = (delegate* unmanaged[Cdecl]<void*, void>)F(util, "av_frame_unref");
        av_buffer_ref = (delegate* unmanaged[Cdecl]<void*, void*>)F(util, "av_buffer_ref");
        av_buffer_unref = (delegate* unmanaged[Cdecl]<void**, void>)F(util, "av_buffer_unref");
        av_hwdevice_ctx_create = (delegate* unmanaged[Cdecl]<void**, int, byte*, void*, int, int>)F(util, "av_hwdevice_ctx_create");
        av_hwframe_ctx_alloc = (delegate* unmanaged[Cdecl]<void*, void*>)F(util, "av_hwframe_ctx_alloc");
        av_hwframe_ctx_init = (delegate* unmanaged[Cdecl]<void*, int>)F(util, "av_hwframe_ctx_init");
        av_hwframe_get_buffer = (delegate* unmanaged[Cdecl]<void*, void*, int, int>)F(util, "av_hwframe_get_buffer");
        av_hwframe_transfer_data = (delegate* unmanaged[Cdecl]<void*, void*, int, int>)F(util, "av_hwframe_transfer_data");
        av_opt_set = (delegate* unmanaged[Cdecl]<void*, byte*, byte*, int, int>)F(util, "av_opt_set");
        av_opt_set_int = (delegate* unmanaged[Cdecl]<void*, byte*, long, int, int>)F(util, "av_opt_set_int");

        swscale_version = (delegate* unmanaged[Cdecl]<uint>)F(sws, "swscale_version");
        sws_getContext = (delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, void*, void*, double*, void*>)F(sws, "sws_getContext");
        sws_scale = (delegate* unmanaged[Cdecl]<void*, byte**, int*, int, int, byte**, int*, int>)F(sws, "sws_scale");
        sws_freeContext = (delegate* unmanaged[Cdecl]<void*, void>)F(sws, "sws_freeContext");

        avcodec_version = (delegate* unmanaged[Cdecl]<uint>)F(codec, "avcodec_version");
        avcodec_find_encoder_by_name = (delegate* unmanaged[Cdecl]<byte*, void*>)F(codec, "avcodec_find_encoder_by_name");
        avcodec_find_decoder = (delegate* unmanaged[Cdecl]<int, void*>)F(codec, "avcodec_find_decoder");
        avcodec_alloc_context3 = (delegate* unmanaged[Cdecl]<void*, void*>)F(codec, "avcodec_alloc_context3");
        avcodec_free_context = (delegate* unmanaged[Cdecl]<void**, void>)F(codec, "avcodec_free_context");
        avcodec_open2 = (delegate* unmanaged[Cdecl]<void*, void*, void**, int>)F(codec, "avcodec_open2");
        avcodec_send_frame = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(codec, "avcodec_send_frame");
        avcodec_receive_packet = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(codec, "avcodec_receive_packet");
        avcodec_send_packet = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(codec, "avcodec_send_packet");
        avcodec_receive_frame = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(codec, "avcodec_receive_frame");
        avcodec_flush_buffers = (delegate* unmanaged[Cdecl]<void*, void>)F(codec, "avcodec_flush_buffers");
        av_packet_alloc = (delegate* unmanaged[Cdecl]<void*>)F(codec, "av_packet_alloc");
        av_packet_free = (delegate* unmanaged[Cdecl]<void**, void>)F(codec, "av_packet_free");
        av_packet_unref = (delegate* unmanaged[Cdecl]<void*, void>)F(codec, "av_packet_unref");

        // As structs acima são as do FFmpeg 8.1: outra versão maior teria outro desenho.
        if (avutil_version() >> 16 != AvutilMajor || avcodec_version() >> 16 != AvcodecMajor || swscale_version() >> 16 != SwscaleMajor)
            throw new InvalidOperationException($"versão inesperada (avutil {avutil_version() >> 16}, avcodec {avcodec_version() >> 16})");
        // Só erros no console (o NVENC sem placa NVIDIA, por exemplo, escreve avisos ao tentar abrir).
        av_log_set_level(Environment.GetEnvironmentVariable("PHANTOM_FFMPEG_LOG") == "1" ? 40 : 8);
    }

    public static string Err(int code)
    {
        byte* buf = stackalloc byte[256];
        if (av_strerror(code, buf, 256) < 0) return $"erro {code}";
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"erro {code}";
    }

    /// <summary>Texto UTF-8 terminado em zero numa memória da pilha do chamador.</summary>
    public static int Utf8(string s, Span<byte> dst)
    {
        int n = System.Text.Encoding.UTF8.GetBytes(s, dst);
        dst[n] = 0;
        return n;
    }

    public static int Opt(void* obj, string name, string value)
    {
        Span<byte> n = stackalloc byte[128], v = stackalloc byte[256];
        Utf8(name, n); Utf8(value, v);
        fixed (byte* pn = n) fixed (byte* pv = v) return av_opt_set(obj, pn, pv, OptSearchChildren);
    }

    public static int OptInt(void* obj, string name, long value)
    {
        Span<byte> n = stackalloc byte[128];
        Utf8(name, n);
        fixed (byte* pn = n) return av_opt_set_int(obj, pn, value, OptSearchChildren);
    }

    public static void* FindEncoder(string name)
    {
        Span<byte> n = stackalloc byte[64];
        Utf8(name, n);
        fixed (byte* pn = n) return avcodec_find_encoder_by_name(pn);
    }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct AVRational(int Num, int Den);

/// <summary>Conversão de cor e escala pelo swscale (BGRA → NV12/YUV420P no envio, NV12/YUV → BGRA na recepção).</summary>
/// <summary>
/// Memória nativa alinhada em 64 bytes para entrar e sair do swscale. O SIMD do FFmpeg conta com planos e linhas
/// alinhados; um byte[] do .NET só garante 8 bytes, e com o endereço certo (azar) o sws_scale derrubava o processo.
/// </summary>
internal sealed unsafe class AlignedBuffer : IDisposable
{
    public byte* Ptr { get; private set; }
    public nuint Length { get; private set; }

    public static int Align(int v) => (v + 63) & ~63;

    public byte* Ensure(nuint size)
    {
        if (size != Length)
        {
            Free();
            Ptr = (byte*)NativeMemory.AlignedAlloc(size, 64);
            Length = size;
        }
        return Ptr;
    }

    private void Free()
    {
        if (Ptr == null) return;
        NativeMemory.AlignedFree(Ptr);
        Ptr = null;
        Length = 0;
    }

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    ~AlignedBuffer() => Free();
}

internal sealed unsafe class Scaler : IDisposable
{
    private void* _ctx;
    private int _sw, _sh, _sf, _dw, _dh, _df;

    public void Convert(byte** src, int* srcStride, int sw, int sh, int sf, byte** dst, int* dstStride, int dw, int dh, int df)
    {
        if (_ctx == null || sw != _sw || sh != _sh || sf != _sf || dw != _dw || dh != _dh || df != _df)
        {
            if (_ctx != null) Ff.sws_freeContext(_ctx);
            // Mesmo tamanho: só converte (ponto); escala: bilinear (rápido e sem serrilhado forte em texto).
            int flags = sw == dw && sh == dh ? Ff.SwsPoint : Ff.SwsBilinear;
            _ctx = Ff.sws_getContext(sw, sh, sf, dw, dh, df, flags, null, null, null);
            if (_ctx == null) throw new InvalidOperationException($"swscale {sw}x{sh}/{sf} → {dw}x{dh}/{df}");
            (_sw, _sh, _sf, _dw, _dh, _df) = (sw, sh, sf, dw, dh, df);
        }
        Ff.sws_scale(_ctx, src, srcStride, 0, sh, dst, dstStride);
    }

    public void Dispose()
    {
        if (_ctx != null) { Ff.sws_freeContext(_ctx); _ctx = null; }
    }
}
