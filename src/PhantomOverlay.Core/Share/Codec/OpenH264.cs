using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhantomOverlay.Share.Codec;

/// <summary>
/// OpenH264 da Cisco (BSD), o codificador H.264 por software quando não há um pela placa de vídeo (no Linux; no Windows o
/// Media Foundation vem antes). O binário não vai junto do app: é baixado do site da Cisco na primeira vez que precisar,
/// conferido pelo SHA-256 e guardado na pasta de configurações. É assim que a Cisco paga as licenças de patente do H.264
/// por quem usa (a licença só vale para o binário baixado direto dela). Aviso exigido pela Cisco:
/// "OpenH264 Video Codec provided by Cisco Systems, Inc." (mostrado na tela quando ele está em uso).
/// </summary>
internal static class OpenH264Library
{
    private const string Version = "2.6.0";
    public const string Notice = "OpenH264 Video Codec provided by Cisco Systems, Inc.";

    private static (string File, string Url, string Sha256) Package =>
        OperatingSystem.IsWindows()
            ? ($"openh264-{Version}-win64.dll", $"https://ciscobinary.openh264.org/openh264-{Version}-win64.dll.bz2",
               "dab5f2a872777f9a58b69bfa9fbcf20d9f82f2d6ec91383fd70bff49bd34ac9f")
            : ($"libopenh264-{Version}-linux64.8.so", $"https://ciscobinary.openh264.org/libopenh264-{Version}-linux64.8.so.bz2",
               "27ab53323c110b76214c1c72222f459d17febbcd1e252136cadc292b0308d75b");

    /// <summary>Pasta dos codecs baixados (PHANTOM_OPENH264_DIR troca, para testes).</summary>
    public static string Folder => Environment.GetEnvironmentVariable("PHANTOM_OPENH264_DIR") is { Length: > 0 } d ? d
        : Path.Combine(AppSettings.Folder, "codecs");

    public static string FilePath => Path.Combine(Folder, Package.File);

    public static bool Supported => RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows());

    public static bool Available => Supported && File.Exists(FilePath);

    private static readonly object _lock = new();

    /// <summary>Baixa (se ainda não estiver na pasta) e confere. Bloqueia: chamar fora da thread da interface.</summary>
    public static bool Ensure(out string? error)
    {
        error = null;
        if (!Supported) { error = L.T("O OpenH264 só está disponível para Windows e Linux de 64 bits."); return false; }
        lock (_lock)
        {
            if (File.Exists(FilePath)) return true;
            var (file, url, sha) = Package;
            try
            {
                Directory.CreateDirectory(Folder);
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PhantomOverlay");
                byte[] bz = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                string got = Convert.ToHexStringLower(SHA256.HashData(bz));
                if (got != sha) { error = L.T("O arquivo do OpenH264 baixado não confere (SHA-256)."); return false; }
                using var input = new MemoryStream(bz);
                using var outMs = new MemoryStream();
                ICSharpCode.SharpZipLib.BZip2.BZip2.Decompress(input, outMs, false);
                string tmp = FilePath + ".part";
                File.WriteAllBytes(tmp, outMs.ToArray());
                File.Move(tmp, FilePath, true);
                return true;
            }
            catch (Exception ex)
            {
                error = L.F("Não foi possível baixar o OpenH264 da Cisco: {0}", ex.Message);
                return false;
            }
        }
    }
}

/// <summary>
/// Codificador OpenH264 (interface C: WelsCreateSVCEncoder e a vtable ISVCEncoderVtbl). Deslocamentos das structs
/// conferidos com offsetof() nos cabeçalhos da versão 2.6.0 (codec_api.h), iguais no Linux e no Windows.
/// </summary>
internal sealed unsafe class OpenH264Encoder : IH264Encoder
{
    // SEncParamExt (924 bytes)
    private const int ExtSize = 924, PUsage = 0, PWidth = 4, PHeight = 8, PBitrate = 12, PRcMode = 16, PFps = 20, PTemporalLayers = 24,
        PSpatialLayers = 28, PLayer0 = 32, PComplexity = 832, PIntraPeriod = 836, PNumRef = 840, PSpsPpsStrategy = 844,
        PFrameSkip = 860, PMaxBitrate = 864, PThreads = 892;
    // SSpatialLayerConfig (200 bytes): largura, altura, fps, taxa, taxa máxima, ..., SSliceArgument em 32 (modo, número)
    private const int LWidth = 0, LHeight = 4, LFps = 8, LBitrate = 12, LMaxBitrate = 16, LSliceMode = 32, LSliceNum = 36;
    // SSourcePicture (80): formato, iStride[4] em 4, pData[4] em 24, largura 56, altura 60, tempo 64
    private const int SrcSize = 80;
    // SFrameBSInfo (7192): iLayerNum em 0, sLayerInfo[128] em 8 (56 bytes cada: iNalCount 16, pNalLengthInByte 24, pBsBuf 32),
    // eFrameType 7176
    private const int BsSize = 7192, BsLayers = 8, LayerSize = 56, LNalCount = 16, LNalLen = 24, LBuf = 32, BsFrameType = 7176;
    private const int VideoFormatI420 = 23, FrameTypeIdr = 1, FrameTypeSkip = 4;

    private static nint _lib;
    private static delegate* unmanaged[Cdecl]<void**, int> _create;
    private static delegate* unmanaged[Cdecl]<void*, void> _destroy;

    private void* _enc;
    private readonly Scaler _scaler = new();
    private readonly AlignedBuffer _yuv = new();
    private readonly int _yStride, _cStride;
    private readonly byte[] _out = new byte[4 << 20];
    private readonly int _fps;
    private long _frameNo;

    public string Id => H264Encoders.OpenH264;
    public bool Hardware => false;
    public int Width { get; }
    public int Height { get; }

    private void** Vt => *(void***)_enc;

    public OpenH264Encoder(int width, int height, int fps, int kbps)
    {
        Width = width;
        Height = height;
        _fps = fps;
        // A conversão BGRA → I420 é do swscale: sem carregar o FFmpeg antes, os ponteiros de função ficam nulos.
        if (!Ff.TryLoad(out var why)) throw new InvalidOperationException(why);
        lock (typeof(OpenH264Encoder))
        {
            if (_lib == 0)
            {
                _lib = NativeLibrary.Load(OpenH264Library.FilePath);
                _create = (delegate* unmanaged[Cdecl]<void**, int>)NativeLibrary.GetExport(_lib, "WelsCreateSVCEncoder");
                _destroy = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(_lib, "WelsDestroySVCEncoder");
            }
        }
        void* e;
        if (_create(&e) != 0 || e == null) throw new InvalidOperationException("WelsCreateSVCEncoder");
        _enc = e;
        byte* p = stackalloc byte[ExtSize + 64];
        new Span<byte>(p, ExtSize + 64).Clear();
        try
        {
            Check(((delegate* unmanaged[Cdecl]<void*, byte*, int>)Vt[2])(_enc, p), "GetDefaultParams");
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            *(int*)(p + PUsage) = 0;                 // CAMERA_VIDEO_REAL_TIME (jogos: movimento, não texto parado)
            *(int*)(p + PWidth) = width;
            *(int*)(p + PHeight) = height;
            *(int*)(p + PBitrate) = kbps * 1000;
            *(int*)(p + PRcMode) = 1;                // RC_BITRATE_MODE
            *(float*)(p + PFps) = fps;
            *(int*)(p + PTemporalLayers) = 1;
            *(int*)(p + PSpatialLayers) = 1;
            *(int*)(p + PComplexity) = 0;            // LOW_COMPLEXITY
            *(uint*)(p + PIntraPeriod) = (uint)(fps * 4);
            *(int*)(p + PNumRef) = 1;
            *(int*)(p + PSpsPpsStrategy) = 0;        // CONSTANT_ID
            *(p + PFrameSkip) = 1;                   // pula quadro se a taxa estourar (melhor que acumular atraso)
            *(int*)(p + PMaxBitrate) = kbps * 1000;
            *(ushort*)(p + PThreads) = (ushort)threads;
            byte* l0 = p + PLayer0;
            *(int*)(l0 + LWidth) = width;
            *(int*)(l0 + LHeight) = height;
            *(float*)(l0 + LFps) = fps;
            *(int*)(l0 + LBitrate) = kbps * 1000;
            *(int*)(l0 + LMaxBitrate) = kbps * 1000;
            *(int*)(l0 + LSliceMode) = threads > 1 ? 1 : 0; // SM_FIXEDSLCNUM_SLICE: uma fatia por thread
            *(uint*)(l0 + LSliceNum) = (uint)threads;
            Check(((delegate* unmanaged[Cdecl]<void*, byte*, int>)Vt[1])(_enc, p), "InitializeExt");
            _yStride = AlignedBuffer.Align(width);
            _cStride = AlignedBuffer.Align(width / 2);
            _yuv.Ensure((nuint)(_yStride * height + _cStride * (height / 2) * 2 + 64));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void Check(int r, string what)
    {
        if (r != 0) throw new InvalidOperationException($"OpenH264 {what}: {r}");
    }

    public void Encode(in BgraFrame f, bool forceKey, H264Output output)
    {
        int ySize = _yStride * Height, cSize = _cStride * (Height / 2);
        byte* yuv = _yuv.Ptr;
        {
            byte* src = f.Data;
            int stride = f.Stride;
            byte** planes = stackalloc byte*[4] { yuv, yuv + ySize, yuv + ySize + cSize, null };
            int* strides = stackalloc int[4] { _yStride, _cStride, _cStride, 0 };
            _scaler.Convert(&src, &stride, f.Width, f.Height, Ff.PixBgra, planes, strides, Width, Height, Ff.PixYuv420p);
            // ForceIntraFrame(bool bIDR, int iLayerId = -1): o segundo argumento tem que ir (-1 = todas as camadas); sem
            // ele, o lixo do registrador vira índice de camada e o OpenH264 lê fora do vetor.
            if (forceKey) ((delegate* unmanaged[Cdecl]<void*, byte, int, int>)Vt[6])(_enc, 1, -1);

            byte* pic = stackalloc byte[SrcSize];
            new Span<byte>(pic, SrcSize).Clear();
            *(int*)pic = VideoFormatI420;
            for (int i = 0; i < 3; i++)
            {
                ((int*)(pic + 4))[i] = strides[i];
                ((byte**)(pic + 24))[i] = planes[i];
            }
            *(int*)(pic + 56) = Width;
            *(int*)(pic + 60) = Height;
            *(long*)(pic + 64) = _frameNo++ * 1000 / _fps;

            byte* bs = stackalloc byte[BsSize];
            new Span<byte>(bs, BsSize).Clear();
            Check(((delegate* unmanaged[Cdecl]<void*, byte*, byte*, int>)Vt[4])(_enc, pic, bs), "EncodeFrame");
            int type = *(int*)(bs + BsFrameType);
            if (type == FrameTypeSkip) return;
            int layers = *(int*)bs, total = 0;
            for (int li = 0; li < layers; li++)
            {
                byte* layer = bs + BsLayers + li * LayerSize;
                int nals = *(int*)(layer + LNalCount);
                int* lens = *(int**)(layer + LNalLen);
                byte* buf = *(byte**)(layer + LBuf);
                int size = 0;
                for (int n = 0; n < nals; n++) size += lens[n];
                if (total + size > _out.Length) throw new InvalidOperationException("OpenH264: quadro grande demais");
                new ReadOnlySpan<byte>(buf, size).CopyTo(_out.AsSpan(total));
                total += size;
            }
            if (total > 0) output(_out.AsSpan(0, total), type == FrameTypeIdr);
        }
    }

    public void Dispose()
    {
        if (_enc != null)
        {
            try { ((delegate* unmanaged[Cdecl]<void*, int>)Vt[3])(_enc); } catch { }
            _destroy(_enc);
            _enc = null;
        }
        _scaler.Dispose();
        _yuv.Dispose();
    }
}
