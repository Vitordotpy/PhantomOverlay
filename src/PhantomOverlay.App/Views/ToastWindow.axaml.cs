using PhantomOverlay.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Material.Icons;

namespace PhantomOverlay.Views;

/// <summary>Aviso no canto inferior direito da tela (dispositivo conectado/removido). Não rouba o foco.</summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(5) };

    public ToastWindow()
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        SizeChanged += (_, _) => Place();
        _hide.Tick += async (_, _) =>
        {
            _hide.Stop();
            Opacity = 0;
            await Task.Delay(200);
            if (Opacity == 0) Hide();
        };
    }

    /// <summary>Mostra (ou atualiza, se já visível) o aviso por 5 s. icon: nome de MaterialIconKind (ex.: "Usb").</summary>
    public void Notify(string title, string text, string icon)
    {
        TTitle.Text = title;
        TText.Text = text;
        TIcon.Kind = Enum.TryParse<MaterialIconKind>(icon, true, out var k) ? k : MaterialIconKind.BellOutline;
        if (!IsVisible) Show();
        Place();
        Opacity = 1;
        _hide.Stop();
        _hide.Start();
    }

    private void Place()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;
        var wa = screen.WorkingArea;
        double scale = screen.Scaling;
        var size = Bounds.Size;
        Position = new PixelPoint(
            wa.Right - (int)(size.Width * scale) - (int)(16 * scale),
            wa.Bottom - (int)(size.Height * scale) - (int)(16 * scale));
    }
}
