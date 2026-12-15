using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>
/// Parte Direct3D 11 do motor: dispositivo, swap chain flip model da janela de saída, texturas e os passes em compute
/// (escala FSR/NIS/Linear, geração de quadros e texto). Usado só pela thread do motor.
/// </summary>
internal sealed unsafe class UpscaleRenderer : IDisposable
{
    /// <summary>Textura com SRV e/ou UAV.</summary>
    internal sealed class Tex : IDisposable
    {
        public ID3D11Texture2D T = null!;
        public ID3D11ShaderResourceView? Srv;
        public ID3D11UnorderedAccessView? Uav;
        public int W, H;
        public void Dispose() { Uav?.Dispose(); Srv?.Dispose(); T?.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsrCB
    {
        public fixed uint Con[16];
        public uint RcasX, RcasY, RcasZ, RcasW;
        public int DstX, DstY, DstW, DstH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommonCB
    {
        public int DstX, DstY, DstW, DstH;
        public int TextX, TextY, TextScale, TextCount;
        public fixed uint Codes[48];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameGenCB
    {
        public int InW, InH, OutW, OutH;
        public int FlowW, FlowH, Radius, HasParent;
        public float InvLumW, InvLumH, Lambda, FlowToSrc;
        public float InvSrcW, InvSrcH, Pad0, Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimestampDisjoint { public ulong Frequency; public int Disjoint; }

    private sealed class Timer
    {
        public ID3D11Query Disjoint = null!, Begin = null!, End = null!;
        public bool Pending;
    }

    private const Format OutFormat = Format.R8G8B8A8_UNorm;
    private const int MaxPyramid = 4;
    private const int Block = 8;

    // Bytecode compilado fica na memória entre um Start e outro (compilar o NIS e o fluxo leva ~1-2 s).
    private static readonly ConcurrentDictionary<string, byte[]> Bytecode = new();

    public ID3D11Device Device { get; }
    private readonly ID3D11DeviceContext _ctx;
    private readonly IDXGIFactory2 _factory;
    private readonly Dictionary<string, ID3D11ComputeShader> _cs = new();
    private readonly ID3D11SamplerState _linear;
    private readonly ID3D11Buffer _fsrCb, _commonCb, _fgCb, _nisCb;
    private readonly Tex _coefScale, _coefUsm;
    private readonly Timer[] _timers = new Timer[6];
    private Timer? _current;

    private IDXGISwapChain1? _swap;
    private SwapChainFlags _swapFlags;
    public nint Waitable { get; private set; }
    public bool Tearing { get; private set; }
    public string AdapterName { get; }

    // Saída (tamanho da janela) e fonte (área do cliente da janela do jogo).
    public int OutW { get; private set; }
    public int OutH { get; private set; }
    public int SrcW { get; private set; }
    public int SrcH { get; private set; }
    private Tex? _outReal, _outMid, _scaleTmp, _mid;
    private readonly Tex?[] _frames = new Tex?[2];
    private readonly Tex?[][] _luma = { new Tex?[MaxPyramid], new Tex?[MaxPyramid] };
    private readonly Tex?[] _flow = new Tex?[MaxPyramid];
    private Tex? _flowRefined;
    private int _levels;
    private int _cur;               // índice em _frames do quadro real mais novo
    private bool _hasPrevious;      // _frames[1 - _cur] tem o quadro real anterior (para interpolar)

    public Tex OutReal => _outReal!;
    public Tex OutMid => _outMid!;
    public bool HasPrevious => _hasPrevious;
    /// <summary>O NIS não aceitou a escala (fora de 1x a 2x) e o FSR foi usado no lugar.</summary>
    public bool NisFallback { get; private set; }

    public UpscaleRenderer(nint monitor)
    {
        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        IDXGIAdapter1? chosen = null, first = null;
        for (uint i = 0; _factory.EnumAdapters1(i, out var a).Success; i++)
        {
            if ((a.Description1.Flags & AdapterFlags.Software) != 0) { a.Dispose(); continue; }
            bool hasMonitor = false;
            for (uint o = 0; a.EnumOutputs(o, out var output).Success; o++)
            {
                if (output.Description.Monitor == monitor) hasMonitor = true;
                output.Dispose();
            }
            if (hasMonitor && chosen == null) chosen = a;
            else if (first == null) first = a;
            else a.Dispose();
        }
        var adapter = chosen ?? first ?? throw new InvalidOperationException("DXGI: nenhum adaptador de vídeo");
        if (chosen != null && first != null) first.Dispose();
        try
        {
            AdapterName = adapter.Description1.Description;
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                                    new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device device, out ID3D11DeviceContext ctx).CheckError();
            Device = device;
            _ctx = ctx;
        }
        finally { adapter.Dispose(); }

        // O pool de captura "free threaded" usa o dispositivo nas threads do Windows.Graphics.Capture.
        using (var mt = Device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);

        foreach (var (file, entry) in UpscaleHlsl.Kernels)
            _cs[entry] = Device.CreateComputeShader(Compile(file, entry));

        _linear = Device.CreateSamplerState(SamplerDescription.LinearClamp);
        _fsrCb = Cb<FsrCB>();
        _commonCb = Cb<CommonCB>();
        _fgCb = Cb<FrameGenCB>();
        _nisCb = Cb<NisConfig>();
        _coefScale = CoefTexture(NisHlsl.CoefScale);
        _coefUsm = CoefTexture(NisHlsl.CoefUsm);
        for (int i = 0; i < _timers.Length; i++)
        {
            _timers[i] = new Timer
            {
                Disjoint = Device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint)),
                Begin = Device.CreateQuery(new QueryDescription(QueryType.Timestamp)),
                End = Device.CreateQuery(new QueryDescription(QueryType.Timestamp)),
            };
        }
    }

    /// <summary>Compila um kernel (cs_5_0) ou devolve do cache. Lança com as mensagens do compilador.</summary>
    public static byte[] Compile(string file, string entry)
    {
        string key = file + ":" + entry;
        if (Bytecode.TryGetValue(key, out var code)) return code;
        var hr = Compiler.Compile(UpscaleHlsl.SourceOf(file), null!, null!, entry, file, "cs_5_0", ShaderFlags.OptimizationLevel3, out Blob blob, out Blob err);
        try
        {
            if (hr.Failure || blob == null)
                throw new InvalidOperationException($"{key}: {err?.AsString()?.Trim() ?? hr.ToString()}");
            code = blob.AsBytes();
            Bytecode[key] = code;
            return code;
        }
        finally { blob?.Dispose(); err?.Dispose(); }
    }

    // ------------------------------------------------------------------ saída

    public void CreateSwapChain(nint hwnd, int w, int h, bool wantTearing)
    {
        Tearing = false;
        if (wantTearing)
        {
            try
            {
                using var f5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>();
                Tearing = f5 != null && f5.PresentAllowTearing;
            }
            catch { Tearing = false; }
        }
        _swapFlags = SwapChainFlags.FrameLatencyWaitableObject | (Tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None);
        var desc = new SwapChainDescription1((uint)w, (uint)h, OutFormat, false, Usage.RenderTargetOutput, 2,
                                             Scaling.Stretch, SwapEffect.FlipDiscard, AlphaMode.Ignore, _swapFlags);
        _swap = _factory.CreateSwapChainForHwnd(Device, hwnd, desc);
        _factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
        using (var s2 = _swap.QueryInterface<IDXGISwapChain2>())
        {
            s2.MaximumFrameLatency = 1;
            Waitable = s2.FrameLatencyWaitableObject;
        }
        CreateOutputTextures(w, h);
    }

    public void ResizeOutput(int w, int h)
    {
        if (_swap == null || (w == OutW && h == OutH)) return;
        _ctx.ClearState();
        _ctx.Flush();
        _swap.ResizeBuffers(2, (uint)w, (uint)h, OutFormat, _swapFlags).CheckError();
        CreateOutputTextures(w, h);
    }

    private void CreateOutputTextures(int w, int h)
    {
        _outReal?.Dispose(); _outMid?.Dispose(); _scaleTmp?.Dispose();
        OutW = w; OutH = h;
        _outReal = MakeTex(w, h, OutFormat, uav: true);
        _outMid = MakeTex(w, h, OutFormat, uav: true);
        _scaleTmp = MakeTex(w, h, OutFormat, uav: true);
        ClearOutputs();
    }

    /// <summary>Pinta de preto as saídas inteiras (as barras em volta do retângulo da imagem).</summary>
    public void ClearOutputs()
    {
        var black = new System.Numerics.Vector4(0, 0, 0, 1);
        _ctx.ClearUnorderedAccessView(_outReal!.Uav!, black);
        _ctx.ClearUnorderedAccessView(_outMid!.Uav!, black);
        _ctx.ClearUnorderedAccessView(_scaleTmp!.Uav!, black);
    }

    /// <summary>Copia uma saída para o back buffer e apresenta. vsync = espera a próxima atualização do monitor.</summary>
    public void Present(Tex src, bool vsync)
    {
        using (var bb = _swap!.GetBuffer<ID3D11Texture2D>(0))
            _ctx.CopyResource(bb, src.T);
        var hr = _swap.Present(vsync ? 1u : 0u, !vsync && Tearing ? PresentFlags.AllowTearing : PresentFlags.None);
        if (hr.Failure) throw new COMException("Present", hr.Code);
    }

    // ------------------------------------------------------------------ fonte

    /// <summary>Tamanho novo da área capturada: recria as texturas da fonte e zera o histórico da interpolação.</summary>
    public void SetSource(int w, int h)
    {
        ReleaseSource();
        SrcW = w; SrcH = h;
        for (int i = 0; i < 2; i++) _frames[i] = MakeTex(w, h, Format.B8G8R8A8_UNorm, uav: false);
        _mid = MakeTex(w, h, OutFormat, uav: true);
        _levels = 0;
        int lw = w / 2, lh = h / 2;
        while (_levels < MaxPyramid && lw >= 32 && lh >= 32)
        {
            for (int f = 0; f < 2; f++) _luma[f][_levels] = MakeTex(lw, lh, Format.R32_Float, uav: true);
            _flow[_levels] = MakeTex(Math.Max(1, (lw + Block - 1) / Block), Math.Max(1, (lh + Block - 1) / Block), Format.R32G32B32A32_Float, uav: true);
            _levels++;
            lw /= 2; lh /= 2;
        }
        if (_levels > 0) _flowRefined = MakeTex(_flow[0]!.W, _flow[0]!.H, Format.R32G32B32A32_Float, uav: true);
        _cur = 0;
        _hasPrevious = false;
    }

    public void ResetHistory() { _hasPrevious = false; _pyramidValid[0] = _pyramidValid[1] = false; }

    /// <summary>
    /// Recebe um quadro capturado: copia o recorte (a área do cliente) para a textura da fonte e, se a geração de quadros
    /// estiver ligada, monta a pirâmide de luma dele.
    /// </summary>
    public void Ingest(ID3D11Texture2D captured, int left, int top, bool frameGen)
    {
        int next = 1 - _cur;
        _ctx.CopySubresourceRegion(_frames[next]!.T, 0, 0, 0, 0, captured, 0, new Box(left, top, 0, left + SrcW, top + SrcH, 1));
        _cur = next;
        if (frameGen && _levels > 0)
        {
            BuildPyramid(_cur);
            _hasPrevious = _pyramidValid[1 - _cur]; // o anterior também tem pirâmide: dá para interpolar
            _pyramidValid[_cur] = true;
        }
        else
        {
            _pyramidValid[_cur] = false;
            _hasPrevious = false;
        }
    }

    private readonly bool[] _pyramidValid = new bool[2];

    // ------------------------------------------------------------------ passes

    /// <summary>Escala o quadro real mais novo para <see cref="OutReal"/>.</summary>
    public void ScaleReal(UpscaleFilter filter, double sharpness, UpscaleRect dst) =>
        Scale(_frames[_cur]!.Srv!, filter, sharpness, dst, _outReal!);

    /// <summary>Gera o quadro do meio entre o anterior e o novo e escala para <see cref="OutMid"/>.</summary>
    public void InterpolateAndScale(UpscaleFilter filter, double sharpness, UpscaleRect dst)
    {
        int a = 1 - _cur, b = _cur;
        // Busca do nível mais grosso para o mais fino.
        for (int lvl = _levels - 1; lvl >= 0; lvl--)
        {
            var la = _luma[a][lvl]!;
            var flow = _flow[lvl]!;
            bool top = lvl == _levels - 1;
            var cb = new FrameGenCB
            {
                InW = la.W, InH = la.H, OutW = flow.W, OutH = flow.H,
                FlowW = top ? 1 : _flow[lvl + 1]!.W, FlowH = top ? 1 : _flow[lvl + 1]!.H,
                Radius = top ? 4 : 2, HasParent = top ? 0 : 1,
                InvLumW = 1f / la.W, InvLumH = 1f / la.H, Lambda = 0.004f, FlowToSrc = 2f,
                InvSrcW = 1f / SrcW, InvSrcH = 1f / SrcH,
            };
            Update(_fgCb, ref cb);
            Run("CSFlowSearch", _fgCb, flow.W, flow.H, 8, 8,
                srvs: new[] { (2, la.Srv), (3, _luma[b][lvl]!.Srv), (4, top ? null : _flow[lvl + 1]!.Srv) },
                uavs: new[] { (1, flow.Uav) });
        }
        {
            var l0 = _luma[a][0]!;
            var cb = new FrameGenCB
            {
                InW = l0.W, InH = l0.H, OutW = _flow[0]!.W, OutH = _flow[0]!.H, FlowW = _flow[0]!.W, FlowH = _flow[0]!.H,
                InvLumW = 1f / l0.W, InvLumH = 1f / l0.H, Lambda = 0.004f, FlowToSrc = 2f,
                InvSrcW = 1f / SrcW, InvSrcH = 1f / SrcH,
            };
            Update(_fgCb, ref cb);
            Run("CSFlowRefine", _fgCb, _flow[0]!.W, _flow[0]!.H, 8, 8,
                srvs: new[] { (2, l0.Srv), (3, _luma[b][0]!.Srv), (4, _flow[0]!.Srv) },
                uavs: new[] { (1, _flowRefined!.Uav) });

            var wcb = new FrameGenCB
            {
                InW = SrcW, InH = SrcH, OutW = SrcW, OutH = SrcH, FlowW = _flowRefined!.W, FlowH = _flowRefined!.H,
                FlowToSrc = SrcW / (float)l0.W, InvSrcW = 1f / SrcW, InvSrcH = 1f / SrcH,
            };
            Update(_fgCb, ref wcb);
            Run("CSWarp", _fgCb, SrcW, SrcH, 8, 8,
                srvs: new[] { (0, _frames[a]!.Srv), (1, _frames[b]!.Srv), (4, _flowRefined!.Srv) },
                uavs: new[] { (2, _mid!.Uav) });
        }
        Scale(_mid!.Srv!, filter, sharpness, dst, _outMid!);
    }

    private void BuildPyramid(int f)
    {
        var l0 = _luma[f][0]!;
        var cb = new FrameGenCB { InW = SrcW, InH = SrcH, OutW = l0.W, OutH = l0.H };
        Update(_fgCb, ref cb);
        Run("CSLumaFromColor", _fgCb, l0.W, l0.H, 8, 8, srvs: new[] { (1, _frames[f]!.Srv) }, uavs: new[] { (0, l0.Uav) });
        for (int lvl = 1; lvl < _levels; lvl++)
        {
            var src = _luma[f][lvl - 1]!;
            var dst = _luma[f][lvl]!;
            cb = new FrameGenCB { InW = src.W, InH = src.H, OutW = dst.W, OutH = dst.H };
            Update(_fgCb, ref cb);
            Run("CSLumaDown", _fgCb, dst.W, dst.H, 8, 8, srvs: new[] { (3, src.Srv) }, uavs: new[] { (0, dst.Uav) });
        }
    }

    private void Scale(ID3D11ShaderResourceView src, UpscaleFilter filter, double sharpness, UpscaleRect dst, Tex target)
    {
        NisFallback = false;
        float sharp = (float)Math.Clamp(sharpness, 0, 1);
        // Reduzir (janela maior que a saída) não é o caso de uso do FSR/NIS: fica no bilinear.
        if (dst.Width < SrcW || dst.Height < SrcH) filter = UpscaleFilter.Linear;

        if (filter == UpscaleFilter.Nis)
        {
            var nis = new NisConfig();
            if (NisConfig.Update(ref nis, sharp, (uint)SrcW, (uint)SrcH, (uint)SrcW, (uint)SrcH,
                                 (uint)dst.X, (uint)dst.Y, (uint)dst.Width, (uint)dst.Height, (uint)OutW, (uint)OutH))
            {
                Update(_nisCb, ref nis);
                int gx = (dst.Width + NisHlsl.BlockWidth - 1) / NisHlsl.BlockWidth;
                int gy = (dst.Height + NisHlsl.BlockHeight - 1) / NisHlsl.BlockHeight;
                Dispatch("CSNis", _nisCb, gx, gy, srvs: new (int, ID3D11ShaderResourceView?)[] { (0, src), (1, _coefScale.Srv), (2, _coefUsm.Srv) }, uavs: new[] { (0, target.Uav) });
                return;
            }
            NisFallback = true; // o NIS só vai de 1x a 2x: acima disso usa o FSR
            filter = UpscaleFilter.Fsr;
        }

        if (filter == UpscaleFilter.Fsr)
        {
            bool rcas = sharp > 0.001f;
            var cb = new FsrCB { DstX = dst.X, DstY = dst.Y, DstW = dst.Width, DstH = dst.Height };
            Span<uint> con = stackalloc uint[16];
            FsrConstants.Easu(SrcW, SrcH, dst.Width, dst.Height, con);
            for (int i = 0; i < 16; i++) cb.Con[i] = con[i];
            // Nitidez 1 = 0 stops (máxima do RCAS); 0,5 = 1 stop; perto de 0 = 2 stops; 0 = sem RCAS.
            cb.RcasX = FsrConstants.Rcas((1f - sharp) * 2f);
            Update(_fsrCb, ref cb);
            Run("CSEasu", _fsrCb, dst.Width, dst.Height, 8, 8, srvs: new (int, ID3D11ShaderResourceView?)[] { (0, src) }, uavs: new[] { (0, (rcas ? _scaleTmp! : target).Uav) });
            if (rcas)
                Run("CSRcas", _fsrCb, dst.Width, dst.Height, 8, 8, srvs: new[] { (0, _scaleTmp!.Srv) }, uavs: new[] { (0, target.Uav) });
            return;
        }

        var ccb = new CommonCB { DstX = dst.X, DstY = dst.Y, DstW = dst.Width, DstH = dst.Height };
        Update(_commonCb, ref ccb);
        Run("CSLinear", _commonCb, dst.Width, dst.Height, 8, 8, srvs: new (int, ID3D11ShaderResourceView?)[] { (0, src) }, uavs: new[] { (0, target.Uav) });
    }

    /// <summary>Escreve as medições no canto de cima à esquerda do retângulo da imagem. Só usa os caracteres de <see cref="Glyphs"/>.</summary>
    public void DrawText(Tex target, UpscaleRect dst, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int scale = Math.Clamp(OutH / 540, 2, 4);
        int count = Math.Min(Math.Min(text.Length, 48), Math.Max(0, (OutW - dst.X - 8) / (6 * scale) - 1));
        if (count <= 0 || dst.Y + 8 + 9 * scale > OutH) return;
        var cb = new CommonCB { TextX = dst.X + 8, TextY = dst.Y + 8, TextScale = scale, TextCount = count };
        for (int i = 0; i < count; i++)
        {
            int g = Glyphs.IndexOf(char.ToUpperInvariant(text[i]));
            cb.Codes[i] = (uint)(g < 0 ? Glyphs.IndexOf(' ') : g);
        }
        Update(_commonCb, ref cb);
        Run("CSText", _commonCb, (count * 6 + 1) * scale, 9 * scale, 8, 8, srvs: Array.Empty<(int, ID3D11ShaderResourceView?)>(), uavs: new[] { (0, target.Uav) });
    }

    /// <summary>Caracteres da fonte do shader de texto, na ordem da tabela Font.</summary>
    public const string Glyphs = "0123456789.> FPSGUMLATX";

    // ------------------------------------------------------------------ tempo de GPU

    public void BeginTiming()
    {
        _current = null;
        foreach (var t in _timers)
        {
            if (t.Pending) continue;
            _ctx.Begin(t.Disjoint);
            _ctx.End(t.Begin);
            _current = t;
            break;
        }
    }

    public void EndTiming()
    {
        if (_current == null) return;
        _ctx.End(_current.End);
        _ctx.End(_current.Disjoint);
        _current.Pending = true;
        _current = null;
    }

    /// <summary>Soma em <paramref name="ms"/> os tempos de GPU que já ficaram prontos (sem esperar).</summary>
    public int CollectTimings(ref double ms)
    {
        int n = 0;
        foreach (var t in _timers)
        {
            if (!t.Pending) continue;
            TimestampDisjoint dj;
            if (_ctx.GetData(t.Disjoint, (nint)(&dj), (uint)sizeof(TimestampDisjoint), AsyncGetDataFlags.DoNotFlush).Code != 0) continue;
            ulong b = 0, e = 0;
            bool okB = _ctx.GetData(t.Begin, (nint)(&b), sizeof(ulong), AsyncGetDataFlags.DoNotFlush).Code == 0;
            bool okE = _ctx.GetData(t.End, (nint)(&e), sizeof(ulong), AsyncGetDataFlags.DoNotFlush).Code == 0;
            if (!okB || !okE) continue;
            t.Pending = false;
            if (dj.Disjoint != 0 || dj.Frequency == 0 || e < b) continue;
            ms += (e - b) * 1000.0 / dj.Frequency;
            n++;
        }
        return n;
    }

    // ------------------------------------------------------------------ utilitários

    private void Run(string kernel, ID3D11Buffer cb, int w, int h, int gx, int gy,
                     (int Slot, ID3D11ShaderResourceView? View)[] srvs, (int Slot, ID3D11UnorderedAccessView? View)[] uavs) =>
        Dispatch(kernel, cb, (w + gx - 1) / gx, (h + gy - 1) / gy, srvs, uavs);

    private void Dispatch(string kernel, ID3D11Buffer cb, int groupsX, int groupsY,
                          (int Slot, ID3D11ShaderResourceView? View)[] srvs, (int Slot, ID3D11UnorderedAccessView? View)[] uavs)
    {
        if (groupsX <= 0 || groupsY <= 0) return;
        _ctx.CSSetShader(_cs[kernel]);
        _ctx.CSSetConstantBuffer(0, cb);
        _ctx.CSSetSampler(0, _linear);
        foreach (var (slot, view) in srvs) _ctx.CSSetShaderResource((uint)slot, view!);
        foreach (var (slot, view) in uavs) _ctx.CSSetUnorderedAccessView((uint)slot, view!, uint.MaxValue);
        _ctx.Dispatch((uint)groupsX, (uint)groupsY, 1);
        // Solta tudo para a próxima passada poder ler o que esta escreveu.
        _ctx.CSSetShaderResources(0, (uint)NoSrvs.Length, NoSrvs);
        _ctx.CSSetUnorderedAccessViews(0, (uint)NoUavs.Length, NoUavs);
    }

    private static readonly ID3D11ShaderResourceView[] NoSrvs = new ID3D11ShaderResourceView[5];
    private static readonly ID3D11UnorderedAccessView[] NoUavs = new ID3D11UnorderedAccessView[3];

    private void Update<T>(ID3D11Buffer cb, ref T data) where T : unmanaged => _ctx.UpdateSubresource(in data, cb);

    private ID3D11Buffer Cb<T>() where T : unmanaged =>
        Device.CreateBuffer(new BufferDescription((uint)((sizeof(T) + 15) & ~15), BindFlags.ConstantBuffer, ResourceUsage.Default));

    private Tex MakeTex(int w, int h, Format format, bool uav)
    {
        var desc = new Texture2DDescription(format, (uint)w, (uint)h, 1, 1,
            BindFlags.ShaderResource | (uav ? BindFlags.UnorderedAccess : BindFlags.None));
        var t = new Tex { W = w, H = h, T = Device.CreateTexture2D(in desc) };
        t.Srv = Device.CreateShaderResourceView(t.T);
        if (uav) t.Uav = Device.CreateUnorderedAccessView(t.T);
        return t;
    }

    private Tex CoefTexture(float[] coef)
    {
        // 64 fases × 8 coeficientes = 64 linhas de 2 texels RGBA32F (como no exemplo do SDK).
        var desc = new Texture2DDescription(Format.R32G32B32A32_Float, 2, 64, 1, 1, BindFlags.ShaderResource, ResourceUsage.Immutable);
        fixed (float* p = coef)
        {
            var init = new SubresourceData((nint)p, 2 * 16);
            var t = new Tex { W = 2, H = 64, T = Device.CreateTexture2D(in desc, init) };
            t.Srv = Device.CreateShaderResourceView(t.T);
            return t;
        }
    }

    private void ReleaseSource()
    {
        for (int i = 0; i < 2; i++) { _frames[i]?.Dispose(); _frames[i] = null; }
        for (int f = 0; f < 2; f++)
            for (int l = 0; l < MaxPyramid; l++) { _luma[f][l]?.Dispose(); _luma[f][l] = null; }
        for (int l = 0; l < MaxPyramid; l++) { _flow[l]?.Dispose(); _flow[l] = null; }
        _flowRefined?.Dispose(); _flowRefined = null;
        _mid?.Dispose(); _mid = null;
        _levels = 0;
        _pyramidValid[0] = _pyramidValid[1] = false;
        _hasPrevious = false;
        SrcW = SrcH = 0;
    }

    public void Dispose()
    {
        try { _ctx.ClearState(); _ctx.Flush(); } catch { }
        ReleaseSource();
        _outReal?.Dispose(); _outMid?.Dispose(); _scaleTmp?.Dispose();
        if (Waitable != 0) { Native.CloseHandle(Waitable); Waitable = 0; }
        _swap?.Dispose();
        foreach (var t in _timers) { t?.Disjoint?.Dispose(); t?.Begin?.Dispose(); t?.End?.Dispose(); }
        _coefScale.Dispose(); _coefUsm.Dispose();
        _fsrCb.Dispose(); _commonCb.Dispose(); _fgCb.Dispose(); _nisCb.Dispose();
        _linear.Dispose();
        foreach (var cs in _cs.Values) cs.Dispose();
        _ctx.Dispose();
        Device.Dispose();
        _factory.Dispose();
    }
}
