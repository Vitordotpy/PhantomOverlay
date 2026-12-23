using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>
/// Captura de uma janela pelo Windows.Graphics.Capture, por interop COM/WinRT manual (IGraphicsCaptureItemInterop +
/// CreateDirect3D11DeviceFromDXGIDevice e vtables), para não exigir CsWinRT nem um TargetFramework só de Windows no Core.
/// Os IIDs e a ordem dos métodos foram conferidos no Windows.Graphics.winmd/Windows.Foundation.winmd do Windows 10/11
/// e nos .idl de interop. O pool é "free threaded": os quadros são puxados por <see cref="TryGetLatest"/> na thread do motor
/// (sem evento FrameArrived, então sem delegate WinRT para implementar).
/// </summary>
internal sealed unsafe class WgcCapture : IDisposable
{
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IID_IDirect3D11CaptureFramePoolStatics2 = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");
    private static readonly Guid IID_IGraphicsCaptureSession2 = new("2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
    private static readonly Guid IID_IGraphicsCaptureSession3 = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");
    private static readonly Guid IID_IGraphicsCaptureSessionStatics = new("2224a540-5974-49aa-b232-0882536f4cb5");
    private static readonly Guid IID_IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // Slots das vtables: IUnknown 0-2, IInspectable 3-5, métodos da interface a partir do 6.
    private const int ItemInterop_CreateForWindow = 3, ItemInterop_CreateForMonitor = 4;
    private const int Item_get_Size = 7;
    private const int PoolStatics2_CreateFreeThreaded = 6;
    private const int Pool_Recreate = 6, Pool_TryGetNextFrame = 7, Pool_CreateCaptureSession = 10;
    private const int Frame_get_Surface = 6, Frame_get_SystemRelativeTime = 7, Frame_get_ContentSize = 8;
    private const int Session_StartCapture = 6;
    private const int Session2_put_IsCursorCaptureEnabled = 7;
    private const int Session3_put_IsBorderRequired = 7;
    private const int SessionStatics_IsSupported = 6;
    private const int Closable_Close = 6;
    private const int DxgiAccess_GetInterface = 3;

    /// <summary>DirectXPixelFormat.B8G8R8A8UIntNormalized.</summary>
    private const int PixelFormatBgra8 = 87;
    private const int PoolBuffers = 2;

    private nint _device, _item, _pool, _session;
    private SizeInt32 _poolSize;

    /// <summary>A borda amarela de captura foi desligada (IGraphicsCaptureSession3, Windows 10 2104+/11).</summary>
    public bool BorderDisabled { get; }

    /// <summary>Um quadro capturado. Dispose devolve o buffer ao pool (depois de copiar a textura).</summary>
    public sealed class Frame : IDisposable
    {
        private nint _frame;
        public ID3D11Texture2D Texture { get; }
        public SizeInt32 ContentSize { get; }
        /// <summary>Momento do quadro em unidades de 100 ns na mesma base do QueryPerformanceCounter.</summary>
        public long SystemRelativeTime { get; }

        internal Frame(nint frame, ID3D11Texture2D tex, SizeInt32 size, long time)
        {
            _frame = frame;
            Texture = tex;
            ContentSize = size;
            SystemRelativeTime = time;
        }

        public void Dispose()
        {
            Texture.Dispose();
            CloseAndRelease(ref _frame);
        }
    }

    /// <summary>GraphicsCaptureSession.IsSupported(). Chamar numa thread com o WinRT iniciado.</summary>
    public static bool ApiSupported()
    {
        nint statics = Factory("Windows.Graphics.Capture.GraphicsCaptureSession", IID_IGraphicsCaptureSessionStatics);
        try
        {
            Com.Check(Com.GetByte(statics, SessionStatics_IsSupported, out byte ok), "GraphicsCaptureSession.IsSupported");
            return ok != 0;
        }
        finally { Com.Release(ref statics); }
    }

    public WgcCapture(ID3D11Device device, nint hwnd, bool captureCursor) : this(device, hwnd, captureCursor, monitor: false) { }

    /// <summary><paramref name="monitor"/> = <paramref name="handle"/> é um HMONITOR (tela inteira, usado pelo compartilhamento de tela).</summary>
    public WgcCapture(ID3D11Device device, nint handle, bool captureCursor, bool monitor)
    {
        nint hwnd = handle;
        try
        {
            using (var dxgi = device.QueryInterface<IDXGIDevice>())
                Com.Check(Native.CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out _device), "CreateDirect3D11DeviceFromDXGIDevice");

            nint interop = Factory("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop);
            try { Com.Check(Com.CallPtrGuidOut(interop, monitor ? ItemInterop_CreateForMonitor : ItemInterop_CreateForWindow, hwnd, IID_IGraphicsCaptureItem, out _item), monitor ? "CreateForMonitor" : "CreateForWindow"); }
            finally { Com.Release(ref interop); }

            Com.Check(Com.GetSize(_item, Item_get_Size, out _poolSize), "GraphicsCaptureItem.Size");
            _poolSize = new SizeInt32(Math.Max(1, _poolSize.Width), Math.Max(1, _poolSize.Height));

            nint statics = Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IID_IDirect3D11CaptureFramePoolStatics2);
            try
            {
                Com.Check(Com.CreatePool(statics, PoolStatics2_CreateFreeThreaded, _device, PixelFormatBgra8, PoolBuffers, _poolSize, out _pool),
                          "Direct3D11CaptureFramePool.CreateFreeThreaded");
            }
            finally { Com.Release(ref statics); }

            nint session = 0;
            int hr = CallPtrOut(_pool, Pool_CreateCaptureSession, _item, out session);
            Com.Check(hr, "CreateCaptureSession");
            _session = session;

            // Cursor (Windows 10 2004+): desligado por padrão, o cursor de verdade já aparece por cima da janela de saída.
            if (Com.QueryInterface(_session, IID_IGraphicsCaptureSession2, out nint s2) >= 0 && s2 != 0)
            {
                Com.CallByte(s2, Session2_put_IsCursorCaptureEnabled, captureCursor ? (byte)1 : (byte)0);
                Com.Release(ref s2);
            }
            // Borda amarela: só dá para tirar onde existe IGraphicsCaptureSession3; nos outros ela fica (limite do Windows).
            if (Com.QueryInterface(_session, IID_IGraphicsCaptureSession3, out nint s3) >= 0 && s3 != 0)
            {
                BorderDisabled = Com.CallByte(s3, Session3_put_IsBorderRequired, 0) >= 0;
                Com.Release(ref s3);
            }

            Com.Check(Com.Call(_session, Session_StartCapture), "StartCapture");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>O quadro mais novo que chegou desde a última chamada (os mais velhos são descartados), ou null.</summary>
    public Frame? TryGetLatest(out int dropped)
    {
        dropped = 0;
        nint latest = 0;
        try
        {
            for (int guard = 0; guard < 16; guard++)
            {
                Com.Check(Com.CallOut(_pool, Pool_TryGetNextFrame, out nint f), "TryGetNextFrame");
                if (f == 0) break;
                if (latest != 0) { CloseAndRelease(ref latest); dropped++; }
                latest = f;
            }
            if (latest == 0) return null;

            Com.Check(Com.GetSize(latest, Frame_get_ContentSize, out var size), "ContentSize");
            Com.Check(Com.GetInt64(latest, Frame_get_SystemRelativeTime, out long time), "SystemRelativeTime");
            Com.Check(Com.CallOut(latest, Frame_get_Surface, out nint surface), "Surface");
            nint texPtr;
            try
            {
                Com.Check(Com.QueryInterface(surface, IID_IDirect3DDxgiInterfaceAccess, out nint access), "IDirect3DDxgiInterfaceAccess");
                try { Com.Check(Com.CallGuidOut(access, DxgiAccess_GetInterface, IID_ID3D11Texture2D, out texPtr), "GetInterface"); }
                finally { Com.Release(ref access); }
            }
            finally { Com.Release(ref surface); }

            var frame = new Frame(latest, new ID3D11Texture2D(texPtr), size, time);
            latest = 0;
            return frame;
        }
        finally
        {
            if (latest != 0) CloseAndRelease(ref latest);
        }
    }

    /// <summary>Quando a janela muda de tamanho o pool tem que ser recriado com o tamanho novo (depois de soltar o quadro).</summary>
    public void EnsurePoolSize(SizeInt32 contentSize)
    {
        if (contentSize.Width <= 0 || contentSize.Height <= 0) return;
        if (contentSize.Width == _poolSize.Width && contentSize.Height == _poolSize.Height) return;
        Com.Check(Com.RecreatePool(_pool, Pool_Recreate, _device, PixelFormatBgra8, PoolBuffers, contentSize), "Recreate");
        _poolSize = contentSize;
    }

    public void Dispose()
    {
        CloseAndRelease(ref _session);
        CloseAndRelease(ref _pool);
        Com.Release(ref _item);
        CloseAndRelease(ref _device);
    }

    private static void CloseAndRelease(ref nint p)
    {
        if (p == 0) return;
        try
        {
            if (Com.QueryInterface(p, IID_IClosable, out nint c) >= 0 && c != 0)
            {
                Com.Call(c, Closable_Close);
                Com.Release(ref c);
            }
        }
        catch { }
        Com.Release(ref p);
    }

    private static int CallPtrOut(nint p, int slot, nint arg, out nint result)
    {
        nint r;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(void***)p)[slot])(p, arg, &r);
        result = hr >= 0 ? r : 0;
        return hr;
    }

    private static nint Factory(string className, in Guid iid)
    {
        Com.Check(Native.WindowsCreateString(className, className.Length, out nint hs), "WindowsCreateString");
        try
        {
            Com.Check(Native.RoGetActivationFactory(hs, iid, out nint factory), "RoGetActivationFactory " + className);
            return factory;
        }
        finally { Native.WindowsDeleteString(hs); }
    }
}
