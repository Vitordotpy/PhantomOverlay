using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using PhantomOverlay.Controls;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views;

/// <summary>
/// A transmissão destacada numa janela própria (botão JANELA na vista "Assistindo"): o mesmo vídeo, que sai da página
/// enquanto esta janela existir. Tela cheia com F11 ou clique duplo (Esc sai), estatísticas com S, sensores com O e mudo
/// com M. Fechar a janela devolve
/// o vídeo para a página; não sai da sala.
/// </summary>
public sealed class ShareViewerWindow : Window
{
    public ShareVideoView Video { get; } = new();

    public ShareViewerWindow(string title)
    {
        Title = L.F("PhantomOverlay - assistindo {0}", title);
        Width = 1280; Height = 760;
        MinWidth = 320; MinHeight = 200;
        Background = Brushes.Black;
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/app.ico"))); } catch { }

        var fsBtn = new Button { Content = L.T("TELA CHEIA (F11)"), Padding = new Thickness(10, 5), FontSize = 11 };
        fsBtn.Click += (_, _) => ToggleFullScreen();
        var statsBtn = new Button { Content = L.T("ESTATÍSTICAS (S)"), Padding = new Thickness(10, 5), FontSize = 11 };
        statsBtn.Click += (_, _) => Video.StatsVisible = !Video.StatsVisible;
        var backBtn = new Button { Content = L.T("VOLTAR PARA O APP"), Padding = new Thickness(10, 5), FontSize = 11 };
        backBtn.Click += (_, _) => Close();
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10), Opacity = 0.75, Children = { statsBtn, fsBtn, backBtn },
        };
        var root = new Grid { Background = Brushes.Black, Children = { Video, bar } };
        root.DoubleTapped += (_, _) => ToggleFullScreen();
        Content = root;
        KeyDown += OnKey;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Alt))) ToggleFullScreen();
        else if (e.Key == Key.Escape && WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
        else if (e.Key == Key.S) Video.StatsVisible = !Video.StatsVisible;
        else if (e.Key == Key.O) ShareService.SetSensors(!ShareService.SensorsOn);
        else if (e.Key == Key.M) ShareService.SetAudio(!ShareService.AudioMuted, ShareService.AudioVolume);
    }

    private void ToggleFullScreen() =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
}
