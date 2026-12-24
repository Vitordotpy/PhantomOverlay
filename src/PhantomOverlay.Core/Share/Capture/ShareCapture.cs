using PhantomOverlay.Share.Codec;

namespace PhantomOverlay.Share.Capture;

/// <summary>
/// Fonte de imagem do compartilhamento: tela inteira, uma janela ou o padrão de teste. Criada, usada e liberada na thread
/// de envio (as conexões X e os dispositivos Direct3D são dela). O quadro devolvido vale até a próxima chamada.
/// </summary>
internal interface IShareCapture : IDisposable
{
    /// <summary>Pega o quadro mais novo. false = nada para mostrar agora (janela minimizada); lança
    /// <see cref="ShareCaptureGone"/> se a janela fechou.</summary>
    bool Grab(out BgraFrame frame);
}

/// <summary>A janela compartilhada não existe mais (mensagem traduzida).</summary>
internal sealed class ShareCaptureGone(string message) : Exception(message);

/// <summary>Monitores que dá para compartilhar, na ordem que <see cref="ShareSource.Monitor"/> usa.</summary>
public static class ShareMonitors
{
    public readonly record struct Info(int Index, int X, int Y, int Width, int Height);

    public static List<Info> List()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return X11ShmCapture.Monitors().Select((m, i) => new Info(i, m.X, m.Y, m.Width, m.Height)).ToList();
            if (OperatingSystem.IsWindows())
                return WindowsMonitors.List().Select((m, i) => new Info(i, m.X, m.Y, m.Width, m.Height)).ToList();
        }
        catch { }
        return new List<Info>();
    }
}

internal static class ShareCaptures
{
    public static IShareCapture Open(ShareSource source)
    {
        if (source.Kind == ShareSourceKind.TestPattern) return new TestPatternCapture();
        if (OperatingSystem.IsLinux()) return new X11ShmCapture(source);
        if (OperatingSystem.IsWindows()) return new WgcShareCapture(source);
        throw new PlatformNotSupportedException(L.T("Compartilhar tela não funciona neste sistema."));
    }

    /// <summary>Microssegundos do relógio de parede (o mesmo nos dois apps quando estão no mesmo PC).</summary>
    public static long NowUs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;
}

/// <summary>
/// Padrão de teste animado (barras que andam, um quadrado que quica e gradiente) com o carimbo de tempo da captura no
/// topo, em <see cref="ShareStamp"/>: quem assiste lê o carimbo no quadro decodificado e mede o atraso de ponta a ponta.
/// Para testes e para conferir a conexão sem expor a tela de verdade.
/// </summary>
internal sealed unsafe class TestPatternCapture : IShareCapture
{
    private const int W = 1920, H = 1080;
    private readonly AlignedBuffer _buf = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public bool Grab(out BgraFrame frame)
    {
        double t = _clock.Elapsed.TotalSeconds;
        long now = ShareCaptures.NowUs();
        byte* p = _buf.Ptr != null ? _buf.Ptr : _buf.Ensure(W * H * 4);
        {
            Draw(p, W * 4, W, H, t);
            ShareStamp.Write(p, W * 4, W, H, now);
            frame = new BgraFrame(p, W * 4, W, H, now);
        }
        return true;
    }

    private uint[]? _bars;
    private static readonly bool Noise = Environment.GetEnvironmentVariable("PHANTOM_SHARE_NOISE") == "1";
    private ulong _rng = 0x9E3779B97F4A7C15;

    /// <summary>Barras coloridas andando (3/4 de cima), gradiente cinza embaixo e um quadrado branco quicando.</summary>
    private void Draw(byte* p, int stride, int w, int h, double t)
    {
        if (_bars == null)
        {
            uint[] colors = { 0xFFC0C0C0, 0xFFC0C000, 0xFF00C0C0, 0xFF00C000, 0xFFC000C0, 0xFFC00000, 0xFF0000C0, 0xFF101010 };
            _bars = new uint[w * 2];
            for (int x = 0; x < _bars.Length; x++) _bars[x] = colors[(x / 120) % colors.Length];
        }
        int shift = (int)(t * 240) % w;
        int split = h * 3 / 4;
        fixed (uint* bars = _bars)
            for (int y = 0; y < h; y++)
            {
                uint* row = (uint*)(p + (long)y * stride);
                if (y < split) Buffer.MemoryCopy(bars + shift, row, w * 4L, w * 4L);
                else
                {
                    uint g = (uint)(y * 255 / h);
                    new Span<uint>(row, w).Fill(0xFF000000 | (g << 16) | (g << 8) | g);
                }
            }
        // Teste da qualidade automática: PHANTOM_SHARE_NOISE=1 troca o gradiente por ruído (difícil de comprimir, enche a
        // taxa que o codificador tiver; sem ele o padrão usa menos de 1 Mbit/s e a taxa alvo não aparece no medido).
        if (Noise)
            for (int y = split; y < h; y++)
            {
                uint* row = (uint*)(p + (long)y * stride);
                for (int x = 0; x < w; x++)
                {
                    _rng ^= _rng << 13; _rng ^= _rng >> 7; _rng ^= _rng << 17;
                    row[x] = 0xFF000000 | (uint)(_rng & 0xFFFFFF);
                }
            }
        int bx = (int)(Math.Abs((t * 0.37 % 2) - 1) * (w - 200)), by = (int)(Math.Abs((t * 0.53 % 2) - 1) * (h - 200));
        for (int y = by; y < by + 200; y++) new Span<uint>((uint*)(p + (long)y * stride) + bx, 200).Fill(0xFFFFFFFF);
    }

    public void Dispose() => _buf.Dispose();
}

/// <summary>
/// Carimbo de tempo desenhado no quadro (para medir o atraso de ponta a ponta nos testes): 64 blocos pretos/brancos numa
/// faixa no topo, cada um com largura w/128 (sobrevive à escala e à compressão). 48 bits do tempo em unidades de 100 µs +
/// 16 bits de conferência. Leitura pelo centro de cada bloco.
/// </summary>
public static unsafe class ShareStamp
{
    private const int Bits = 64;

    private static ulong Pack(long unixUs)
    {
        ulong v = (ulong)(unixUs / 100) & 0xFFFF_FFFF_FFFFUL;
        ulong check = (v ^ (v >> 16) ^ (v >> 32) ^ 0xA5C3) & 0xFFFF;
        return (v << 16) | check;
    }

    public static void Write(byte* p, int stride, int w, int h, long unixUs)
    {
        ulong code = Pack(unixUs);
        int bs = Math.Max(4, w / 128);
        int y0 = bs / 2, x0 = bs / 2;
        for (int i = 0; i < Bits; i++)
        {
            bool one = ((code >> (Bits - 1 - i)) & 1) != 0;
            uint c = one ? 0xFFFFFFFF : 0xFF000000;
            for (int y = y0 - bs / 2; y < y0 + bs + bs / 2 && y < h; y++)
            {
                uint* row = (uint*)(p + (long)y * stride);
                for (int x = x0 + i * bs; x < x0 + (i + 1) * bs && x < w; x++) row[x] = c;
            }
        }
    }

    /// <summary>Lê o carimbo de um quadro BGRA; null se não houver um válido.</summary>
    public static long? Read(byte* p, int stride, int w, int h)
    {
        int bs = Math.Max(4, w / 128);
        int y = bs / 2 + bs / 2, x0 = bs / 2;
        if (y >= h || x0 + Bits * bs > w) return null;
        ulong code = 0;
        byte* row = p + (long)y * stride;
        for (int i = 0; i < Bits; i++)
        {
            int x = x0 + i * bs + bs / 2;
            byte* px = row + x * 4;
            int lum = (px[0] + px[1] * 2 + px[2]) / 4;
            code = (code << 1) | (lum > 128 ? 1UL : 0UL);
        }
        ulong v = code >> 16;
        if ((code & 0xFFFF) != ((v ^ (v >> 16) ^ (v >> 32) ^ 0xA5C3) & 0xFFFF) || v == 0) return null;
        return (long)v * 100;
    }
}
