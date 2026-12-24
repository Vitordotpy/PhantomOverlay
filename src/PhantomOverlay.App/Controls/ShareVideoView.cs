using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PhantomOverlay.Share;

namespace PhantomOverlay.Controls;

/// <summary>
/// Vídeo de uma sala: a imagem (mantendo a proporção, fundo preto), a mensagem no meio (conectando, erro, sala fechada)
/// e as estatísticas no canto. Serve à vista "Assistindo" da página e à janela destacada; só um deles recebe os quadros
/// de cada vez (<see cref="Attach"/>). Os quadros chegam da thread do decodificador num de três buffers em rodízio (o mais
/// novo vence) e a interface copia o último para um de dois WriteableBitmap: copiar direto faria a decodificação esperar
/// o desenho da tela, e o atraso iria acumulando.
/// </summary>
public sealed class ShareVideoView : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _stats = new() { Foreground = Brushes.White, FontSize = 12, FontFamily = new FontFamily("monospace") };
    private readonly Border _statsBox;
    // Overlay de sensores do PC da sala (#31): desenhado aqui, em texto, por cima do vídeo (nítido em qualquer tamanho).
    private readonly Grid _sensorGrid = new() { ColumnDefinitions = new ColumnDefinitions("Auto,Auto") };
    private readonly Border _sensorBox;
    private readonly TextBlock _status = new()
    {
        Foreground = new SolidColorBrush(Color.Parse("#D0D0D0")), FontSize = 15, TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
        MaxWidth = 560, Margin = new Thickness(20),
    };
    private readonly object _fl = new();
    private readonly FrameBuf?[] _bufs = new FrameBuf?[3];
    private readonly WriteableBitmap?[] _bmps = new WriteableBitmap?[2];
    private int _write, _ready = -1, _reading = -1, _flip;
    private bool _posted;
    private ShareClient? _client;

    /// <summary>O primeiro quadro desta ligação apareceu (para as capturas de teste).</summary>
    public event Action? FirstFrame;
    public bool HasFrame { get; private set; }

    public ShareVideoView()
    {
        Background = Brushes.Black;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.MediumQuality);
        _statsBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B0000000")), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12),
            Child = _stats, IsHitTestVisible = false, IsVisible = false,
        };
        _sensorBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#A0000000")), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6),
            Child = _sensorGrid, IsHitTestVisible = false, IsVisible = false,
        };
        _statsBox.Margin = new Thickness(0);
        Children.Add(_image);
        Children.Add(_status);
        Children.Add(new StackPanel
        {
            Spacing = 8, Margin = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false, Children = { _sensorBox, _statsBox },
        });
    }

    public bool StatsVisible
    {
        get => _statsBox.IsVisible;
        set => _statsBox.IsVisible = value;
    }

    /// <summary>Mensagem no meio (vazia esconde).</summary>
    public string Status
    {
        get => _status.IsVisible ? _status.Text ?? "" : "";
        set
        {
            _status.Text = value;
            _status.IsVisible = !string.IsNullOrEmpty(value);
        }
    }

    /// <summary>Passa a mostrar os quadros deste cliente (null solta). O último quadro bom continua na tela até o próximo.</summary>
    public void Attach(ShareClient? client)
    {
        if (ReferenceEquals(_client, client)) return;
        if (_client != null) { _client.Frame -= OnFrame; _client.Changed -= OnChanged; _client.SensorsChanged -= OnSensors; }
        _client = client;
        HasFrame = false;
        if (client != null) { client.Frame += OnFrame; client.Changed += OnChanged; client.SensorsChanged += OnSensors; }
        else _image.Source = null;
        UpdateStats();
        UpdateSensors();
    }

    public void Clear()
    {
        _image.Source = null;
        HasFrame = false;
    }

    private void OnChanged() => Dispatcher.UIThread.Post(UpdateStats);
    private void OnSensors() => Dispatcher.UIThread.Post(UpdateSensors);

    private static readonly IBrush SensorLabel = new SolidColorBrush(Color.Parse("#9AA0A6"));

    private void UpdateSensors()
    {
        var c = _client;
        bool on = c?.SensorsOn == true;
        var list = c?.Sensors;
        _sensorBox.IsVisible = on;
        if (!on) return;
        _sensorGrid.Children.Clear();
        _sensorGrid.RowDefinitions.Clear();
        if (list == null || list.Count == 0)
        {
            _sensorGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var wait = new TextBlock { Text = L.T("Esperando as leituras da sala..."), Foreground = SensorLabel, FontSize = 12 };
            Grid.SetColumnSpan(wait, 2);
            _sensorGrid.Children.Add(wait);
            return;
        }
        for (int i = 0; i < list.Count; i++)
        {
            _sensorGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = list[i].Key, Foreground = SensorLabel, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 1, 12, 1) };
            var v = new TextBlock { Text = list[i].Value, Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeight.SemiBold, FontFamily = new FontFamily("monospace"), Margin = new Thickness(0, 1) };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            _sensorGrid.Children.Add(k);
            _sensorGrid.Children.Add(v);
        }
    }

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
            if (buf == null || _client == null) return;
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
        if (!HasFrame)
        {
            HasFrame = true;
            Status = "";
            FirstFrame?.Invoke();
        }
    }

    private sealed class FrameBuf(int w, int h)
    {
        public readonly int W = w, H = h;
        public readonly byte[] Data = GC.AllocateUninitializedArray<byte>(w * h * 4, pinned: true);
    }

    private void UpdateStats()
    {
        var c = _client;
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
            L.F("Vídeo: {0}×{1} a {2} FPS", s.Width, s.Height, s.Fps.ToString("F0", inv)),
            L.F("Taxa: {0} Mbit/s", (s.Kbps / 1000).ToString("F1", inv)),
            L.F("Atraso: {0} (rede {1})", Ms(s.LatencyMs), Ms(s.RttMs / 2)),
        };
        if (!double.IsNaN(s.StampLatencyMs)) lines.Add(L.F("Atraso medido pelo carimbo: {0}", Ms(s.StampLatencyMs)));
        lines.Add(L.F("Decodificação: {0} ({1} ms por quadro)", s.Decoder, s.DecodeMs.ToString("F1", inv)));
        lines.Add(L.F("Pacotes perdidos: {0}", s.Lost));
        if (s.KeyRequests > 0)
            lines.Add(L.F("Quadros-chave pedidos: {0} (imagem de volta em {1} ms, em média)", s.KeyRequests, s.RecoveryAvgMs.ToString("F0", inv)));
        if (!string.IsNullOrEmpty(c!.Route)) lines.Add(L.F("Caminho: {0}", c.Route));
        if (c.AudioActive)
            lines.Add(c.AudioOn
                ? L.F("Som: atraso {0}, desvio para o vídeo {1}", Ms(c.AudioLatencyMs),
                      double.IsNaN(c.AvSyncMs) ? "—" : c.AvSyncMs.ToString("+0;-0;0", inv) + " ms")
                : L.T("Som: desligado neste PC"));
        else lines.Add(L.T("Som: a sala não está mandando"));
        if (s.WaitingKey && s.Frames > 0) lines.Add(L.T("Recuperando a imagem..."));
        _stats.Text = string.Join("\n", lines);
    }
}
