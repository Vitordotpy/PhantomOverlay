using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Base das telas. Cada tela é um UserControl em Views/Pages/{Nome}Page.axaml, criado uma vez na abertura do app
/// (como no WPF, onde todas viviam na MainWindow). Para receber o relógio de 1 s, assine Hub.Tick no construtor
/// e confira IsVisible antes de trabalho só visual.
///
/// Estado salvo automaticamente: todo controle de entrada com x:Name (CheckBox, RadioButton, ToggleButton, Slider,
/// ComboBox, TextBox sem senha, NumericUpDown) tem o valor guardado em Settings.UiState ("Tela.Controle") ao mudar e
/// restaurado ao abrir o app. Para não salvar um controle, marque Classes="nopersist" (ex.: ações, campos temporários).
/// </summary>
public abstract class PageBase : UserControl
{
    private bool _restored;
    private string PageKey => GetType().Name.Replace("Page", "");

    /// <summary>Chamado sempre que a tela é aberta pelo menu (carregar dados sob demanda aqui).</summary>
    public virtual void OnShown() { }

    /// <summary>Chamado ao fechar o app (parar testes, timers, liberar recursos).</summary>
    public virtual void OnAppClosing() { }

    /// <summary>Desliga o salvamento automático do estado desta tela inteira.</summary>
    protected virtual bool PersistState => true;

    private bool _translated;

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        if (!_translated)
        {
            _translated = true;
            UiTranslator.Apply(this); // textos fixos do .axaml no idioma escolhido
        }
        if (_restored || !PersistState) return;
        _restored = true;
        // Depois do construtor da tela (handlers ligados), para que restaurar tenha o mesmo efeito de o usuário mudar.
        Dispatcher.UIThread.Post(RestoreAndTrack, DispatcherPriority.Background);
    }

    private IEnumerable<Control> InputControls()
        => this.GetLogicalDescendants().OfType<Control>()
               .Where(c => !string.IsNullOrEmpty(c.Name) && !c.Classes.Contains("nopersist"))
               .Where(c => c is ToggleButton or Slider or ComboBox or NumericUpDown
                           || (c is TextBox tb && tb.PasswordChar == default));

    private void RestoreAndTrack()
    {
        var state = Hub.Settings.UiState;
        foreach (var c in InputControls().ToList())
        {
            string key = $"{PageKey}.{c.Name}";
            if (state.TryGetValue(key, out var saved))
            {
                try { Apply(c, saved); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Estado {key}: {ex.Message}"); }
            }
            Track(c, key);
        }
    }

    private static void Apply(Control c, string v)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (c)
        {
            case ToggleButton t: t.IsChecked = v == "1"; break;
            case Slider s: s.Value = double.Parse(v, inv); break;
            case NumericUpDown n: n.Value = decimal.Parse(v, inv); break;
            case ComboBox cb when int.TryParse(v, out int i) && i >= 0 && i < cb.ItemCount: cb.SelectedIndex = i; break;
            case TextBox tb: tb.Text = v; break;
        }
    }

    private static void Track(Control c, string key)
    {
        var inv = CultureInfo.InvariantCulture;
        void Save(string value)
        {
            Hub.Settings.UiState[key] = value;
            SaveSoon();
        }
        switch (c)
        {
            // Rádio: só o marcado grava "1"; desmarcar grava "0" para não restaurar dois do mesmo grupo.
            case ToggleButton t: t.IsCheckedChanged += (_, _) => Save(t.IsChecked == true ? "1" : "0"); break;
            case Slider s: s.ValueChanged += (_, _) => Save(s.Value.ToString(inv)); break;
            case NumericUpDown n: n.ValueChanged += (_, _) => { if (n.Value is decimal d) Save(d.ToString(inv)); }; break;
            case ComboBox cb: cb.SelectionChanged += (_, _) => Save(cb.SelectedIndex.ToString(inv)); break;
            case TextBox tb: tb.TextChanged += (_, _) => Save(tb.Text ?? ""); break;
        }
    }

    // Várias mudanças seguidas (arrastar slider, digitar) viram uma gravação só.
    private static DispatcherTimer? _saveTimer;
    protected static void SaveSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); try { Hub.Settings.Save(); } catch { } };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }
}

/// <summary>Tela ainda não migrada para Avalonia.</summary>
public sealed class PlaceholderPage : PageBase
{
    protected override bool PersistState => false;

    public PlaceholderPage(string title)
    {
        Content = new StackPanel
        {
            Margin = new Thickness(36, 30),
            Children =
            {
                new TextBlock { Text = title, Classes = { "h1" } },
                new TextBlock { Text = L.T("Esta tela ainda está sendo migrada para a nova interface."), Classes = { "sub" } },
            }
        };
    }
}
