using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace PhantomOverlay.Services;

/// <summary>
/// Modo escuro/claro: troca os pincéis da paleta em Application.Resources (o XAML usa DynamicResource, então vale na hora)
/// e a variante do tema Fluent. Overlay e avisos de dispositivo ficam sempre escuros (aparecem sobre jogos).
/// </summary>
public static class ThemeService
{
    public static bool IsLight { get; private set; }

    private static readonly (string Key, string Dark, string Light)[] Palette =
    {
        ("Bg", "#000000", "#FFFFFF"),
        ("Panel", "#080808", "#F2F2F2"),
        ("Card", "#0E0E0E", "#FFFFFF"),
        ("Hover", "#181818", "#E4E4E4"),
        ("Line", "#1F1F1F", "#CFCFCF"),
        ("LineStrong", "#3A3A3A", "#8A8A8A"),
        ("Fg", "#F5F5F5", "#111111"),
        ("Muted", "#8C8C8C", "#3F3F3F"),
        ("Faint", "#4A4A4A", "#5C5C5C"),
        ("Ink", "#000000", "#FFFFFF"),
    };

    public static void Apply(bool light)
    {
        IsLight = light;
        var app = Application.Current!;
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        var res = app.Resources;
        foreach (var (key, dark, lightHex) in Palette)
            res[key] = new SolidColorBrush(Avalonia.Media.Color.Parse(light ? lightHex : dark));

        // Cor de destaque do Fluent (slider, barra de progresso, seleção) monocromática como o resto.
        var accent = Avalonia.Media.Color.Parse(light ? "#111111" : "#F5F5F5");
        foreach (var k in new[] { "SystemAccentColor", "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
                                  "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3" })
            res[k] = accent;
    }

    /// <summary>Pincel da paleta atual (para código que desenha formas/gráficos).</summary>
    public static IBrush Brush(string key)
        => Application.Current!.Resources.TryGetResource(key, null, out var v) && v is IBrush b ? b : Brushes.Gray;

    public static Color GetColor(string key) => Brush(key) is ISolidColorBrush s ? s.Color : Colors.Gray;
}
