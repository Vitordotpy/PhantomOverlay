namespace PhantomOverlay.Wallpaper;

public enum WallpaperKind { Unknown, Video, Animated, Image, Shader, Web }

/// <summary>Um arquivo da biblioteca (o arquivo fica onde a pessoa guardou; aqui só o caminho).</summary>
public sealed class WallpaperItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public WallpaperKind Kind { get; set; }
    /// <summary>Exemplo que vem com o app (caminho relativo à pasta do app em <see cref="Path"/>).</summary>
    public bool Example { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;

    /// <summary>Caminho completo (exemplos ficam na pasta do app, que muda com a instalação).</summary>
    public string FullPath => Example ? System.IO.Path.Combine(AppContext.BaseDirectory, Path) : Path;
}

/// <summary>O que aparece numa tela (um monitor ou todos, no modo estendido).</summary>
public sealed class WallpaperSlot
{
    public string? ItemId { get; set; }
    /// <summary><see cref="WallpaperFit"/>: fill, fit ou stretch.</summary>
    public string Fit { get; set; } = WallpaperFit.Fill;
    /// <summary><see cref="WallpaperEffect"/> (só imagens paradas): none, parallax ou zoom.</summary>
    public string Effect { get; set; } = WallpaperEffect.None;
}

/// <summary>Papel de parede animado (tela FERRAMENTAS › Papel de parede). Só cresce: campos novos com padrão.</summary>
public sealed class WallpaperSettings
{
    public bool Enabled { get; set; }
    public List<WallpaperItem> Library { get; set; } = new();
    /// <summary>"monitor" = um por monitor; "span" = um só esticado por todos.</summary>
    public string Layout { get; set; } = "monitor";
    /// <summary>Por monitor (chave de <see cref="WallpaperMonitor.Key"/>).</summary>
    public Dictionary<string, WallpaperSlot> Monitors { get; set; } = new();
    public WallpaperSlot Span { get; set; } = new();
    public int FpsLimit { get; set; } = 30;
    public bool HardwareDecode { get; set; } = true;
    public bool PauseOnFullscreen { get; set; } = true;
    public bool PauseOnBattery { get; set; } = true;
    public bool PauseOnLock { get; set; } = true;
    public bool Sound { get; set; }
    public int Volume { get; set; } = 50;
    /// <summary>Exemplos já postos na biblioteca uma vez (apagados, não voltam).</summary>
    public bool ExamplesAdded { get; set; }

    public WallpaperItem? Item(string? id) => id == null ? null : Library.FirstOrDefault(i => i.Id == id);
}

/// <summary>Um monitor, em pixels físicos e coordenadas da área de trabalho inteira.</summary>
public sealed record WallpaperMonitor(string Key, string Name, int X, int Y, int W, int H, bool Primary);

public static class WallpaperKinds
{
    public static readonly string[] Video = { ".mp4", ".m4v", ".mov", ".mkv", ".webm" };
    public static readonly string[] Animated = { ".gif", ".apng" };
    public static readonly string[] Image = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
    public static readonly string[] Shader = { ".glsl", ".frag", ".fs" };
    public static readonly string[] Web = { ".html", ".htm" };

    public static IEnumerable<string> All => Video.Concat(Animated).Concat(Image).Concat(Shader);

    /// <summary>Tipo pelo nome e, para PNG e WebP, pelo conteúdo (animado ou parado).</summary>
    public static WallpaperKind Detect(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (Video.Contains(ext)) return WallpaperKind.Video;
        if (Animated.Contains(ext)) return WallpaperKind.Animated;
        if (Shader.Contains(ext)) return WallpaperKind.Shader;
        if (Web.Contains(ext)) return WallpaperKind.Web;
        if (ext == ".png") return Apng.IsApng(path) ? WallpaperKind.Animated : WallpaperKind.Image;
        if (ext == ".webp") return IsAnimatedWebp(path) ? WallpaperKind.Animated : WallpaperKind.Image;
        if (Image.Contains(ext)) return WallpaperKind.Image;
        return WallpaperKind.Unknown;
    }

    /// <summary>WebP com o bit de animação no VP8X.</summary>
    private static bool IsAnimatedWebp(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> h = stackalloc byte[21];
            if (f.Read(h) < 21) return false;
            return h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8) && h[12..16].SequenceEqual("VP8X"u8) && (h[20] & 0x02) != 0;
        }
        catch { return false; }
    }

    /// <summary>Nome do tipo para a tela, já traduzido.</summary>
    public static string Label(WallpaperKind k) => k switch
    {
        WallpaperKind.Video => L.T("Vídeo"),
        WallpaperKind.Animated => L.T("Animação"),
        WallpaperKind.Image => L.T("Imagem"),
        WallpaperKind.Shader => L.T("Shader"),
        WallpaperKind.Web => L.T("Página web"),
        _ => L.T("Desconhecido"),
    };
}
