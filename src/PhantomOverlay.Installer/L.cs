using System.Globalization;
using System.Text.Json;

namespace PhantomOverlay.Installer;

/// <summary>
/// Tradução do instalador (mesmo esquema do L do app, sem depender do Core): o texto em português é a chave.
/// L.T("Instalar") devolve a tradução ou o próprio texto; L.F("... {0}", v) traduz e formata.
/// Dicionários: src/PhantomOverlay.Core/i18n/installer.{en,es}.json, embutidos aqui como i18n/*.json.
/// Idioma: --lang pt|en|es; senão o idioma salvo nas configurações do app ("Language"); senão o do sistema.
/// </summary>
public static class L
{
    private static readonly string[] Codes = { "pt", "en", "es" };

    private static Dictionary<string, string> _map = new(StringComparer.Ordinal);

    /// <summary>Idioma em uso ("pt", "en", "es").</summary>
    public static string Lang { get; private set; } = "pt";

    /// <summary>Há tradução a aplicar (idioma diferente do português do código).</summary>
    public static bool Active => Lang != "pt";

    public static bool IsKnown(string? code) => code != null && Codes.Contains(code);

    /// <summary>Idioma do sistema, se houver tradução; senão inglês.</summary>
    public static string SystemLang()
    {
        string two = CultureInfo.InstalledUICulture.TwoLetterISOLanguageName;
        if (!IsKnown(two)) two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return IsKnown(two) ? two : "en";
    }

    /// <summary>Idioma escolhido no app (settings.json → "Language"); null se não houver ou for "" (= do sistema).</summary>
    public static string? SavedAppLang()
    {
        try
        {
            // Mesma pasta do AppSettings do app: %AppData%\PhantomOverlay (Windows) ou ~/.config/PhantomOverlay (Linux).
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhantomOverlay", "settings.json");
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Language", out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { Length: > 0 } code && IsKnown(code))
                return code;
        }
        catch { }
        return null;
    }

    /// <summary>Carrega o idioma (null = configurações do app ou sistema). Chamar uma vez, no começo.</summary>
    public static void Init(string? code)
    {
        Lang = IsKnown(code) ? code! : SavedAppLang() ?? SystemLang();
        _map = new(StringComparer.Ordinal);
        if (Active)
        {
            var asm = typeof(L).Assembly;
            foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("i18n/") && n.EndsWith($".{Lang}.json")).Order())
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

    /// <summary>Traduz e formata: L.F("... {0}", v).</summary>
    public static string F(string pt, params object?[] args)
    {
        try { return string.Format(CultureInfo.CurrentCulture, T(pt), args); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, pt, args); }
    }
}
