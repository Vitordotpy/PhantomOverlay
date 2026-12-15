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
    private Action? _onClick;

    public ToastWindow()
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        SizeChanged += (_, _) => Place();
        PointerPressed += (_, _) =>
        {
            var a = _onClick;
            if (a == null) return;
            _onClick = null;
            _hide.Stop();
            Opacity = 0;
            Hide();
            a();
        };
        _hide.Tick += async (_, _) =>
        {
            _hide.Stop();
            Opacity = 0;
            await Task.Delay(200);
            if (Opacity == 0) Hide();
        };
    }

    /// <summary>
    /// Mostra (ou atualiza, se já visível) o aviso por 5 s (10 s se for clicável). icon: nome de MaterialIconKind (ex.: "Usb").
    /// onClick: ação do clique no aviso.
    /// </summary>
    public void Notify(string title, string text, string icon, Action? onClick = null)
    {
        _onClick = onClick;
        _hide.Interval = TimeSpan.FromSeconds(onClick != null ? 10 : 5);
        Cursor = onClick != null ? new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) : null;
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
