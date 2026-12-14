using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;

namespace PhantomOverlay.Installer;

/// <summary>
/// Traduz os textos fixos do .axaml do instalador depois de criado (TextBlock/Run, Content, dicas, título).
/// Só troca textos que têm tradução (ver L); textos montados no código usam L.T / L.F.
/// </summary>
public static class UiTranslator
{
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
            case Window win:
                if (Tr(win.Title) is string title) win.Title = title;
                break;
        }

        if (e is ContentControl cc && TrObj(cc.Content) is string c) cc.Content = c;
        if (e is Control ctl && TrObj(ToolTip.GetTip(ctl)) is string tip) ToolTip.SetTip(ctl, tip);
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
