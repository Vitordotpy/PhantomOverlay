using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Share.Codec;

/// <summary>
/// Decodificador H.264 do FFmpeg, com aceleração pela placa de vídeo quando houver (NVDEC/CUDA e VAAPI no Linux; D3D11VA,
/// NVDEC e DXVA2 no Windows) e o decodificador por software como reserva (rápido: ~3-5 ms por quadro 1080p com SIMD).
/// O quadro sai em BGRA (swscale), pronto para a janela de quem assiste. Sem threads de quadro (que somariam atraso).
/// </summary>
internal sealed unsafe class H264Decoder : IDisposable
{
    private void* _ctx, _frame, _swFrame, _pkt, _hwDevice;
    private readonly Scaler _scaler = new();
    private int _hwPixFmt = Ff.PixNone;

    /// <summary>Aceleração em uso ("NVDEC", "VAAPI", "D3D11VA"...) ou null = software.</summary>
    public string? HwName { get; private set; }

    // get_format: o FFmpeg oferece os formatos possíveis; escolhemos o da placa se aparecer, senão o primeiro de software.
    private static readonly ConcurrentDictionary<nint, int> _wanted = new();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int GetFormat(void* ctx, int* fmts)
    {
        _wanted.TryGetValue((nint)ctx, out int want);
        int first = Ff.PixNone;
        for (int* p = fmts; *p != Ff.PixNone; p++)
        {
            if (*p == want) return want;
            // Formatos de software: qualquer um que não seja de superfície da placa.
            if (first == Ff.PixNone && *p is not (Ff.PixVaapi or Ff.PixCuda or Ff.PixD3d11 or Ff.PixDxva2 or 116 /* D3D11VA_VLD */)) first = *p;
        }
        return first;
    }

    public H264Decoder(bool tryHardware)
    {
        if (!Ff.TryLoad(out var why)) throw new InvalidOperationException(why);
        void* codec = Ff.avcodec_find_decoder(Ff.CodecIdH264);
        if (codec == null) throw new InvalidOperationException("decodificador h264 ausente");
        _ctx = Ff.avcodec_alloc_context3(codec);
        Ff.Set(_ctx, Ff.Cc.Flags, Ff.Get<int>(_ctx, Ff.Cc.Flags) | Ff.CodecFlagLowDelay);
        Ff.Set(_ctx, Ff.Cc.Flags2, Ff.Get<int>(_ctx, Ff.Cc.Flags2) | Ff.CodecFlag2Fast);
        Ff.Set(_ctx, Ff.Cc.ThreadCount, 1);
        if (tryHardware) TryHardware();
        int r = Ff.avcodec_open2(_ctx, codec, null);
        if (r < 0 && _hwDevice != null)
        {
            // Sem a placa: volta para software.
            AppLog.Warn("Share", $"Decodificação {HwName} falhou ao abrir ({Ff.Err(r)}), usando software");
            fixed (void** p = &_ctx) Ff.avcodec_free_context(p);
            fixed (void** p = &_hwDevice) Ff.av_buffer_unref(p);
            HwName = null;
            _ctx = Ff.avcodec_alloc_context3(codec);
            Ff.Set(_ctx, Ff.Cc.Flags, Ff.Get<int>(_ctx, Ff.Cc.Flags) | Ff.CodecFlagLowDelay);
            Ff.Set(_ctx, Ff.Cc.ThreadCount, 1);
            r = Ff.avcodec_open2(_ctx, codec, null);
        }
        if (r < 0) throw new InvalidOperationException($"h264: {Ff.Err(r)}");
        _frame = Ff.av_frame_alloc();
        _swFrame = Ff.av_frame_alloc();
        _pkt = Ff.av_packet_alloc();
    }

    private void TryHardware()
    {
        (int Type, int Pix, string Name)[] candidates = OperatingSystem.IsWindows()
            ? new[] { (Ff.HwD3d11va, Ff.PixD3d11, "D3D11VA"), (Ff.HwCuda, Ff.PixCuda, "NVDEC"), (Ff.HwDxva2, Ff.PixDxva2, "DXVA2") }
            : new[] { (Ff.HwCuda, Ff.PixCuda, "NVDEC"), (Ff.HwVaapi, Ff.PixVaapi, "VAAPI") };
        foreach (var (type, pix, name) in candidates)
        {
            void* dev = null;
            if (Ff.av_hwdevice_ctx_create(&dev, type, null, null, 0) < 0 || dev == null) continue;
            _hwDevice = dev;
            _hwPixFmt = pix;
            HwName = name;
            Ff.Set(_ctx, Ff.Cc.HwDeviceCtx, (nint)Ff.av_buffer_ref(dev));
            _wanted[(nint)_ctx] = pix;
            Ff.Set(_ctx, Ff.Cc.GetFormat, (nint)(delegate* unmanaged[Cdecl]<void*, int*, int>)&GetFormat);
            return;
        }
    }

    /// <summary>
    /// Decodifica uma unidade de acesso (Annex B). Para cada quadro pronto chama <paramref name="sink"/> com o BGRA
    /// (válido só durante a chamada). Devolve false se o FFmpeg recusou os dados (quadro corrompido).
    /// </summary>
    public bool Decode(byte[] data, int length, Action<nint, int, int, int> sink)
    {
        bool ok = true;
        fixed (byte* p = data)
        {
            Ff.Set(_pkt, Ff.Pk.Data, (nint)p);
            Ff.Set(_pkt, Ff.Pk.Size, length);
            int r = Ff.avcodec_send_packet(_ctx, _pkt);
            Ff.Set(_pkt, Ff.Pk.Data, (nint)0);
            Ff.Set(_pkt, Ff.Pk.Size, 0);
            if (r < 0 && r != Ff.EAGAIN) ok = false;
        }
        while (true)
        {
            int r = Ff.avcodec_receive_frame(_ctx, _frame);
            if (r == Ff.EAGAIN || r == Ff.AVERROR_EOF) break;
            if (r < 0) { ok = false; break; }
            try
            {
                void* f = _frame;
                // Quadro remendado pelo decodificador (referência faltando): não vai para a tela.
                if ((Ff.Get<int>(_frame, Ff.Fr.Flags) & Ff.FrameFlagCorrupt) != 0) { ok = false; continue; }
                if (Ff.Get<int>(_frame, Ff.Fr.Format) == _hwPixFmt)
                {
                    Ff.av_frame_unref(_swFrame);
                    if (Ff.av_hwframe_transfer_data(_swFrame, _frame, 0) < 0) { ok = false; continue; }
                    f = _swFrame;
                }
                int w = Ff.Get<int>(f, Ff.Fr.Width), h = Ff.Get<int>(f, Ff.Fr.Height), fmt = Ff.Get<int>(f, Ff.Fr.Format);
                int stride = AlignedBuffer.Align(w * 4);
                byte* dst = _out.Ensure((nuint)(stride * h));
                _scaler.Convert((byte**)((byte*)f + Ff.Fr.Data), (int*)((byte*)f + Ff.Fr.Linesize), w, h, fmt, &dst, &stride, w, h, Ff.PixBgra);
                sink((nint)dst, stride, w, h);
            }
            finally
            {
                Ff.av_frame_unref(_frame);
                Ff.av_frame_unref(_swFrame);
            }
        }
        return ok;
    }

    private readonly AlignedBuffer _out = new();

    public void Dispose()
    {
        if (_ctx != null) _wanted.TryRemove((nint)_ctx, out _);
        fixed (void** p = &_pkt) if (_pkt != null) Ff.av_packet_free(p);
        fixed (void** p = &_frame) if (_frame != null) Ff.av_frame_free(p);
        fixed (void** p = &_swFrame) if (_swFrame != null) Ff.av_frame_free(p);
        fixed (void** p = &_ctx) if (_ctx != null) Ff.avcodec_free_context(p);
        fixed (void** p = &_hwDevice) if (_hwDevice != null) Ff.av_buffer_unref(p);
        _scaler.Dispose();
        _out.Dispose();
    }
}
