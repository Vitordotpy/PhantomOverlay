using System.Runtime.InteropServices;
using PhantomOverlay.Share.Codec;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// O que o papel de parede usa do FFmpeg além do <see cref="Ff"/> (Compartilhar tela): abrir arquivos (libavformat 62),
/// achar as faixas de vídeo e som, decodificar qualquer codec do pacote e converter o som (libswresample 6).
/// Deslocamentos das structs gerados com offsetof() nos cabeçalhos do FFmpeg 8.1.4 (iguais no Linux e no Windows).
/// </summary>
internal static unsafe class FfMedia
{
    public const int AvformatMajor = 62, SwresampleMajor = Ff.SwresampleMajor;
    public const int MediaVideo = 0, MediaAudio = 1;
    public const int PixYuvj420p = 12, PixP010 = 158, PixYuv420p10 = 62, PixD3d11vaVld = 116;
    public const int SampleS16 = 1;
    public const int DiscardAll = 48, DiscardDefault = 0;
    public const int HwConfigDeviceCtx = 1;
    public const int SeekBackward = 1;
    public const int ThreadFrame = 1, ThreadSlice = 2;
    public const long NoPts = long.MinValue;
    public const int ColorRangeJpeg = 2, SpcBt709 = 1, SpcBt470bg = 5, SpcSmpte170m = 6;

    public static class Fc { public const int NbStreams = 44, Streams = 48, StartTime = 96, Duration = 104; } // AVFormatContext
    public static class St { public const int Index = 8, Codecpar = 16, TimeBase = 32, StartTime = 40, Duration = 48, Discard = 68, AvgFrameRate = 88, RFrameRate = 204; }
    public static class Par { public const int CodecType = 0, CodecId = 4, Format = 44, Width = 72, Height = 76, ChLayout = 128, SampleRate = 152; }
    public static class Pk { public const int Pts = 8, Dts = 16, Data = 24, Size = 32, StreamIndex = 36, Flags = 40, Duration = 64; }
    public static class Fr
    {
        public const int Data = 0, Linesize = 64, ExtendedData = 96, Width = 104, Height = 108, NbSamples = 112, Format = 116, Pts = 136,
            SampleRate = 180, Flags = 276, ColorRange = 280, Colorspace = 292, BestEffortTs = 304, ChLayout = 384, Duration = 408;
    }
    public static class Cc
    {
        public const int CodecId = 24, Flags = 64, Flags2 = 68, PktTimebase = 92, Width = 112, Height = 116, PixFmt = 136, GetFormat = 192,
            SampleRate = 344, SampleFmt = 348, ChLayout = 352, HwDeviceCtx = 560, ExtraHwFrames = 572, ThreadCount = 656, ThreadType = 660;
    }
    public static class Hwc { public const int PixFmt = 0, Methods = 4, DeviceType = 8; } // AVCodecHWConfig
    public const int ChannelLayoutSize = 24, ChannelLayoutNbChannels = 4;

    public static delegate* unmanaged[Cdecl]<uint> avformat_version;
    public static delegate* unmanaged[Cdecl]<void**, byte*, void*, void**, int> avformat_open_input;
    public static delegate* unmanaged[Cdecl]<void*, void**, int> avformat_find_stream_info;
    public static delegate* unmanaged[Cdecl]<void**, void> avformat_close_input;
    public static delegate* unmanaged[Cdecl]<void*, int, int, int, void**, int, int> av_find_best_stream;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> av_read_frame;
    public static delegate* unmanaged[Cdecl]<void*, int, long, int, int> av_seek_frame;
    public static delegate* unmanaged[Cdecl]<void*, void*, int> avcodec_parameters_to_context;
    public static delegate* unmanaged[Cdecl]<void*, int, void*> avcodec_get_hw_config;
    public static delegate* unmanaged[Cdecl]<int, byte*> avcodec_get_name;
    public static delegate* unmanaged[Cdecl]<void*, void*, void> av_frame_move_ref;
    public static delegate* unmanaged[Cdecl]<void*, int, void> av_channel_layout_default;
    public static delegate* unmanaged[Cdecl]<void*, void> av_channel_layout_uninit;
    public static delegate* unmanaged[Cdecl]<uint> swresample_version;
    public static delegate* unmanaged[Cdecl]<void**, void*, int, int, void*, int, int, int, void*, int> swr_alloc_set_opts2;
    public static delegate* unmanaged[Cdecl]<void*, int> swr_init;
    public static delegate* unmanaged[Cdecl]<void**, void> swr_free;
    public static delegate* unmanaged[Cdecl]<void*, byte**, int, byte**, int, int> swr_convert;

    private static readonly object _lock = new();
    private static bool _tried;
    private static string? _error;

    /// <summary>Carrega as bibliotecas de vídeo (as do Ff e mais estas) uma vez. false = indisponível, motivo traduzido.</summary>
    public static bool TryLoad(out string? error)
    {
        lock (_lock)
        {
            if (!_tried)
            {
                _tried = true;
                if (!Ff.TryLoad(out var why)) _error = why;
                else
                    try { Load(); }
                    catch (Exception ex) { _error = L.F("As bibliotecas de vídeo (FFmpeg) não carregaram: {0}", ex.Message); }
            }
            error = _error;
            return _error == null;
        }
    }

    private static string LibName(string name, int major) =>
        OperatingSystem.IsWindows() ? $"{name}-{major}.dll" : $"lib{name}.so.{major}";

    private static void Load()
    {
        nint util = NativeLibrary.Load(Path.Combine(Ff.Folder, LibName("avutil", Ff.AvutilMajor)));
        nint codec = NativeLibrary.Load(Path.Combine(Ff.Folder, LibName("avcodec", Ff.AvcodecMajor)));
        nint swr = NativeLibrary.Load(Path.Combine(Ff.Folder, LibName("swresample", SwresampleMajor)));
        nint fmt = NativeLibrary.Load(Path.Combine(Ff.Folder, LibName("avformat", AvformatMajor)));
        nint F(nint lib, string n) => NativeLibrary.GetExport(lib, n);

        avformat_version = (delegate* unmanaged[Cdecl]<uint>)F(fmt, "avformat_version");
        avformat_open_input = (delegate* unmanaged[Cdecl]<void**, byte*, void*, void**, int>)F(fmt, "avformat_open_input");
        avformat_find_stream_info = (delegate* unmanaged[Cdecl]<void*, void**, int>)F(fmt, "avformat_find_stream_info");
        avformat_close_input = (delegate* unmanaged[Cdecl]<void**, void>)F(fmt, "avformat_close_input");
        av_find_best_stream = (delegate* unmanaged[Cdecl]<void*, int, int, int, void**, int, int>)F(fmt, "av_find_best_stream");
        av_read_frame = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(fmt, "av_read_frame");
        av_seek_frame = (delegate* unmanaged[Cdecl]<void*, int, long, int, int>)F(fmt, "av_seek_frame");
        avcodec_parameters_to_context = (delegate* unmanaged[Cdecl]<void*, void*, int>)F(codec, "avcodec_parameters_to_context");
        avcodec_get_hw_config = (delegate* unmanaged[Cdecl]<void*, int, void*>)F(codec, "avcodec_get_hw_config");
        avcodec_get_name = (delegate* unmanaged[Cdecl]<int, byte*>)F(codec, "avcodec_get_name");
        av_frame_move_ref = (delegate* unmanaged[Cdecl]<void*, void*, void>)F(util, "av_frame_move_ref");
        av_channel_layout_default = (delegate* unmanaged[Cdecl]<void*, int, void>)F(util, "av_channel_layout_default");
        av_channel_layout_uninit = (delegate* unmanaged[Cdecl]<void*, void>)F(util, "av_channel_layout_uninit");
        swresample_version = (delegate* unmanaged[Cdecl]<uint>)F(swr, "swresample_version");
        swr_alloc_set_opts2 = (delegate* unmanaged[Cdecl]<void**, void*, int, int, void*, int, int, int, void*, int>)F(swr, "swr_alloc_set_opts2");
        swr_init = (delegate* unmanaged[Cdecl]<void*, int>)F(swr, "swr_init");
        swr_free = (delegate* unmanaged[Cdecl]<void**, void>)F(swr, "swr_free");
        swr_convert = (delegate* unmanaged[Cdecl]<void*, byte**, int, byte**, int, int>)F(swr, "swr_convert");

        if (avformat_version() >> 16 != AvformatMajor || swresample_version() >> 16 != SwresampleMajor)
            throw new InvalidOperationException($"versão inesperada (avformat {avformat_version() >> 16}, swresample {swresample_version() >> 16})");
    }

    public static string CodecName(int id) => Marshal.PtrToStringAnsi((nint)avcodec_get_name(id)) ?? "?";

    /// <summary>Abre um arquivo (caminho UTF-8; no Windows o FFmpeg converte para o nome largo).</summary>
    public static void* Open(string path)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        void* ic = null;
        int r;
        fixed (byte* p = bytes) r = avformat_open_input(&ic, p, null, null);
        if (r < 0) throw new InvalidOperationException(L.F("Não foi possível abrir o arquivo ({0}).", Ff.Err(r)));
        r = avformat_find_stream_info(ic, null);
        if (r < 0)
        {
            avformat_close_input(&ic);
            throw new InvalidOperationException(L.F("O arquivo não pôde ser lido ({0}).", Ff.Err(r)));
        }
        return ic;
    }

    public static void* Stream(void* ic, int index) => ((void**)Ff.Get<nint>(ic, Fc.Streams))[index];

    public static double TimeBase(void* st)
    {
        var tb = Ff.Get<AVRational>(st, St.TimeBase);
        return tb.Den == 0 ? 0 : (double)tb.Num / tb.Den;
    }

    /// <summary>Duração do arquivo em segundos (0 = desconhecida).</summary>
    public static double Duration(void* ic)
    {
        long d = Ff.Get<long>(ic, Fc.Duration);
        return d > 0 ? d / 1_000_000.0 : 0;
    }
}
