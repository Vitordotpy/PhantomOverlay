using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;

namespace PhantomOverlay.Services;

/// <summary>
/// Traduz os textos fixos das telas (.axaml) depois de criadas: TextBlock/Run, Content, Header, dicas, marca-d'água,
/// cabeçalhos de DataGrid, menus de contexto e título de janela. A chave é o texto em português (ver L).
/// Só troca textos que têm tradução, então textos de dados (nomes de hardware, valores) ficam como estão.
/// Textos montados no código devem usar L.T / L.F.
/// </summary>
public static class UiTranslator
{
    private static bool _installed;

    /// <summary>
    /// Traduz também o que é criado depois da tela abrir (itens de listas por DataTemplate, menus, dicas):
    /// cada controle é conferido ao ser carregado. Chamar uma vez na inicialização, depois de L.Init.
    /// </summary>
    public static void Install()
    {
        if (_installed || !L.Active) return;
        _installed = true;
        Control.LoadedEvent.AddClassHandler<Control>((c, _) => Translate(c));
    }

    public static void Apply(ILogical root)
    {
        if (!L.Active) return;
        foreach (var e in root.GetSelfAndLogicalDescendants().ToList())
            Translate(e);
    }

    private static string? Tr(string? s) => s != null && L.Has(s) ? L.T(s) : null;

    private static object? TrObj(object? o) => o is string s ? Tr(s) : null;

    private static void Translate(ILogical e)
    {
        switch (e)
        {
            case TextBlock tb:
                if (tb.Inlines is { Count: > 0 } inlines) TranslateInlines(inlines);
                else if (Tr(tb.Text) is string t) tb.Text = t;
                break;
            case TextBox tx:
                if (Tr(tx.PlaceholderText) is string w) tx.PlaceholderText = w;
                break;
            case DataGrid dg:
                foreach (var col in dg.Columns)
                    if (TrObj(col.Header) is string h) col.Header = h;
                break;
            case Window win:
                if (Tr(win.Title) is string title) win.Title = title;
                break;
            case ToggleSwitch ts:
                if (TrObj(ts.OnContent) is string on) ts.OnContent = on;
                if (TrObj(ts.OffContent) is string off) ts.OffContent = off;
                break;
        }

        if (e is ContentControl cc && TrObj(cc.Content) is string c) cc.Content = c;
        if (e is HeaderedContentControl hc && TrObj(hc.Header) is string h1) hc.Header = h1;
        if (e is HeaderedItemsControl hi && TrObj(hi.Header) is string h2) hi.Header = h2;
        if (e is HeaderedSelectingItemsControl hs && TrObj(hs.Header) is string h3) hs.Header = h3;
        if (e is MenuItem mi && TrObj(mi.Header) is string h4) mi.Header = h4;

        if (e is Control ctl)
        {
            if (TrObj(ToolTip.GetTip(ctl)) is string tip) ToolTip.SetTip(ctl, tip);
            else if (ToolTip.GetTip(ctl) is ILogical tipTree) Apply(tipTree);
            if (ctl.ContextMenu is { } cm) Apply(cm);
            if (ctl.ContextFlyout is MenuFlyout mf)
                foreach (var item in mf.Items.OfType<MenuItem>()) Apply(item);
            if (ctl is Button { Flyout: MenuFlyout bf })
                foreach (var item in bf.Items.OfType<MenuItem>()) Apply(item);
        }
    }

    private static void TranslateInlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run r && Tr(r.Text) is string t) r.Text = t;
            else if (inline is Span sp) TranslateInlines(sp.Inlines);
        }
    }
}
