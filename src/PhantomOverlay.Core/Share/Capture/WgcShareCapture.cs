using System.Runtime.InteropServices;
using PhantomOverlay.Share.Codec;
using PhantomOverlay.Upscale.WinGpu;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PhantomOverlay.Share.Capture;

/// <summary>
/// Captura do Windows para o compartilhamento: Windows.Graphics.Capture (a mesma <see cref="WgcCapture"/> do upscaling,
/// agora também para um monitor inteiro), copiada para uma textura de leitura e mapeada na CPU para o codificador.
/// O cursor vai junto. A thread que cria precisa ter o WinRT iniciado (RoInitialize), como no motor de upscaling.
/// NUNCA EXECUTADO num Windows de verdade (escrito e compilado no Linux).
/// </summary>
internal sealed unsafe class WgcShareCapture : IShareCapture
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly WgcCapture _cap;
    private ID3D11Texture2D? _staging;
    private int _w, _h;
    private bool _mapped, _have;

    public WgcShareCapture(ShareSource src)
    {
        nint handle;
        bool monitor = src.Kind == ShareSourceKind.Screen;
        if (monitor)
        {
            var mons = WindowsMonitors.List();
            if (mons.Count == 0) throw new InvalidOperationException(L.T("Nenhum monitor encontrado."));
            handle = mons[Math.Clamp(src.Monitor, 0, mons.Count - 1)].Handle;
        }
        else
        {
            handle = src.Window;
            if (!Native.IsWindow(handle)) throw new ShareCaptureGone(L.T("A janela escolhida não existe mais."));
        }
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out _device, out _ctx).CheckError();
        using (var mt = _device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        try { _cap = new WgcCapture(_device, handle, captureCursor: true, monitor); }
        catch
        {
            _ctx.Dispose();
            _device.Dispose();
            throw;
        }
        _src = src;
    }

    private readonly ShareSource _src;

    public bool Grab(out BgraFrame frame)
    {
        frame = default;
        Unmap();
        if (_src.Kind == ShareSourceKind.Window && !Native.IsWindow(_src.Window))
            throw new ShareCaptureGone(L.T("A janela compartilhada foi fechada."));
        long t = ShareCaptures.NowUs();
        SizeInt32 resize = default;
        using (var f = _cap.TryGetLatest(out _))
        {
            if (f != null)
            {
                int w = Math.Max(1, f.ContentSize.Width), h = Math.Max(1, f.ContentSize.Height);
                var desc = f.Texture.Description;
                w = Math.Min(w, (int)desc.Width);
                h = Math.Min(h, (int)desc.Height);
                if (_staging == null || w != _w || h != _h)
                {
                    _staging?.Dispose();
                    _staging = _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, 1, 1,
                        BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
                    _w = w; _h = h;
                }
                _ctx.CopySubresourceRegion(_staging, 0, 0, 0, 0, f.Texture, 0, new Box(0, 0, 0, w, h, 1));
                _have = true;
                if (f.ContentSize.Width != (int)desc.Width || f.ContentSize.Height != (int)desc.Height)
                    resize = new SizeInt32(f.ContentSize.Width, f.ContentSize.Height);
            }
        }
        if (resize.Width > 0) _cap.EnsurePoolSize(resize);
        if (!_have || _staging == null) return false;
        // Sem quadro novo (imagem parada), manda de novo o último: a textura de leitura ainda tem ele.
        var map = _ctx.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        _mapped = true;
        frame = new BgraFrame((byte*)map.DataPointer, (int)map.RowPitch, _w, _h, t);
        return true;
    }

    private void Unmap()
    {
        if (_mapped && _staging != null) _ctx.Unmap(_staging, 0);
        _mapped = false;
    }

    public void Dispose()
    {
        try { Unmap(); } catch { }
        _staging?.Dispose();
        _cap.Dispose();
        _ctx.Dispose();
        _device.Dispose();
    }
}

/// <summary>Monitores do Windows na ordem do EnumDisplayMonitors.</summary>
internal static unsafe class WindowsMonitors
{
    public readonly record struct Monitor(nint Handle, int X, int Y, int Width, int Height);

    [ThreadStatic] private static List<Monitor>? _acc;

    [UnmanagedCallersOnly]
    private static int Proc(nint hmon, nint hdc, Native.RECT* r, nint data)
    {
        _acc?.Add(new Monitor(hmon, r->Left, r->Top, r->Width, r->Height));
        return 1;
    }

    public static List<Monitor> List()
    {
        _acc = new List<Monitor>();
        try
        {
            Native.EnumDisplayMonitors(0, 0, &Proc, 0);
            return _acc;
        }
        catch { return new List<Monitor>(); }
        finally { _acc = null; }
    }
}
