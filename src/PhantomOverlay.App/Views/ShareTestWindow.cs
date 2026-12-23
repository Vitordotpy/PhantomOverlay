using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PhantomOverlay.Share;
using PhantomOverlay.Share.Capture;

namespace PhantomOverlay.Views;

/// <summary>
/// Só para testes (--share-test-window): janela 1280×720 com um quadrado andando e o carimbo de tempo
/// (<see cref="ShareStamp"/>) redesenhado a cada quadro da tela. Compartilhada pela captura de verdade (tela ou janela),
/// quem assiste lê o carimbo e mede o atraso de ponta a ponta: do desenho até o quadro decodificado.
/// </summary>
public sealed class ShareTestWindow : Window
{
    private readonly int W = 1280, H = 720;
    private readonly WriteableBitmap _bmp;
    private readonly Image _image;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Tamanho em PHANTOM_SHARE_TEST_SIZE=LxA (padrão 1280x720); do tamanho da tela para testar a tela inteira.</summary>
    public ShareTestWindow()
    {
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_TEST_SIZE")?.Split('x') is [var ws, var hs] && int.TryParse(ws, out int w) && int.TryParse(hs, out int h))
            (W, H) = (w, h);
        _bmp = new WriteableBitmap(new PixelSize(W, H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        Title = "PhantomOverlay share test";
        Topmost = true;
        WindowDecorations = WindowDecorations.None;
        Width = W; Height = H;
        CanResize = false;
        Position = new PixelPoint(0, 0);
        _image = new Image { Source = _bmp, Stretch = Stretch.None };
        Content = _image;
        Opened += (_, _) => RequestAnimationFrame(OnFrame);
    }

    private unsafe void OnFrame(TimeSpan _)
    {
        double t = _clock.Elapsed.TotalSeconds;
        using (var fb = _bmp.Lock())
        {
            byte* p = (byte*)fb.Address;
            int stride = fb.RowBytes;
            int bx = (int)(Math.Abs(t * 0.45 % 2 - 1) * (W - 160)), by = 120 + (int)(Math.Abs(t * 0.7 % 2 - 1) * (H - 300));
            for (int y = 0; y < H; y++)
            {
                uint* row = (uint*)(p + (long)y * stride);
                uint g = (uint)(40 + y * 120 / H);
                new Span<uint>(row, W).Fill(0xFF000000 | (g << 8) | (g / 2));
                if (y >= by && y < by + 160) new Span<uint>(row + bx, 160).Fill(0xFFFFFFFF);
            }
            ShareStamp.Write(p, stride, W, H, Share.Capture.ShareCaptures.NowUs());
        }
        _image.InvalidateVisual();
        RequestAnimationFrame(OnFrame);
    }
}
