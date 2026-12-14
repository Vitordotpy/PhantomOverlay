using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace PhantomOverlay;

/// <summary>
/// Tradução da interface. O texto em português do código é a própria chave: L.T("Uso da CPU") devolve a tradução
/// do idioma escolhido ou o próprio texto se não houver. Traduções em i18n/*.{idioma}.json (embutidas no Core),
/// um arquivo por área, todos somados. Textos com valores: L.F("Versão {0} disponível.", v).
/// Textos das telas (.axaml) são traduzidos ao abrir cada tela por UiTranslator, com as mesmas chaves.
/// </summary>
public static class L
{
    /// <summary>Idiomas oferecidos: código → nome no próprio idioma.</summary>
    public static readonly (string Code, string Name)[] Languages =
    {
        ("pt", "Português (Brasil)"),
        ("en", "English"),
        ("es", "Español"),
    };

    private static Dictionary<string, string> _map = new(StringComparer.Ordinal);

    /// <summary>Idioma em uso ("pt", "en", "es").</summary>
    public static string Lang { get; private set; } = "pt";

    /// <summary>Há tradução a aplicar (idioma diferente do português do código).</summary>
    public static bool Active => Lang != "pt";

    /// <summary>Idioma do sistema, se houver tradução; senão inglês.</summary>
    public static string SystemLang()
    {
        string two = CultureInfo.InstalledUICulture.TwoLetterISOLanguageName;
        return Languages.Any(l => l.Code == two) ? two : "en";
    }

    /// <summary>Carrega o idioma ("" ou null = do sistema). Chamar uma vez, antes de criar janelas.</summary>
    public static void Init(string? code)
    {
        Lang = string.IsNullOrEmpty(code) || Languages.All(l => l.Code != code) ? SystemLang() : code;
        _map = new(StringComparer.Ordinal);
        if (Active)
        {
            var asm = typeof(L).Assembly;
            foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("i18n/") && !n.StartsWith("i18n/installer.") && n.EndsWith($".{Lang}.json")).Order())
            {
                try
                {
                    using var s = asm.GetManifestResourceStream(res)!;
                    var part = JsonSerializer.Deserialize<Dictionary<string, string>>(s);
                    if (part == null) continue;
                    foreach (var (k, v) in part)
                        if (!string.IsNullOrEmpty(v)) _map[k] = v;
                }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Tradução {res}: {ex.Message}"); }
            }
        }
        var culture = Lang switch { "pt" => "pt-BR", "es" => "es-ES", _ => "en-US" };
        try
        {
            var ci = CultureInfo.GetCultureInfo(culture);
            CultureInfo.DefaultThreadCurrentUICulture = ci;
            CultureInfo.CurrentUICulture = ci;
            // Números no formato do idioma escolhido (150.8 em inglês); em português mantém o formato regional do sistema.
            if (Active)
            {
                CultureInfo.DefaultThreadCurrentCulture = ci;
                CultureInfo.CurrentCulture = ci;
            }
        }
        catch { }
    }

    /// <summary>Traduz um texto (a chave é o texto em português). Espaços nas pontas são mantidos.</summary>
    public static string T(string pt)
    {
        if (!Active || string.IsNullOrEmpty(pt)) return pt;
        if (_map.TryGetValue(pt, out var t)) return t;
        string trimmed = pt.Trim();
        if (trimmed.Length != pt.Length && _map.TryGetValue(trimmed, out t))
        {
            int lead = pt.Length - pt.TrimStart().Length, trail = pt.Length - pt.TrimEnd().Length;
            return pt[..lead] + t + pt[(pt.Length - trail)..];
        }
        return pt;
    }

    /// <summary>Tem tradução para este texto (para o tradutor de telas não mexer no que não conhece).</summary>
    public static bool Has(string pt) => Active && _map.ContainsKey(pt.Trim());

    /// <summary>Traduz e formata: L.F("Versão {0} disponível.", v).</summary>
    public static string F(string pt, params object?[] args)
    {
        try { return string.Format(CultureInfo.CurrentCulture, T(pt), args); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, pt, args); }
    }
}
