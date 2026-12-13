namespace PhantomOverlay.Space;

/// <summary>Um retângulo do mapa: o nó, onde fica e como desenhar.</summary>
public readonly struct TreemapTile
{
    public TreemapTile(SpaceNode node, LayoutRect rect, int depth, TreemapTileKind kind, long restBytes = 0, int restCount = 0)
    {
        Node = node; Rect = rect; Depth = depth; Kind = kind; RestBytes = restBytes; RestCount = restCount;
    }

    public SpaceNode Node { get; }
    public LayoutRect Rect { get; }
    /// <summary>Profundidade relativa à raiz do mapa (0 = raiz).</summary>
    public int Depth { get; }
    public TreemapTileKind Kind { get; }
    /// <summary>Para <see cref="TreemapTileKind.Rest"/>: bytes e quantidade de itens pequenos demais para desenhar.</summary>
    public long RestBytes { get; }
    public int RestCount { get; }
    /// <summary>Texto da faixa de título quando difere do nome (cadeia "Steam › steamapps › common").</summary>
    public string? Title { get; init; }
}

public enum TreemapTileKind : byte
{
    /// <summary>Pasta com faixa de título e filhos dentro.</summary>
    FolderWithHeader,
    /// <summary>Pasta pequena: só moldura (filhos dentro, se couberem).</summary>
    Folder,
    /// <summary>Arquivo ou agregado (bloco cheio).</summary>
    Leaf,
    /// <summary>Sobra de itens pequenos demais (ou abaixo do tamanho mínimo) de uma pasta.</summary>
    Rest,
    /// <summary>Pasta que é o único conteúdo da pasta de cima: dividiu a faixa de título com ela (não é desenhada).</summary>
    Chained,
}

public sealed class TreemapOptions
{
    public double HeaderHeight { get; set; } = 17;
    public double Padding { get; set; } = 2;
    /// <summary>Área mínima (px²) para um item ganhar retângulo próprio.</summary>
    public double MinTileArea { get; set; } = 10;
    /// <summary>Itens menores que isto (bytes) vão para a sobra.</summary>
    public long MinBytes { get; set; }
    public int MaxDepth { get; set; } = 40;
    /// <summary>A raiz também ganha faixa de título (false quando a tela já mostra o caminho).</summary>
    public bool RootHeader { get; set; } = true;
    /// <summary>Teto de retângulos (o desenho fica previsível mesmo com milhões de arquivos).</summary>
    public int MaxTiles { get; set; } = 40000;
}

/// <summary>Monta o treemap aninhado: pastas com faixa de título contendo o layout squarified dos filhos.</summary>
public static class SpaceTreemapLayout
{
    /// <summary>Retângulos em pré-ordem (pai antes dos filhos): desenhar na ordem, testar o mouse de trás para frente.</summary>
    public static List<TreemapTile> Build(SpaceNode root, LayoutRect bounds, TreemapOptions opt)
    {
        var tiles = new List<TreemapTile>(1024);
        if (bounds.W < 1 || bounds.H < 1) return tiles;
        Place(root, bounds, 0, opt, tiles);
        return tiles;
    }

    private static void Place(SpaceNode node, LayoutRect r, int depth, TreemapOptions opt, List<TreemapTile> tiles)
    {
        if (tiles.Count >= opt.MaxTiles) return;
        if (!node.IsFolder)
        {
            tiles.Add(new TreemapTile(node, r, depth, TreemapTileKind.Leaf));
            return;
        }

        LayoutRect inner;
        bool header = r.W >= 36 && r.H >= opt.HeaderHeight + 14 && (depth > 0 || opt.RootHeader);
        double pad = opt.Padding;
        if (header)
            inner = r.Deflate(pad, opt.HeaderHeight, pad, pad);
        else if (r.W >= 6 && r.H >= 6)
            inner = r.Deflate(1, 1, 1, 1);
        else
        {
            tiles.Add(new TreemapTile(node, r, depth, TreemapTileKind.Folder));
            return;
        }
        tiles.Add(new TreemapTile(node, r, depth, header ? TreemapTileKind.FolderWithHeader : TreemapTileKind.Folder));
        if (depth >= opt.MaxDepth || inner.W < 2 || inner.H < 2) return;

        // Pastas que só contêm uma pasta (Steam › steamapps › common) dividem uma faixa de título só: economiza espaço.
        if (header)
        {
            int top = tiles.Count - 1;
            List<SpaceNode>? chain = null;
            for (var only = OnlyFolder(node); only != null && (chain?.Count ?? 0) < 32; only = OnlyFolder(only))
                (chain ??= new()).Add(only);
            if (chain != null)
            {
                tiles[top] = new TreemapTile(node, r, depth, TreemapTileKind.FolderWithHeader)
                { Title = string.Join(" › ", new[] { node }.Concat(chain).Select(c => depth == 0 && c == node ? c.FullPath : c.Name)) };
                foreach (var c in chain) tiles.Add(new TreemapTile(c, inner, ++depth, TreemapTileKind.Chained));
                node = chain[^1];
            }
        }

        var kids = node.Children;
        if (kids.Length == 0) return;

        // Retrato dos tamanhos (a varredura pode estar mudando) e ordenação decrescente.
        int n = kids.Length;
        var sizes = new long[n];
        var order = new int[n];
        long total = 0;
        for (int i = 0; i < n; i++) { long s = kids[i].Size; sizes[i] = s; order[i] = i; total += s; }
        if (total <= 0) return;
        Array.Sort(order, (a, b) => sizes[b].CompareTo(sizes[a]));

        double area = inner.Area;
        double minArea = opt.MinTileArea;
        int keep = 0;
        long kept = 0;
        for (; keep < n; keep++)
        {
            long s = sizes[order[keep]];
            if (s <= 0 || s < opt.MinBytes || s / (double)total * area < minArea) break;
            kept += s;
        }
        // Do primeiro descartado em diante (decrescente), todos são menores: vão para a sobra.
        long rest = total - kept;
        int restCount = n - keep;
        if (keep == 0 && rest <= 0) return;

        int m = keep + (rest > 0 ? 1 : 0);
        var values = new double[m];
        for (int i = 0; i < keep; i++) values[i] = sizes[order[i]];
        if (rest > 0) values[keep] = rest;
        // A sobra pode ser maior que o último mantido: reordenar só ela mantém o layout bonito.
        var rects = new LayoutRect[m];
        if (rest > 0 && keep > 0 && rest > values[keep - 1])
        {
            int pos = keep;
            while (pos > 0 && values[pos - 1] < rest) pos--;
            var vals2 = new double[m];
            var map = new int[m]; // índice em vals2 → índice em values
            for (int i = 0, j = 0; i < m; i++)
            {
                if (i == pos) { vals2[i] = rest; map[i] = keep; continue; }
                vals2[i] = values[j]; map[i] = j; j++;
            }
            var r2 = new LayoutRect[m];
            SquarifiedLayout.Layout(vals2, inner, r2);
            for (int i = 0; i < m; i++) rects[map[i]] = r2[i];
        }
        else SquarifiedLayout.Layout(values, inner, rects);

        if (rest > 0 && rects[keep].Area >= 1)
            tiles.Add(new TreemapTile(node, rects[keep], depth + 1, TreemapTileKind.Rest, rest, restCount));
        for (int i = 0; i < keep; i++)
        {
            var rc = rects[i];
            if (rc.W < 1 || rc.H < 1) continue;
            Place(kids[order[i]], rc, depth + 1, opt, tiles);
        }
    }

    // Único filho não vazio, se for pasta.
    private static SpaceNode? OnlyFolder(SpaceNode n)
    {
        SpaceNode? only = null;
        foreach (var c in n.Children)
        {
            if (c.Size <= 0) continue;
            if (only != null) return null;
            only = c;
        }
        return only is { IsFolder: true } ? only : null;
    }

    /// <summary>Retângulo mais profundo sob o ponto (índice em tiles), ou -1.</summary>
    public static int HitTest(List<TreemapTile> tiles, double x, double y)
    {
        for (int i = tiles.Count - 1; i >= 0; i--)
            if (tiles[i].Rect.Contains(x, y)) return i;
        return -1;
    }
}
