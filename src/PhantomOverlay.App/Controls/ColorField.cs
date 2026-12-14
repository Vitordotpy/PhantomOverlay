using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.Services;

namespace PhantomOverlay.Controls;

/// <summary>
/// Cor com seletor, código hex (#RRGGBB) para copiar e colar, e botão de copiar. Aceita #RGB, #RRGGBB, sem "#"
/// e nomes de cor em inglês. ColorChanged dispara quando o usuário muda a cor (no seletor ou digitando um hex válido)
/// e também quando o código muda Color.
/// </summary>
public sealed class ColorField : StackPanel
{
    private readonly ColorPicker _picker = new() { IsAlphaEnabled = false, Width = 70, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _hex = new() { Width = 92, MaxLength = 9, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _copy = new() { Padding = new Thickness(7, 5), VerticalAlignment = VerticalAlignment.Center };
    private bool _sync;

    public event Action<Color>? ColorChanged;

    public ColorField()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        _picker.Classes.Add("nopersist");
        _hex.Classes.Add("nopersist");
        _hex.FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace");
        _copy.Classes.Add("outline");
        _copy.Content = new MaterialIcon { Kind = MaterialIconKind.ContentCopy, Width = 14, Height = 14 };
        ToolTip.SetTip(_hex, L.T("Código da cor: copie, ou cole um código (#RRGGBB) para usar a mesma cor"));
        ToolTip.SetTip(_copy, L.T("Copiar o código da cor"));
        Children.Add(_picker);
        Children.Add(_hex);
        Children.Add(_copy);

        _picker.ColorChanged += (_, e) =>
        {
            if (!_sync) ShowHex(e.NewColor);
            ColorChanged?.Invoke(e.NewColor);
        };
        _hex.TextChanged += (_, _) =>
        {
            if (_sync) return;
            if (TryParse(_hex.Text, out var c))
            {
                _hex.Classes.Remove("invalid");
                if (c != _picker.Color) { _sync = true; try { _picker.Color = c; } finally { _sync = false; } }
            }
            else _hex.Classes.Add("invalid");
        };
        // Ao sair do campo, mostra o código "limpo" da cor em uso (desfaz um texto inválido pela metade).
        _hex.LostFocus += (_, _) => { _hex.Classes.Remove("invalid"); ShowHex(_picker.Color); };
        _copy.Click += async (_, _) =>
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb == null) return;
            await cb.SetTextAsync(Hex(_picker.Color));
            ToolTip.SetTip(_copy, L.T("Copiado"));
            ToolTip.SetIsOpen(_copy, true);
            await Task.Delay(1200);
            ToolTip.SetIsOpen(_copy, false);
            ToolTip.SetTip(_copy, L.T("Copiar o código da cor"));
        };
        ShowHex(_picker.Color);
    }

    public Color Color
    {
        get => _picker.Color;
        set
        {
            ShowHex(value);
            _picker.Color = value;
        }
    }

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        var t = text?.Trim() ?? "";
        if (t.Length == 0) return false;
        if (t[0] != '#' && (t.Length is 3 or 6) && t.All(Uri.IsHexDigit)) t = "#" + t;
        if (!Color.TryParse(t, out var c)) return false;
        color = Color.FromRgb(c.R, c.G, c.B); // sem transparência
        return true;
    }

    private void ShowHex(Color c)
    {
        _sync = true;
        try { _hex.Text = Hex(c); }
        finally { _sync = false; }
    }
}
