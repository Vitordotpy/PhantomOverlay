using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PhantomOverlay.Share.Audio;
using PhantomOverlay.Share.Codec;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// Vídeo em loop (MP4/MOV/M4V/MKV/WebM) pelo FFmpeg do app. A decodificação roda numa thread própria, pela placa de vídeo
/// quando dá (NVDEC/VAAPI no Linux; D3D11VA, NVDEC ou DXVA2 no Windows) e pelo processador senão. O quadro vai para a
/// placa em YUV (NV12 ou I420) e vira RGB no shader, sem conversão no processador. Com limite de FPS menor que o do vídeo,
/// os quadros que não vão aparecer nem saem da placa. O som (opcional) tem uma thread e uma leitura do arquivo só dele,
/// presas ao mesmo relógio.
/// </summary>
internal sealed unsafe class VideoSource : WallSource
{
    private const int QueueMax = 4;

    private readonly object _qLock = new();
    private readonly Queue<(nint Frame, double T)> _queue = new();
    private Thread? _video, _audio;
    private volatile bool _stop;
    private double _fps = 30;
    private bool _gotFirst;

    // Texturas (thread de desenho)
    private uint _ty, _tu, _tv;
    private (int W, int H) _sy, _su, _sv;
    private bool _nv12, _hasFrame;
    private YuvMatrix _matrix = YuvMatrix.For(true, false);

    public VideoSource(string path, SourceOptions o) : base(path, WallpaperKind.Video, o) { }

    public override bool Ready => _hasFrame || Error != null;

    public override void Start()
    {
        if (!FfMedia.TryLoad(out var why)) { Error = why; return; }
        _video = new Thread(VideoLoop) { IsBackground = true, Name = "Wallpaper-video", Priority = ThreadPriority.BelowNormal };
        _video.Start();
        if (Options.Sound)
        {
            _audio = new Thread(AudioLoop) { IsBackground = true, Name = "Wallpaper-audio" };
            _audio.Start();
        }
    }

    // ---------------- Decodificação do vídeo ----------------

    private static readonly ConcurrentDictionary<nint, int> _wanted = new();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int GetFormat(void* ctx, int* fmts)
    {
        _wanted.TryGetValue((nint)ctx, out int want);
        int first = Ff.PixNone;
        for (int* p = fmts; *p != Ff.PixNone; p++)
        {
            if (*p == want) return want;
            if (first == Ff.PixNone && *p is not (Ff.PixVaapi or Ff.PixCuda or Ff.PixD3d11 or Ff.PixDxva2 or FfMedia.PixD3d11vaVld)) first = *p;
        }
        return first;
    }

    /// <summary>Liga a decodificação pela placa (o primeiro tipo que o codec aceita e que abre neste PC).</summary>
    private (nint Device, int Pix, string Name) TryHardware(void* codec, void* ctx)
    {
        (int Type, string Name)[] order = OperatingSystem.IsWindows()
            ? new[] { (Ff.HwD3d11va, "D3D11VA"), (Ff.HwCuda, "NVDEC"), (Ff.HwDxva2, "DXVA2") }
            : new[] { (Ff.HwCuda, "NVDEC"), (Ff.HwVaapi, "VAAPI") };
        foreach (var (type, name) in order)
        {
            int pix = Ff.PixNone;
            for (int i = 0; ; i++)
            {
                void* cfg = FfMedia.avcodec_get_hw_config(codec, i);
                if (cfg == null) break;
                if ((Ff.Get<int>(cfg, FfMedia.Hwc.Methods) & FfMedia.HwConfigDeviceCtx) != 0 && Ff.Get<int>(cfg, FfMedia.Hwc.DeviceType) == type)
                {
                    pix = Ff.Get<int>(cfg, FfMedia.Hwc.PixFmt);
                    break;
                }
            }
            if (pix == Ff.PixNone) continue;
            void* dev = null;
            if (Ff.av_hwdevice_ctx_create(&dev, type, null, null, 0) < 0 || dev == null) continue;
            Ff.Set(ctx, FfMedia.Cc.HwDeviceCtx, (nint)Ff.av_buffer_ref(dev));
            Ff.Set(ctx, FfMedia.Cc.ExtraHwFrames, 4);
            _wanted[(nint)ctx] = pix;
            Ff.Set(ctx, FfMedia.Cc.GetFormat, (nint)(delegate* unmanaged[Cdecl]<void*, int*, int>)&GetFormat);
            return ((nint)dev, pix, name);
        }
        return (0, Ff.PixNone, "");
    }

    private void VideoLoop()
    {
        void* ic = null, ctx = null, pkt = null, frame = null, hwDev = null;
        var scaler = new Scaler();
        try
        {
            ic = FfMedia.Open(Path);
            void* codec = null;
            int si = FfMedia.av_find_best_stream(ic, FfMedia.MediaVideo, -1, -1, &codec, 0);
            if (si < 0 || codec == null) throw new InvalidOperationException(si < 0 ? L.T("O arquivo não tem vídeo.") : L.T("O formato de vídeo deste arquivo não é suportado (use H.264, H.265, VP8, VP9 ou AV1)."));
            uint n = Ff.Get<uint>(ic, FfMedia.Fc.NbStreams);
            for (int i = 0; i < n; i++) Ff.Set(FfMedia.Stream(ic, i), FfMedia.St.Discard, i == si ? FfMedia.DiscardDefault : FfMedia.DiscardAll);
            void* st = FfMedia.Stream(ic, si);
            void* par = (void*)Ff.Get<nint>(st, FfMedia.St.Codecpar);
            double tb = FfMedia.TimeBase(st);
            long start = Ff.Get<long>(st, FfMedia.St.StartTime);
            if (start == FfMedia.NoPts) start = 0;
            var afr = Ff.Get<AVRational>(st, FfMedia.St.AvgFrameRate);
            if (afr.Num > 0 && afr.Den > 0) _fps = Math.Clamp((double)afr.Num / afr.Den, 1, 240);
            int codecId = Ff.Get<int>(par, FfMedia.Par.CodecId);
            string codecName = FfMedia.CodecName(codecId);

            // Abre pela placa; se não der (codec ou perfil que ela não faz), pelo processador.
            string? hwName = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ctx = Ff.avcodec_alloc_context3(codec);
                FfMedia.avcodec_parameters_to_context(ctx, par);
                Ff.Set(ctx, FfMedia.Cc.PktTimebase, Ff.Get<AVRational>(st, FfMedia.St.TimeBase));
                if (attempt == 0 && Options.Hardware)
                {
                    var hw = TryHardware(codec, ctx);
                    if (hw.Device != 0) { hwDev = (void*)hw.Device; hwName = hw.Name; }
                }
                if (hwDev == null)
                {
                    Ff.Set(ctx, FfMedia.Cc.ThreadCount, Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
                    Ff.Set(ctx, FfMedia.Cc.ThreadType, FfMedia.ThreadFrame | FfMedia.ThreadSlice);
                }
                int r = Ff.avcodec_open2(ctx, codec, null);
                if (r >= 0) break;
                _wanted.TryRemove((nint)ctx, out _);
                Ff.avcodec_free_context(&ctx);
                if (hwDev != null) { Ff.av_buffer_unref(&hwDev); hwDev = null; hwName = null; continue; }
                throw new InvalidOperationException(L.F("O decodificador {0} não abriu ({1}).", codecName, Ff.Err(r)));
            }
            int w = Ff.Get<int>(par, FfMedia.Par.Width), h = Ff.Get<int>(par, FfMedia.Par.Height);
            ContentW = w; ContentH = h;
            HwDecoder = hwName;
            string decoder = hwName ?? L.T("processador");
            Info = $"{codecName.ToUpperInvariant()} {w}×{h} · {_fps:0.##} FPS · {L.T("decodificação")}: {decoder}";
            AppLog.Info("Wallpaper", $"Vídeo {System.IO.Path.GetFileName(Path)}: {codecName} {w}x{h} {_fps:0.##} fps, decodificação {hwName ?? "software"}");

            double duration = FfMedia.Duration(ic);
            pkt = Ff.av_packet_alloc();
            frame = Ff.av_frame_alloc();
            double offset = 0, firstT = double.NaN, lastT = 0, lastSlot = double.NaN;
            int hwPix = hwDev != null ? _wanted.GetValueOrDefault((nint)ctx, Ff.PixNone) : Ff.PixNone;
            int failures = 0;
            bool loggedHwFail = false, labelled = false;
            void* cctx = ctx, cframe = frame; // cópias para a função local (as originais têm o endereço usado no finally)

            bool Receive()
            {
                void* ctx = cctx, frame = cframe;
                while (!_stop)
                {
                    int r = Ff.avcodec_receive_frame(ctx, frame);
                    if (r == Ff.EAGAIN || r == Ff.AVERROR_EOF) return true;
                    if (r < 0) return false;
                    long pts = Ff.Get<long>(frame, FfMedia.Fr.BestEffortTs);
                    double t = pts == FfMedia.NoPts ? lastT + 1 / _fps : (pts - start) * tb;
                    if (double.IsNaN(firstT)) firstT = t;
                    lastT = t;
                    double at = t - firstT + offset;
                    // Limite de FPS: um quadro por intervalo; os outros nem saem da placa.
                    int lim = Options.FpsLimit;
                    if (lim > 0 && lim < _fps - 0.5)
                    {
                        double slot = Math.Floor(at * lim + 1e-3);
                        if (slot == lastSlot) { Ff.av_frame_unref(frame); continue; }
                        lastSlot = slot;
                    }
                    void* outF = Ff.av_frame_alloc();
                    int fmt = Ff.Get<int>(frame, FfMedia.Fr.Format);
                    if (!labelled)
                    {
                        // A placa pode recusar o perfil (ex.: H.264 de 10 bits na NVIDIA): aí o FFmpeg cai para o processador.
                        labelled = true;
                        bool onGpu = hwPix != Ff.PixNone && fmt == hwPix;
                        HwDecoder = onGpu ? hwName : null;
                        Info = $"{codecName.ToUpperInvariant()} {ContentW}×{ContentH} · {_fps:0.##} FPS · {L.T("decodificação")}: {(onGpu ? hwName : L.T("processador"))}";
                        if (!onGpu && hwName != null) AppLog.Info("Wallpaper", $"{System.IO.Path.GetFileName(Path)}: a placa não decodifica este perfil; usando o processador");
                    }
                    if (fmt == hwPix && hwPix != Ff.PixNone)
                    {
                        int tr = Ff.av_hwframe_transfer_data(outF, frame, 0);
                        if (tr < 0)
                        {
                            Ff.av_frame_free(&outF);
                            Ff.av_frame_unref(frame);
                            if (!loggedHwFail) { loggedHwFail = true; AppLog.Warn("Wallpaper", $"Cópia do quadro da placa falhou: {Ff.Err(tr)}"); }
                            continue;
                        }
                        Ff.Set(outF, FfMedia.Fr.ColorRange, Ff.Get<int>(frame, FfMedia.Fr.ColorRange));
                        Ff.Set(outF, FfMedia.Fr.Colorspace, Ff.Get<int>(frame, FfMedia.Fr.Colorspace));
                    }
                    else FfMedia.av_frame_move_ref(outF, frame);
                    Ff.av_frame_unref(frame);
                    outF = Normalize(outF, scaler);
                    if (outF == null) continue;
                    if (!Enqueue((nint)outF, at)) { Ff.av_frame_free(&outF); return true; }
                }
                return true;
            }

            while (!_stop)
            {
                int r = FfMedia.av_read_frame(ic, pkt);
                if (r < 0)
                {
                    // Fim (ou erro de leitura): esvazia o decodificador e volta ao começo.
                    Ff.avcodec_send_packet(ctx, null);
                    Receive();
                    double len = duration > 0 ? duration : lastT - (double.IsNaN(firstT) ? 0 : firstT) + 1 / _fps;
                    if (double.IsNaN(firstT)) throw new InvalidOperationException(L.T("O vídeo não tem nenhum quadro que dê para mostrar."));
                    offset += Math.Max(len, 1 / _fps);
                    firstT = double.NaN;
                    FfMedia.av_seek_frame(ic, si, start, FfMedia.SeekBackward);
                    Ff.avcodec_flush_buffers(ctx);
                    continue;
                }
                if (Ff.Get<int>(pkt, FfMedia.Pk.StreamIndex) != si) { Ff.av_packet_unref(pkt); continue; }
                r = Ff.avcodec_send_packet(ctx, pkt);
                Ff.av_packet_unref(pkt);
                if (r < 0 && r != Ff.EAGAIN)
                {
                    if (++failures > 50 && !_gotFirst)
                        throw new InvalidOperationException(hwName != null
                            ? L.F("A placa de vídeo não conseguiu decodificar este vídeo ({0}). Desmarque \"Decodificar vídeo na placa de vídeo\" e tente de novo.", Ff.Err(r))
                            : L.F("O vídeo não pôde ser decodificado ({0}).", Ff.Err(r)));
                    continue;
                }
                if (!Receive() && ++failures > 50 && !_gotFirst)
                    throw new InvalidOperationException(L.T("O vídeo não pôde ser decodificado."));
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AppLog.Warn("Wallpaper", $"Vídeo {System.IO.Path.GetFileName(Path)}: {ex.Message}");
        }
        finally
        {
            if (ctx != null) _wanted.TryRemove((nint)ctx, out _);
            if (frame != null) Ff.av_frame_free(&frame);
            if (pkt != null) Ff.av_packet_free(&pkt);
            if (ctx != null) Ff.avcodec_free_context(&ctx);
            if (hwDev != null) Ff.av_buffer_unref(&hwDev);
            if (ic != null) FfMedia.avformat_close_input(&ic);
            scaler.Dispose();
        }
    }

    /// <summary>Deixa o quadro em NV12 ou I420 (8 bits). 10 bits e outros formatos passam pelo swscale.</summary>
    private static void* Normalize(void* f, Scaler scaler)
    {
        int fmt = Ff.Get<int>(f, FfMedia.Fr.Format);
        if (fmt is Ff.PixNv12 or Ff.PixYuv420p or FfMedia.PixYuvj420p) return f;
        int w = Ff.Get<int>(f, FfMedia.Fr.Width), h = Ff.Get<int>(f, FfMedia.Fr.Height);
        int dstFmt = fmt == FfMedia.PixP010 ? Ff.PixNv12 : Ff.PixYuv420p;
        void* o = Ff.av_frame_alloc();
        Ff.Set(o, FfMedia.Fr.Width, w);
        Ff.Set(o, FfMedia.Fr.Height, h);
        Ff.Set(o, FfMedia.Fr.Format, dstFmt);
        if (Ff.av_frame_get_buffer(o, 32) < 0) { Ff.av_frame_free(&o); Ff.av_frame_free(&f); return null; }
        try
        {
            scaler.Convert((byte**)((byte*)f + FfMedia.Fr.Data), (int*)((byte*)f + FfMedia.Fr.Linesize), w, h, fmt,
                (byte**)((byte*)o + FfMedia.Fr.Data), (int*)((byte*)o + FfMedia.Fr.Linesize), w, h, dstFmt);
        }
        catch { Ff.av_frame_free(&o); Ff.av_frame_free(&f); return null; }
        Ff.Set(o, FfMedia.Fr.ColorRange, Ff.Get<int>(f, FfMedia.Fr.ColorRange));
        Ff.Set(o, FfMedia.Fr.Colorspace, Ff.Get<int>(f, FfMedia.Fr.Colorspace));
        Ff.av_frame_free(&f);
        return o;
    }

    /// <summary>Espera lugar na fila (pausado, a fila fica cheia e a decodificação para). false = parando.</summary>
    private bool Enqueue(nint f, double t)
    {
        lock (_qLock)
        {
            while (_queue.Count >= QueueMax && !_stop) Monitor.Wait(_qLock, 100);
            if (_stop) return false;
            _queue.Enqueue((f, t));
            return true;
        }
    }

    // ---------------- Desenho ----------------

    public override bool Update(WallpaperGl gl)
    {
        nint pick = 0;
        lock (_qLock)
        {
            if (_queue.Count > 0 && !Clock.Started) Clock.StartAt(_queue.Peek().T);
            double now = Clock.Now;
            while (_queue.Count > 0 && _queue.Peek().T <= now + 0.004)
            {
                var (f, _) = _queue.Dequeue();
                if (pick != 0) Free(pick);
                pick = f;
            }
            Monitor.PulseAll(_qLock);
        }
        if (pick == 0) return false;
        try { Upload((void*)pick); }
        finally { Free(pick); }
        _hasFrame = true;
        _gotFirst = true;
        return true;
    }

    private static void Free(nint f)
    {
        void* p = (void*)f;
        Ff.av_frame_free(&p);
    }

    private void Upload(void* f)
    {
        int w = Ff.Get<int>(f, FfMedia.Fr.Width), h = Ff.Get<int>(f, FfMedia.Fr.Height), fmt = Ff.Get<int>(f, FfMedia.Fr.Format);
        byte** d = (byte**)((byte*)f + FfMedia.Fr.Data);
        int* ls = (int*)((byte*)f + FfMedia.Fr.Linesize);
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        _nv12 = fmt == Ff.PixNv12;
        WallpaperGl.Upload(ref _ty, ref _sy, w, h, 1, d[0], ls[0]);
        if (_nv12) WallpaperGl.Upload(ref _tu, ref _su, cw, ch, 2, d[1], ls[1]);
        else
        {
            WallpaperGl.Upload(ref _tu, ref _su, cw, ch, 1, d[1], ls[1]);
            WallpaperGl.Upload(ref _tv, ref _sv, cw, ch, 1, d[2], ls[2]);
        }
        int spc = Ff.Get<int>(f, FfMedia.Fr.Colorspace), range = Ff.Get<int>(f, FfMedia.Fr.ColorRange);
        bool bt709 = spc == FfMedia.SpcBt709 || (spc is not (FfMedia.SpcBt470bg or FfMedia.SpcSmpte170m) && h >= 720);
        _matrix = YuvMatrix.For(bt709, range == FfMedia.ColorRangeJpeg || fmt == FfMedia.PixYuvj420p);
        ContentW = w; ContentH = h;
    }

    public override void Draw(WallpaperGl gl, in DrawContext dc)
    {
        if (!_hasFrame) return;
        var xf = Xform.For(dc.Fit, _sy.W, _sy.H, dc.W, dc.H, dc.Zoom, dc.Px, dc.Py);
        if (_nv12) gl.DrawNv12(_ty, _tu, xf, _matrix);
        else gl.DrawI420(_ty, _tu, _tv, xf, _matrix);
    }

    public override double NextChange()
    {
        if (Error != null && !_hasFrame) return double.PositiveInfinity;
        lock (_qLock)
        {
            if (_queue.Count == 0) return 0.01; // esperando a decodificação
            if (!Clock.Started) return 0;
            return Clock.Paused ? double.PositiveInfinity : Math.Max(0, _queue.Peek().T - Clock.Now);
        }
    }

    // ---------------- Som ----------------

    private void AudioLoop()
    {
        void* ic = null, ctx = null, pkt = null, frame = null, swr = null;
        IShareAudioSink? sink = null;
        byte* outLayout = stackalloc byte[FfMedia.ChannelLayoutSize];
        new Span<byte>(outLayout, FfMedia.ChannelLayoutSize).Clear();
        short[] buf = new short[48000 * 2];
        try
        {
            ic = FfMedia.Open(Path);
            void* codec = null;
            int ai = FfMedia.av_find_best_stream(ic, FfMedia.MediaAudio, -1, -1, &codec, 0);
            if (ai < 0 || codec == null)
            {
                if (ai >= 0) AppLog.Info("Wallpaper", $"Som de {System.IO.Path.GetFileName(Path)}: formato de áudio não suportado");
                return;
            }
            uint n = Ff.Get<uint>(ic, FfMedia.Fc.NbStreams);
            for (int i = 0; i < n; i++) Ff.Set(FfMedia.Stream(ic, i), FfMedia.St.Discard, i == ai ? FfMedia.DiscardDefault : FfMedia.DiscardAll);
            void* st = FfMedia.Stream(ic, ai);
            double tb = FfMedia.TimeBase(st);
            long start = Ff.Get<long>(st, FfMedia.St.StartTime);
            if (start == FfMedia.NoPts) start = 0;
            ctx = Ff.avcodec_alloc_context3(codec);
            FfMedia.avcodec_parameters_to_context(ctx, (void*)Ff.Get<nint>(st, FfMedia.St.Codecpar));
            Ff.Set(ctx, FfMedia.Cc.PktTimebase, Ff.Get<AVRational>(st, FfMedia.St.TimeBase));
            int r = Ff.avcodec_open2(ctx, codec, null);
            if (r < 0) throw new InvalidOperationException($"áudio: {Ff.Err(r)}");
            FfMedia.av_channel_layout_default(outLayout, 2);
            void* s = null;
            r = FfMedia.swr_alloc_set_opts2(&s, outLayout, FfMedia.SampleS16, 48000,
                (byte*)ctx + FfMedia.Cc.ChLayout, Ff.Get<int>(ctx, FfMedia.Cc.SampleFmt), Ff.Get<int>(ctx, FfMedia.Cc.SampleRate), 0, null);
            swr = s;
            if (r < 0 || swr == null || FfMedia.swr_init(swr) < 0) throw new InvalidOperationException("swresample");
            sink = OperatingSystem.IsWindows() ? new WasapiSink() : new PacatSink { StreamName = "Papel de parede", LogArea = "Wallpaper" };
            AppLog.Info("Wallpaper", $"Som de {System.IO.Path.GetFileName(Path)}: {FfMedia.CodecName(Ff.Get<int>(ctx, FfMedia.Cc.CodecId))}, saída {sink.Describe()}");

            double duration = FfMedia.Duration(ic), offset = 0, firstT = double.NaN, lastT = 0;
            pkt = Ff.av_packet_alloc();
            frame = Ff.av_frame_alloc();

            void* cctx = ctx, cframe = frame, cswr = swr;

            void Play()
            {
                void* ctx = cctx, frame = cframe, swr = cswr;
                while (!_stop && Ff.avcodec_receive_frame(ctx, frame) >= 0)
                {
                    long pts = Ff.Get<long>(frame, FfMedia.Fr.BestEffortTs);
                    int ns = Ff.Get<int>(frame, FfMedia.Fr.NbSamples), rate = Math.Max(1, Ff.Get<int>(frame, FfMedia.Fr.SampleRate));
                    double t = pts == FfMedia.NoPts ? lastT : (pts - start) * tb;
                    if (double.IsNaN(firstT)) firstT = t;
                    lastT = t + (double)ns / rate;
                    double at = t - firstT + offset;
                    int outMax = buf.Length / 2;
                    int got;
                    fixed (short* pb = buf)
                    {
                        byte* o = (byte*)pb;
                        got = FfMedia.swr_convert(swr, &o, outMax, (byte**)Ff.Get<nint>(frame, FfMedia.Fr.ExtendedData), ns);
                    }
                    Ff.av_frame_unref(frame);
                    if (got <= 0) continue;
                    // Espera a hora do som (com a folga da saída); pausado, espera; atrasado demais, pula.
                    double lead = sink.LatencyMs / 1000.0;
                    while (!_stop)
                    {
                        if (Clock.Paused || !Clock.Started) { Thread.Sleep(50); continue; }
                        double wait = at - Clock.Now - lead;
                        if (wait <= 0) break;
                        Thread.Sleep(Math.Min(100, Math.Max(1, (int)(wait * 1000))));
                    }
                    if (_stop || at < Clock.Now - 0.25) continue;
                    double g = Options.Sound ? Math.Clamp(Options.Volume, 0, 100) / 100.0 : 0;
                    var chunk = new short[got * 2];
                    for (int i = 0; i < chunk.Length; i++) chunk[i] = (short)(buf[i] * g * g); // curva quadrática: o meio do controle soa como o meio
                    sink.Write(chunk);
                }
            }

            while (!_stop)
            {
                r = FfMedia.av_read_frame(ic, pkt);
                if (r < 0)
                {
                    Ff.avcodec_send_packet(ctx, null);
                    Play();
                    if (double.IsNaN(firstT)) return;
                    offset += duration > 0 ? duration : Math.Max(0.1, lastT - firstT);
                    firstT = double.NaN;
                    FfMedia.av_seek_frame(ic, ai, start, FfMedia.SeekBackward);
                    Ff.avcodec_flush_buffers(ctx);
                    continue;
                }
                if (Ff.Get<int>(pkt, FfMedia.Pk.StreamIndex) != ai) { Ff.av_packet_unref(pkt); continue; }
                Ff.avcodec_send_packet(ctx, pkt);
                Ff.av_packet_unref(pkt);
                Play();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Wallpaper", $"Som de {System.IO.Path.GetFileName(Path)}: {ex.Message}");
        }
        finally
        {
            sink?.Dispose();
            if (swr != null) FfMedia.swr_free(&swr);
            FfMedia.av_channel_layout_uninit(outLayout);
            if (frame != null) Ff.av_frame_free(&frame);
            if (pkt != null) Ff.av_packet_free(&pkt);
            if (ctx != null) Ff.avcodec_free_context(&ctx);
            if (ic != null) FfMedia.avformat_close_input(&ic);
        }
    }

    public override void Dispose()
    {
        _stop = true;
        lock (_qLock) Monitor.PulseAll(_qLock);
        _video?.Join(3000);
        _audio?.Join(3000);
        lock (_qLock)
            while (_queue.Count > 0) Free(_queue.Dequeue().Frame);
        Gles.DeleteTexture(ref _ty);
        Gles.DeleteTexture(ref _tu);
        Gles.DeleteTexture(ref _tv);
    }
}
