namespace PhantomOverlay.Soundpad;

/// <summary>
/// Combinação de teclas de um atalho global, guardada em texto ("Ctrl+Shift+F5", "NumPad1"). Key é o nome da tecla no
/// Avalonia; a tabela traz o código dela no Windows (VK) e no X11 (keysym).
/// </summary>
public sealed record KeyCombo(bool Ctrl, bool Alt, bool Shift, string Key)
{
    /// <summary>Bare: pode ser usada sozinha (não atrapalha a digitação).</summary>
    private sealed record Info(uint Vk, uint Keysym, string Label, bool Bare);

    private static readonly Dictionary<string, Info> Table = Build();

    private static Dictionary<string, Info> Build()
    {
        var t = new Dictionary<string, Info>();
        for (int i = 1; i <= 24; i++) t[$"F{i}"] = new((uint)(0x70 + i - 1), (uint)(0xffbe + i - 1), $"F{i}", true);
        for (int i = 0; i <= 9; i++)
        {
            t[$"NumPad{i}"] = new((uint)(0x60 + i), (uint)(0xffb0 + i), $"Num {i}", true);
            t[$"D{i}"] = new((uint)(0x30 + i), (uint)(0x30 + i), $"{i}", false);
        }
        for (char c = 'A'; c <= 'Z'; c++) t[c.ToString()] = new(c, (uint)char.ToLowerInvariant(c), c.ToString(), false);
        t["Multiply"] = new(0x6A, 0xffaa, "Num *", true);
        t["Add"] = new(0x6B, 0xffab, "Num +", true);
        t["Subtract"] = new(0x6D, 0xffad, "Num -", true);
        t["Decimal"] = new(0x6E, 0xffae, "Num ,", true);
        t["Divide"] = new(0x6F, 0xffaf, "Num /", true);
        t["Insert"] = new(0x2D, 0xff63, "Insert", true);
        t["Home"] = new(0x24, 0xff50, "Home", true);
        t["End"] = new(0x23, 0xff57, "End", true);
        t["PageUp"] = new(0x21, 0xff55, "Page Up", true);
        t["PageDown"] = new(0x22, 0xff56, "Page Down", true);
        t["Pause"] = new(0x13, 0xff13, "Pause", true);
        t["Scroll"] = new(0x91, 0xff14, "Scroll Lock", true);
        t["Left"] = new(0x25, 0xff51, "←", false);
        t["Up"] = new(0x26, 0xff52, "↑", false);
        t["Right"] = new(0x27, 0xff53, "→", false);
        t["Down"] = new(0x28, 0xff54, "↓", false);
        return t;
    }

    public static bool IsKnown(string key) => Table.ContainsKey(key);

    /// <summary>Letras, números e setas precisam de Ctrl ou Alt: sozinhos (ou com Shift) deixariam de ser digitados.</summary>
    public bool IsAllowed => Table.TryGetValue(Key, out var i) && (i.Bare || Ctrl || Alt);

    public uint VirtualKey => Table[Key].Vk;
    public uint Keysym => Table[Key].Keysym;

    /// <summary>Texto guardado nas configurações.</summary>
    public override string ToString() => Prefix("+") + Key;

    /// <summary>Texto para mostrar.</summary>
    public string Display => Prefix(" + ") + (Table.TryGetValue(Key, out var i) ? i.Label : Key);

    private string Prefix(string sep) => (Ctrl ? "Ctrl" + sep : "") + (Alt ? "Alt" + sep : "") + (Shift ? "Shift" + sep : "");

    public static KeyCombo? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var p = s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (p.Length == 0 || !IsKnown(p[^1])) return null;
        var mods = p[..^1];
        return new KeyCombo(mods.Contains("Ctrl"), mods.Contains("Alt"), mods.Contains("Shift"), p[^1]);
    }
}
