using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PhantomOverlay.Share;

namespace PhantomOverlay.Views;

/// <summary>
/// Janela de quem assiste: o vídeo da sala (mantendo a proporção, fundo preto), tela cheia com F11 ou clique duplo (Esc
/// sai) e as estatísticas no canto (tecla S ou o botão). Os quadros chegam da thread do decodificador num de três buffers
/// em rodízio (o mais novo vence) e a interface copia o último para um de dois WriteableBitmap.
/// </summary>
public sealed class ShareViewerWindow : Window
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _stats = new() { Foreground = Brushes.White, FontSize = 12, FontFamily = new FontFamily("monospace") };
    private readonly Border _statsBox;
    private readonly TextBlock _status = new()
    {
        Foreground = new SolidColorBrush(Color.Parse("#D0D0D0")), FontSize = 15, TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
        MaxWidth = 520,
    };
    private readonly string _host, _key, _name;
    private readonly int _port;
    private readonly object _fl = new();
    private readonly FrameBuf?[] _bufs = new FrameBuf?[3];
    private readonly WriteableBitmap?[] _bmps = new WriteableBitmap?[2];
    private int _write, _ready = -1, _reading = -1, _flip;
    private bool _posted;
    private DateTime _firstFrame;

    public ShareClient? Client { get; private set; }
    /// <summary>Mensagem no meio da janela (conectando, erro, sala fechada); vazia quando o vídeo está na tela.</summary>
    public string StatusText => _status.IsVisible ? _status.Text ?? "" : "";

    public ShareViewerWindow(string host, int port, string key, string viewerName)
    {
        _host = host; _port = port; _key = key; _name = viewerName;
        Title = L.F("PhantomOverlay - assistindo {0}", $"{host}:{port}");
        Width = 1280; Height = 760;
        MinWidth = 320; MinHeight = 200;
        Background = Brushes.Black;
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/app.ico"))); } catch { }
        RenderOptions.SetBitmapInterpolationMode(_image, Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality);

        _statsBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B0000000")), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 8),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10),
            Child = _stats, IsHitTestVisible = false,
        };
        var fsBtn = new Button { Content = L.T("TELA CHEIA (F11)"), Padding = new Thickness(10, 5), FontSize = 11 };
        fsBtn.Click += (_, _) => ToggleFullScreen();
        var statsBtn = new Button { Content = L.T("ESTATÍSTICAS (S)"), Padding = new Thickness(10, 5), FontSize = 11 };
        statsBtn.Click += (_, _) => _statsBox.IsVisible = !_statsBox.IsVisible;
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10), Opacity = 0.75, Children = { statsBtn, fsBtn },
        };
        var root = new Grid { Background = Brushes.Black, Children = { _image, _status, _statsBox, bar } };
        root.DoubleTapped += (_, _) => ToggleFullScreen();
        Content = root;
        _status.Text = L.F("Conectando em {0}...", $"{host}:{port}");
        KeyDown += OnKey;
        Opened += async (_, _) => await ConnectAsync();
        Closed += (_, _) => Client?.Dispose();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Alt))) ToggleFullScreen();
        else if (e.Key == Key.Escape && WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
        else if (e.Key == Key.S) _statsBox.IsVisible = !_statsBox.IsVisible;
    }

    private void ToggleFullScreen() =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;

    private async Task ConnectAsync()
    {
        var c = new ShareClient();
        Client = c;
        c.Frame += OnFrame;
        c.Changed += () => Dispatcher.UIThread.Post(UpdateStats);
        c.Closed += reason => Dispatcher.UIThread.Post(() =>
        {
            _status.Text = reason;
            _status.IsVisible = true;
            _image.Source = null;
            UpdateStats();
        });
        try
        {
            await c.ConnectAsync(_host, _port, _key, _name);
            Title = L.F("PhantomOverlay - assistindo {0}", string.IsNullOrEmpty(c.RoomName) ? $"{_host}:{_port}" : c.RoomName);
            _status.Text = L.T("Conectado. Esperando o primeiro quadro...");
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            DevShot();
        }
        UpdateStats();
    }

    // Thread do decodificador: só copia o quadro para um de três buffers (o mais novo vence) e avisa a interface. Copiar
    // direto para o WriteableBitmap faria a decodificação esperar o desenho da tela, e o atraso iria acumulando.
    private unsafe void OnFrame(nint bgra, int stride, int w, int h)
    {
        int idx;
        lock (_fl) idx = _write;
        var buf = _bufs[idx];
        if (buf == null || buf.W != w || buf.H != h) _bufs[idx] = buf = new FrameBuf(w, h);
        fixed (byte* dst = buf.Data)
        {
            int row = w * 4;
            if (stride == row) Buffer.MemoryCopy((void*)bgra, dst, buf.Data.Length, (long)row * h);
            else
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy((byte*)bgra + (long)y * stride, dst + (long)y * row, row, row);
        }
        lock (_fl)
        {
            _ready = idx;
            // Próximo buffer: nem o que acabou de ficar pronto nem o que a interface está lendo.
            for (int i = 0; i < 3; i++)
                if (i != _ready && i != _reading) { _write = i; break; }
            if (_posted) return;
            _posted = true;
        }
        Dispatcher.UIThread.Post(Present, DispatcherPriority.Render);
    }

    private unsafe void Present()
    {
        FrameBuf? buf;
        lock (_fl)
        {
            _posted = false;
            if (_ready < 0) return;
            _reading = _ready;
            _ready = -1;
            buf = _bufs[_reading];
        }
        try
        {
            if (buf == null) return;
            // Dois bitmaps em rodízio: o que está na tela pode ainda estar sendo desenhado.
            _flip ^= 1;
            var bmp = _bmps[_flip];
            if (bmp == null || bmp.PixelSize.Width != buf.W || bmp.PixelSize.Height != buf.H)
            {
                bmp?.Dispose();
                bmp = _bmps[_flip] = new WriteableBitmap(new PixelSize(buf.W, buf.H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }
            using (var fb = bmp.Lock())
            fixed (byte* src = buf.Data)
            {
                int row = buf.W * 4;
                if (fb.RowBytes == row) Buffer.MemoryCopy(src, (void*)fb.Address, (long)fb.RowBytes * buf.H, buf.Data.Length);
                else
                    for (int y = 0; y < buf.H; y++)
                        Buffer.MemoryCopy(src + (long)y * row, (byte*)fb.Address + (long)y * fb.RowBytes, fb.RowBytes, row);
            }
            _image.Source = bmp;
            _image.InvalidateVisual();
        }
        finally
        {
            lock (_fl) _reading = -1;
        }
        if (_firstFrame == default)
        {
            _firstFrame = DateTime.UtcNow;
            _status.IsVisible = false;
            DevShot();
        }
    }

    private sealed class FrameBuf(int w, int h)
    {
        public readonly int W = w, H = h;
        public readonly byte[] Data = GC.AllocateUninitializedArray<byte>(w * h * 4, pinned: true);
    }

    private void UpdateStats()
    {
        var c = Client;
        var s = c?.Stats;
        var inv = CultureInfo.CurrentCulture;
        if (s == null)
        {
            _stats.Text = c?.Connected == true ? L.T("Esperando o vídeo...") : L.T("Desconectado");
            return;
        }
        string Ms(double v) => double.IsNaN(v) ? "—" : v.ToString("F0", inv) + " ms";
        var lines = new List<string>
        {
            $"{c!.RoomName} ({c.HostName})",
            L.F("Vídeo: {0}×{1} a {2} FPS", s.Width, s.Height, s.Fps.ToString("F0", inv)),
            L.F("Taxa: {0} Mbit/s", (s.Kbps / 1000).ToString("F1", inv)),
            L.F("Atraso: {0} (rede {1})", Ms(s.LatencyMs), Ms(s.RttMs / 2)),
        };
        if (!double.IsNaN(s.StampLatencyMs)) lines.Add(L.F("Atraso medido pelo carimbo: {0}", Ms(s.StampLatencyMs)));
        lines.Add(L.F("Decodificação: {0} ({1} ms por quadro)", s.Decoder, s.DecodeMs.ToString("F1", inv)));
        lines.Add(L.F("Pacotes perdidos: {0}", s.Lost));
        if (s.KeyRequests > 0)
            lines.Add(L.F("Quadros-chave pedidos: {0} (imagem de volta em {1} ms, em média)", s.KeyRequests, s.RecoveryAvgMs.ToString("F0", inv)));
        if (s.WaitingKey && s.Frames > 0) lines.Add(L.T("Recuperando a imagem..."));
        _stats.Text = string.Join("\n", lines);
    }

    // PHANTOM_SHARE_SHOT=arquivo.png: salva a janela alguns segundos depois do primeiro quadro (PHANTOM_SHARE_SHOT_AT, padrão 4).
    private async void DevShot()
    {
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_SHOT") is not { Length: > 0 } path) return;
        double at = double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_SHOT_AT"), NumberStyles.Float, CultureInfo.InvariantCulture, out double a) ? a : 4;
        await Task.Delay(TimeSpan.FromSeconds(at));
        try
        {
            var size = new PixelSize(Math.Max(1, (int)Bounds.Width), Math.Max(1, (int)Bounds.Height));
            using var rtb = new RenderTargetBitmap(size);
            rtb.Render(this);
            rtb.Save(path, new PngBitmapEncoderOptions());
        }
        catch (Exception ex) { File.WriteAllText(path + ".err.txt", ex.ToString()); }
    }
}
