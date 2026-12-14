using System.Globalization;

namespace PhantomOverlay.Space;

/// <summary>Classifica arquivos por extensão em grupos (vídeo, imagem, áudio...), sem alocar strings.</summary>
public static class SpaceTypes
{
    private static readonly Dictionary<string, SpaceGroup> Map = Build();
    private static readonly Dictionary<string, SpaceGroup>.AlternateLookup<ReadOnlySpan<char>> Lookup =
        Map.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Nome do grupo para a legenda.</summary>
    public static string GroupName(SpaceGroup g) => g switch
    {
        SpaceGroup.Video => L.T("Vídeo"),
        SpaceGroup.Image => L.T("Imagens"),
        SpaceGroup.Audio => L.T("Áudio"),
        SpaceGroup.Archive => L.T("Compactados e imagens de disco"),
        SpaceGroup.Binary => L.T("Programas e bibliotecas"),
        SpaceGroup.Document => L.T("Documentos"),
        SpaceGroup.Code => L.T("Código e dados"),
        _ => L.T("Sistema e outros"),
    };

    public static IReadOnlyList<SpaceGroup> AllGroups { get; } = new[]
    {
        SpaceGroup.Video, SpaceGroup.Image, SpaceGroup.Audio, SpaceGroup.Archive,
        SpaceGroup.Binary, SpaceGroup.Document, SpaceGroup.Code, SpaceGroup.Other,
    };

    public static SpaceGroup Classify(ReadOnlySpan<char> fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1) return SpaceGroup.Other;
        return Lookup.TryGetValue(fileName[(dot + 1)..], out var g) ? g : SpaceGroup.Other;
    }

    /// <summary>Extensão normalizada (minúscula, sem ponto) de um nome, ou "" sem extensão.</summary>
    public static string Extension(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..].ToLowerInvariant();
    }

    /// <summary>".mp4, mkv;  .AVI" → {"mp4","mkv","avi"}.</summary>
    public static HashSet<string> ParseExtensions(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (var raw in text.Split(new[] { ',', ';', ' ', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var e = raw.Trim().TrimStart('*').TrimStart('.');
            if (e.Length > 0) set.Add(e.ToLowerInvariant());
        }
        return set;
    }

    private static Dictionary<string, SpaceGroup> Build()
    {
        var d = new Dictionary<string, SpaceGroup>(StringComparer.OrdinalIgnoreCase);
        void Add(SpaceGroup g, string list) { foreach (var e in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[e] = g; }
        Add(SpaceGroup.Video, "mp4 m4v mkv avi mov wmv flv webm mpg mpeg m2ts mts ts vob 3gp ogv rmvb divx f4v bik bk2 usm");
        Add(SpaceGroup.Image, "jpg jpeg png gif bmp tif tiff webp heic heif avif raw cr2 cr3 nef arw dng orf rw2 psd psb xcf ico svg tga dds exr hdr kra jxl");
        Add(SpaceGroup.Audio, "mp3 wav flac aac ogg oga opus m4a wma aiff aif alac mid midi ape wv dsf dff ac3 dts mka bank fsb wem pck");
        Add(SpaceGroup.Archive, "zip rar 7z tar gz tgz bz2 tbz2 xz txz zst lz4 lzma cab iso img vhd vhdx vmdk vdi qcow2 wim esd dmg deb rpm apk appx msix msixbundle appxbundle pak vpk pk3 pk4 arc squashfs snap flatpak nupkg jar war whl");
        Add(SpaceGroup.Binary, "exe dll sys msi msp ocx cpl scr drv efi mui so ko bin elf appimage dylib a lib o obj pdb node pyd winmd mun com");
        Add(SpaceGroup.Document, "pdf doc docx odt rtf txt md xls xlsx ods csv ppt pptx odp epub mobi azw3 djvu pages numbers key one pst ost eml msg chm xps oxps tex");
        Add(SpaceGroup.Code, "cs vb fs c cc cpp cxx h hh hpp hxx rs go java kt kts swift py pyc rb php js mjs cjs ts tsx jsx css scss less html htm xml json yaml yml toml ini cfg conf sql sh ps1 psm1 bat cmd lua dart r m mm scala gradle cmake mk sln slnx csproj vcxproj props targets ipynb vue svelte db sqlite sqlite3 mdb accdb ldf mdf parquet");
        return d;
    }
}

/// <summary>Formatação de tamanhos e números para a tela.</summary>
public static class SpaceFormat
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Size(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes; int i = 0;
        while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
        return v >= 100 ? $"{v:0} {Units[i]}" : v >= 10 ? $"{v:0.#} {Units[i]}" : $"{v:0.##} {Units[i]}";
    }

    public static string Count(long n) => n.ToString("N0", CultureInfo.CurrentCulture);

    public static string Percent(double fraction)
        => fraction >= 0.995 ? "100%" : fraction >= 0.1 ? $"{fraction * 100:0}%" : fraction >= 0.001 ? $"{fraction * 100:0.#}%" : L.T("<0,1%");

    public static string Duration(TimeSpan t)
        => t.TotalSeconds < 60 ? $"{t.TotalSeconds:0.0} s" : $"{(int)t.TotalMinutes} min {t.Seconds:00} s";
}
