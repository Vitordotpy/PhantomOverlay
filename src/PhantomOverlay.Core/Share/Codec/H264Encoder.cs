using System.Diagnostics;

namespace PhantomOverlay.Share.Codec;

/// <summary>Um quadro capturado em BGRA na memória (linha 0 no topo).</summary>
internal readonly unsafe struct BgraFrame(byte* data, int stride, int width, int height, long captureUnixUs)
{
    public byte* Data { get; } = data;
    public int Stride { get; } = stride;
    public int Width { get; } = width;
    public int Height { get; } = height;
    /// <summary>Momento da captura (microssegundos do relógio de parede, Unix).</summary>
    public long CaptureUnixUs { get; } = captureUnixUs;
}

/// <summary>Codificador H.264: recebe quadros BGRA e devolve unidades de acesso em Annex B (00 00 00 01 + NAL).</summary>
internal interface IH264Encoder : IDisposable
{
    /// <summary>Codificador escolhido (constante de <see cref="H264Encoders"/>).</summary>
    string Id { get; }
    bool Hardware { get; }
    int Width { get; }
    int Height { get; }
    /// <summary>Codifica um quadro (escala para Width x Height se precisar). <paramref name="output"/> recebe cada quadro
    /// codificado e se ele é chave (IDR). Pode não sair nada (o codificador às vezes segura um quadro).</summary>
    unsafe void Encode(in BgraFrame frame, bool forceKey, H264Output output);
    /// <summary>
    /// Muda a taxa sem reabrir (qualidade automática). false = este codificador não sabe; quem chama reabre (custa uns
    /// 0,5 s sem quadros e um quadro-chave).
    /// </summary>
    bool TrySetBitrate(int kbps) => false;
}

internal delegate void H264Output(ReadOnlySpan<byte> annexB, bool key);

/// <summary>
/// Codificadores do FFmpeg: h264_nvenc (NVIDIA), h264_vaapi (Intel/AMD no Linux), h264_amf (AMD no Windows), h264_mf
/// (Media Foundation: placa de vídeo ou o codificador por software do Windows). Todos recebem NV12 convertido na CPU pelo
/// swscale (um caminho só para todos; ~3 ms por quadro 1080p), configurados para latência baixa: sem quadros B, taxa
/// constante com buffer de ~2 quadros, quadro-chave a cada 4 s ou quando alguém pede (espectador novo ou perda).
/// </summary>
internal sealed unsafe class FfH264Encoder : IH264Encoder
{
    private void* _ctx, _frame, _hwFrame, _pkt, _hwDevice, _hwFrames;
    private readonly Scaler _scaler = new();
    private readonly bool _vaapi;
    private readonly int _fps;
    private long _pts;

    public string Id { get; }
    public bool Hardware { get; }
    public int Width { get; }
    public int Height { get; }

    public FfH264Encoder(string id, int width, int height, int fps, int kbps)
    {
        Id = id;
        Width = width;
        Height = height;
        _vaapi = id == H264Encoders.Vaapi;
        _fps = fps;
        string codecName = id switch
        {
            H264Encoders.Nvenc => "h264_nvenc",
            H264Encoders.Vaapi => "h264_vaapi",
            H264Encoders.Amf => "h264_amf",
            H264Encoders.MfHardware or H264Encoders.MfSoftware => "h264_mf",
            _ => throw new ArgumentException(id),
        };
        Hardware = id != H264Encoders.MfSoftware;
        try
        {
            void* codec = Ff.FindEncoder(codecName);
            if (codec == null) throw new InvalidOperationException($"{codecName} não existe nesta compilação do FFmpeg");
            _ctx = Ff.avcodec_alloc_context3(codec);
            var c = _ctx;
            Ff.Set(c, Ff.Cc.Width, width);
            Ff.Set(c, Ff.Cc.Height, height);
            Ff.Set(c, Ff.Cc.TimeBase, new AVRational(1, fps));
            Ff.Set(c, Ff.Cc.Framerate, new AVRational(fps, 1));
            Ff.Set(c, Ff.Cc.PixFmt, _vaapi ? Ff.PixVaapi : Ff.PixNv12);
            long bps = kbps * 1000L;
            Ff.Set(c, Ff.Cc.BitRate, bps);
            Ff.Set(c, Ff.Cc.RcMaxRate, bps);
            Ff.Set(c, Ff.Cc.RcBufferSize, (int)Math.Min(int.MaxValue, bps * 2 / fps)); // ~2 quadros: latência baixa
            Ff.Set(c, Ff.Cc.GopSize, fps * 4);
            Ff.Set(c, Ff.Cc.MaxBFrames, 0);
            Ff.Set(c, Ff.Cc.Colorspace, 6);  // BT.601 (AVCOL_SPC_SMPTE170M): a mesma matriz do swscale nos dois lados
            Ff.Set(c, Ff.Cc.ColorRange, 1);  // faixa limitada (MPEG)

            switch (id)
            {
                case H264Encoders.Nvenc:
                    Ff.Opt(c, "preset", "p2");
                    Ff.Opt(c, "tune", "ull");
                    // VBR com teto na taxa escolhida: tela parada ou janela pequena não enchem a rede à toa (em CBR, uma
                    // janela 300x300 parada mandava os 12 Mbit/s inteiros); o buffer de 2 quadros segura o atraso.
                    Ff.Opt(c, "rc", "vbr");
                    Ff.OptInt(c, "zerolatency", 1);
                    Ff.OptInt(c, "delay", 0);
                    Ff.OptInt(c, "forced-idr", 1);
                    Ff.Opt(c, "profile", "high");
                    break;
                case H264Encoders.Vaapi:
                    Ff.Opt(c, "rc_mode", "CBR");
                    Ff.OptInt(c, "async_depth", 1);
                    Ff.Opt(c, "profile", "high");
                    CreateVaapiFrames(width, height);
                    break;
                case H264Encoders.Amf:
                    Ff.Opt(c, "usage", "ultralowlatency");
                    Ff.Opt(c, "quality", "speed");
                    Ff.Opt(c, "rc", "cbr");
                    Ff.OptInt(c, "forced_idr", 1);
                    break;
                case H264Encoders.MfHardware:
                case H264Encoders.MfSoftware:
                    Ff.OptInt(c, "hw_encoding", id == H264Encoders.MfHardware ? 1 : 0);
                    Ff.Opt(c, "rate_control", "cbr");
                    Ff.Opt(c, "scenario", "display_remoting");
                    break;
            }

            int r = Ff.avcodec_open2(c, codec, null);
            if (r < 0) throw new InvalidOperationException($"{codecName}: {Ff.Err(r)}");

            _frame = Ff.av_frame_alloc();
            Ff.Set(_frame, Ff.Fr.Format, Ff.PixNv12);
            Ff.Set(_frame, Ff.Fr.Width, width);
            Ff.Set(_frame, Ff.Fr.Height, height);
            r = Ff.av_frame_get_buffer(_frame, 32);
            if (r < 0) throw new InvalidOperationException($"av_frame_get_buffer: {Ff.Err(r)}");
            if (_vaapi) _hwFrame = Ff.av_frame_alloc();
            _pkt = Ff.av_packet_alloc();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateVaapiFrames(int w, int h)
    {
        void* dev = null;
        // Nulo = o primeiro /dev/dri/renderD* que a libva aceitar.
        int r = Ff.av_hwdevice_ctx_create(&dev, Ff.HwVaapi, null, null, 0);
        if (r < 0) throw new InvalidOperationException($"VAAPI: {Ff.Err(r)}");
        _hwDevice = dev;
        _hwFrames = Ff.av_hwframe_ctx_alloc(dev);
        if (_hwFrames == null) throw new InvalidOperationException("VAAPI: av_hwframe_ctx_alloc");
        void* fc = Ff.Get<nint>(_hwFrames, Ff.BufData).ToPointer();
        Ff.Set(fc, Ff.Hwf.Format, Ff.PixVaapi);
        Ff.Set(fc, Ff.Hwf.SwFormat, Ff.PixNv12);
        Ff.Set(fc, Ff.Hwf.Width, w);
        Ff.Set(fc, Ff.Hwf.Height, h);
        Ff.Set(fc, Ff.Hwf.InitialPoolSize, 8);
        r = Ff.av_hwframe_ctx_init(_hwFrames);
        if (r < 0) throw new InvalidOperationException($"VAAPI (superfícies): {Ff.Err(r)}");
        Ff.Set(_ctx, Ff.Cc.HwFramesCtx, (nint)Ff.av_buffer_ref(_hwFrames));
    }

    /// <summary>
    /// NVENC: o FFmpeg reconfigura a taxa no quadro seguinte quando ela muda no contexto (precisa da placa aceitar mudança
    /// de taxa sem recomeçar, o que as NVIDIA desde a Kepler aceitam). Os outros reabrem.
    /// </summary>
    public bool TrySetBitrate(int kbps)
    {
        if (Id != H264Encoders.Nvenc || _ctx == null) return false;
        long bps = kbps * 1000L;
        Ff.Set(_ctx, Ff.Cc.BitRate, bps);
        Ff.Set(_ctx, Ff.Cc.RcMaxRate, bps);
        Ff.Set(_ctx, Ff.Cc.RcBufferSize, (int)Math.Min(int.MaxValue, bps * 2 / _fps));
        return true;
    }

    public void Encode(in BgraFrame f, bool forceKey, H264Output output)
    {
        int r = Ff.av_frame_make_writable(_frame);
        if (r < 0) throw new InvalidOperationException($"av_frame_make_writable: {Ff.Err(r)}");
        byte* src = f.Data;
        int stride = f.Stride;
        _scaler.Convert(&src, &stride, f.Width, f.Height, Ff.PixBgra,
                        (byte**)((byte*)_frame + Ff.Fr.Data), (int*)((byte*)_frame + Ff.Fr.Linesize), Width, Height, Ff.PixNv12);

        void* send = _frame;
        if (_vaapi)
        {
            Ff.av_frame_unref(_hwFrame);
            r = Ff.av_hwframe_get_buffer(_hwFrames, _hwFrame, 0);
            if (r < 0) throw new InvalidOperationException($"VAAPI: {Ff.Err(r)}");
            r = Ff.av_hwframe_transfer_data(_hwFrame, _frame, 0);
            if (r < 0) throw new InvalidOperationException($"VAAPI (envio): {Ff.Err(r)}");
            send = _hwFrame;
        }
        Ff.Set(send, Ff.Fr.Pts, _pts++);
        Ff.Set(send, Ff.Fr.PictType, forceKey ? Ff.PictI : 0);
        int flags = Ff.Get<int>(send, Ff.Fr.Flags);
        Ff.Set(send, Ff.Fr.Flags, forceKey ? flags | Ff.FrameFlagKey : flags & ~Ff.FrameFlagKey);

        r = Ff.avcodec_send_frame(_ctx, send);
        if (r < 0 && r != Ff.EAGAIN) throw new InvalidOperationException($"{Id}: {Ff.Err(r)}");
        while (true)
        {
            r = Ff.avcodec_receive_packet(_ctx, _pkt);
            if (r == Ff.EAGAIN || r == Ff.AVERROR_EOF) break;
            if (r < 0) throw new InvalidOperationException($"{Id}: {Ff.Err(r)}");
            try
            {
                byte* data = (byte*)Ff.Get<nint>(_pkt, Ff.Pk.Data);
                int size = Ff.Get<int>(_pkt, Ff.Pk.Size);
                bool key = (Ff.Get<int>(_pkt, Ff.Pk.Flags) & Ff.PktFlagKey) != 0;
                if (size > 0) output(new ReadOnlySpan<byte>(data, size), key);
            }
            finally { Ff.av_packet_unref(_pkt); }
        }
    }

    public void Dispose()
    {
        fixed (void** p = &_pkt) if (_pkt != null) Ff.av_packet_free(p);
        fixed (void** p = &_frame) if (_frame != null) Ff.av_frame_free(p);
        fixed (void** p = &_hwFrame) if (_hwFrame != null) Ff.av_frame_free(p);
        fixed (void** p = &_ctx) if (_ctx != null) Ff.avcodec_free_context(p);
        fixed (void** p = &_hwFrames) if (_hwFrames != null) Ff.av_buffer_unref(p);
        fixed (void** p = &_hwDevice) if (_hwDevice != null) Ff.av_buffer_unref(p);
        _scaler.Dispose();
    }
}

/// <summary>Escolha do codificador: tenta na ordem de preferência até um abrir e codificar um quadro de teste.</summary>
internal static class H264Encoders
{
    public const string Auto = "auto", Nvenc = "nvenc", Vaapi = "vaapi", Amf = "amf", MfHardware = "mf", MfSoftware = "mf-sw", OpenH264 = "openh264";

    /// <summary>Nome para mostrar.</summary>
    public static string Display(string id) => id switch
    {
        Nvenc => "NVIDIA NVENC",
        Vaapi => "VAAPI",
        Amf => "AMD AMF",
        MfHardware => L.T("Media Foundation (placa de vídeo)"),
        MfSoftware => L.T("Media Foundation (software)"),
        OpenH264 => L.T("OpenH264 (software)"),
        _ => id,
    };

    /// <summary>Ordem de tentativa neste sistema (placa de vídeo primeiro, software por último).</summary>
    public static string[] Order(string preference)
    {
        string[] all = OperatingSystem.IsWindows()
            ? new[] { Nvenc, Amf, MfHardware, MfSoftware, OpenH264 }
            : new[] { Nvenc, Vaapi, OpenH264 };
        if (preference == Auto || !all.Contains(preference)) return all;
        return new[] { preference }.Concat(all.Where(a => a != preference)).ToArray();
    }

    /// <summary>
    /// Abre o primeiro codificador que funcionar para esse tamanho. Os que falham ficam em <paramref name="failures"/>
    /// (para o log e a tela). Lança exceção (mensagem traduzida) se nenhum servir.
    /// </summary>
    public static unsafe IH264Encoder Open(string preference, int width, int height, int fps, int kbps, List<string> failures, bool allowDownload)
    {
        foreach (var id in Order(preference))
        {
            IH264Encoder? enc = null;
            try
            {
                if (id == OpenH264)
                {
                    if (!OpenH264Library.Available && !(allowDownload && OpenH264Library.Ensure(out _)))
                    {
                        failures.Add($"{id}: {L.T("biblioteca da Cisco não baixada")}");
                        continue;
                    }
                    enc = new OpenH264Encoder(width, height, fps, kbps);
                }
                else
                {
                    if (!Ff.TryLoad(out var why)) { failures.Add($"{id}: {why}"); continue; }
                    enc = new FfH264Encoder(id, width, height, fps, kbps);
                }
                // Um quadro preto de teste: alguns codificadores só falham no primeiro quadro (ex.: Media Foundation).
                int stride = width * 4;
                bool got = false;
                using (var black = new AlignedBuffer())
                {
                    byte* p = black.Ensure((nuint)(stride * height));
                    new Span<byte>(p, stride * height).Clear();
                    enc.Encode(new BgraFrame(p, stride, width, height, 0), true, (_, _) => got = true);
                }
                AppLog.Info("Share", $"Codificador {id} abriu ({width}x{height}, saída no 1º quadro: {got})");
                return enc;
            }
            catch (Exception ex)
            {
                failures.Add($"{id}: {ex.Message}");
                AppLog.Warn("Share", $"Codificador {id} falhou, tentando o próximo: {ex.Message}");
                enc?.Dispose();
            }
        }
        throw new InvalidOperationException(L.F("Nenhum codificador de vídeo funcionou: {0}", string.Join("; ", failures)));
    }
}
