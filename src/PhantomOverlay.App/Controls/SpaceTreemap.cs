using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PhantomOverlay.Services;
using PhantomOverlay.Space;

namespace PhantomOverlay.Controls;

/// <summary>
/// Mapa de espaço (treemap aninhado) desenhado direto no DrawingContext. O mapa inteiro é desenhado uma vez num bitmap
/// (a cada mudança de tamanho, raiz, filtros, tema ou atualização ao vivo); passar o mouse só redesenha o contorno e a
/// dica por cima do bitmap, então milhares de retângulos não pesam.
/// Clique: entra na pasta. Roda para cima / botão "voltar" do mouse: sobe. Roda para baixo: desce um nível. Botão direito: menu.
/// </summary>
public sealed class SpaceTreemap : Control
{
    // ---------- Cores (tons apagados que funcionam no preto e no branco) ----------
    private static readonly Dictionary<SpaceGroup, Color> GroupBase = new()
    {
        [SpaceGroup.Video] = Color.Parse("#5B84B1"),
        [SpaceGroup.Image] = Color.Parse("#6C9B69"),
        [SpaceGroup.Audio] = Color.Parse("#9479B3"),
        [SpaceGroup.Archive] = Color.Parse("#B39150"),
        [SpaceGroup.Binary] = Color.Parse("#AE6A5D"),
        [SpaceGroup.Document] = Color.Parse("#5C9A93"),
        [SpaceGroup.Code] = Color.Parse("#8C9856"),
        [SpaceGroup.Other] = Color.Parse("#7C7C82"),
    };
    private static readonly Color[] DepthBase =
    {
        Color.Parse("#5B84B1"), Color.Parse("#6C9B69"), Color.Parse("#B39150"), Color.Parse("#9479B3"),
        Color.Parse("#5C9A93"), Color.Parse("#AE6A5D"), Color.Parse("#8C9856"), Color.Parse("#A0708F"),
    };

    /// <summary>Cor do grupo no tema atual (legenda, lista).</summary>
    public static Color GroupColor(SpaceGroup g) => Tone(GroupBase.TryGetValue(g, out var c) ? c : GroupBase[SpaceGroup.Other]);
    public static Color DepthColor(int depth) => Tone(DepthBase[Math.Abs(depth) % DepthBase.Length]);

    private static Color Tone(Color c) => ThemeService.IsLight ? Mix(c, Colors.White, 0.22) : Mix(c, Colors.Black, 0.22);

    private static Color Mix(Color a, Color b, double t) => Color.FromArgb(255,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)(255 * a), c.R, c.G, c.B);

    // ---------- Estado ----------
    private SpaceNode? _root;
    private List<TreemapTile> _tiles = new();
    private RenderTargetBitmap? _bitmap;
    // Textos do mapa: desenhados direto na tela (em Render), não na imagem. Com escala do Windows acima de 100%
    // (ex.: monitor 2K a 125%), alguns PCs desenhavam o texto da imagem com a escala aplicada duas vezes:
    // os nomes escorregavam para baixo e para a direita e sumiam cortados nas faixas de título.
    private readonly List<(FormattedText Text, Point At, Rect Clip)> _labels = new();
    private bool _dirty = true;
    private int _hover = -1;
    private Point _mouse;
    private bool _mouseInside;
    private readonly TreemapOptions _opt = new() { RootHeader = false };

    // Leve brilho em cima de cada bloco (um pincel só, relativo ao retângulo): dá volume sem pesar.
    private static readonly IBrush Sheen = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(46, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.55),
            new GradientStop(Color.FromArgb(30, 0, 0, 0), 1),
        },
    }.ToImmutable();

    public SpaceTreemap()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background);
    }

    /// <summary>Pasta mostrada (raiz do zoom).</summary>
    public SpaceNode? Root
    {
        get => _root;
        set { _root = value; _hover = -1; Refresh(); HoverChanged?.Invoke(null); }
    }

    public bool ColorByDepth { get => _byDepth; set { _byDepth = value; Refresh(); } }
    private bool _byDepth;

    /// <summary>Itens menores que isto não ganham retângulo próprio.</summary>
    public long MinBytes { get => _opt.MinBytes; set { _opt.MinBytes = value; Refresh(); } }

    /// <summary>Extensões em destaque (sem ponto, minúsculas); vazio = sem filtro.</summary>
    public HashSet<string> Highlight { get => _highlight; set { _highlight = value ?? new(); Refresh(); } }
    private HashSet<string> _highlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Texto mostrado quando não há nada para desenhar.</summary>
    public string EmptyText { get => _empty; set { _empty = value; InvalidateVisual(); } }
    private string _empty = "";

    /// <summary>Pediu para entrar numa pasta.</summary>
    public event Action<SpaceNode>? ZoomRequested;
    /// <summary>Pediu para subir um nível.</summary>
    public event Action? UpRequested;
    /// <summary>Botão direito sobre um item (o nó; para a sobra de itens pequenos, a pasta dela).</summary>
    public event Action<SpaceNode>? ItemContextRequested;
    /// <summary>Item sob o mouse mudou (null = nenhum).</summary>
    public event Action<SpaceNode?>? HoverChanged;

    /// <summary>Recalcula o layout e redesenha (tamanho, raiz, filtros ou dados novos da varredura).</summary>
    public void Refresh()
    {
        _dirty = true;
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Refresh();
    }

    // ---------- Desenho ----------

    public override void Render(DrawingContext ctx)
    {
        var size = Bounds.Size;
        if (size.Width < 2 || size.Height < 2) return;
        if (_dirty || _bitmap == null) Rebuild(size);
        if (_bitmap != null) ctx.DrawImage(_bitmap, new Rect(size));
        foreach (var (text, at, clip) in _labels)
            using (ctx.PushClip(clip))
                ctx.DrawText(text, at);

        if (_root == null || _tiles.Count == 0)
        {
            if (!string.IsNullOrEmpty(_empty))
            {
                var ft = Text(_empty, 13, ThemeService.Brush("Muted"), FontWeight.Normal);
                ft.MaxTextWidth = Math.Max(10, size.Width - 40);
                ft.TextAlignment = TextAlignment.Center;
                ctx.DrawText(ft, new Point(20, size.Height / 2 - ft.Height / 2));
            }
            return;
        }

        if (_hover >= 0 && _hover < _tiles.Count && _mouseInside)
        {
            var t = _tiles[_hover];
            var fg = ThemeService.GetColor("Fg");
            // Pasta que o clique abriria: contorno fino. Item sob o mouse: contorno forte.
            var target = ZoomTarget(t);
            if (target != null && target != t.Node)
            {
                int fi = _tiles.FindIndex(x => x.Node == target && x.Kind != TreemapTileKind.Rest);
                if (fi >= 0) ctx.DrawRectangle(null, new Pen(new ImmutableSolidColorBrush(WithAlpha(fg, 0.55)), 1), Snap(_tiles[fi].Rect, 0.5));
            }
            ctx.DrawRectangle(null, new Pen(new ImmutableSolidColorBrush(fg), 2), Snap(t.Rect, 1));
            DrawTip(ctx, t, size);
        }
    }

    private static Rect Snap(LayoutRect r, double inset)
        => new(r.X + inset, r.Y + inset, Math.Max(0, r.W - 2 * inset), Math.Max(0, r.H - 2 * inset));

    private void Rebuild(Size size)
    {
        _dirty = false;
        _tiles = _root != null
            ? SpaceTreemapLayout.Build(_root, new LayoutRect(0, 0, size.Width, size.Height), _opt)
            : new List<TreemapTile>();
        if (_hover >= _tiles.Count) _hover = -1;

        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var px = new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width * scale)), Math.Max(1, (int)Math.Ceiling(size.Height * scale)));
        if (_bitmap == null || _bitmap.PixelSize != px)
        {
            _bitmap?.Dispose();
            _bitmap = new RenderTargetBitmap(px, new Vector(96 * scale, 96 * scale));
        }
        using var dc = _bitmap.CreateDrawingContext(true);
        DrawTiles(dc);

        // Item sob o mouse pode ter mudado de lugar (atualização ao vivo).
        if (_mouseInside) UpdateHover(_mouse, raise: true);
    }

    private void DrawTiles(DrawingContext dc)
    {
        _labels.Clear();
        void Label(FormattedText text, Point at, Rect clip) => _labels.Add((text, at, clip));
        bool light = ThemeService.IsLight;
        var folderA = new ImmutableSolidColorBrush(light ? Color.Parse("#F4F4F4") : Color.Parse("#121212"));
        var folderB = new ImmutableSolidColorBrush(light ? Color.Parse("#E9E9E9") : Color.Parse("#1A1A1A"));
        var headerBg = new ImmutableSolidColorBrush(light ? Color.Parse("#D9D9D9") : Color.Parse("#262626"));
        var headerFg = new ImmutableSolidColorBrush(light ? Color.Parse("#1A1A1A") : Color.Parse("#D6D6D6"));
        var headerMuted = new ImmutableSolidColorBrush(light ? Color.Parse("#555555") : Color.Parse("#8C8C8C"));
        var folderLine = new Pen(new ImmutableSolidColorBrush(light ? Color.Parse("#BDBDBD") : Color.Parse("#333333")), 1);
        var leafFg = new ImmutableSolidColorBrush(light ? Color.Parse("#141414") : Color.Parse("#F2F2F2"));
        var leafMuted = new ImmutableSolidColorBrush(light ? WithAlpha(Color.Parse("#141414"), 0.7) : WithAlpha(Color.Parse("#F2F2F2"), 0.72));
        var restBrush = new ImmutableSolidColorBrush(light ? Color.Parse("#E4E4E4") : Color.Parse("#1C1C1C"));
        var hatchPen = new Pen(new ImmutableSolidColorBrush(light ? Color.Parse("#D0D0D0") : Color.Parse("#2A2A2A")), 1);
        var dimBrush = new ImmutableSolidColorBrush(light ? Color.Parse("#E2E2E2") : Color.Parse("#1E1E1E"));
        var matchPen = new Pen(new ImmutableSolidColorBrush(light ? Color.Parse("#111111") : Color.Parse("#F5F5F5")), 1);
        bool filter = _highlight.Count > 0;

        var leafBrushes = new Dictionary<int, IBrush>();
        IBrush LeafBrush(TreemapTile t)
        {
            int key; Color c;
            if (_byDepth) { key = 100 + t.Depth % DepthBase.Length; c = DepthColor(t.Depth); }
            else { key = (int)t.Node.Group; c = GroupColor(t.Node.Group); }
            if (t.Node.Kind == SpaceKind.SmallFiles) { key += 1000; c = Mix(c, light ? Colors.White : Colors.Black, 0.35); }
            if (!leafBrushes.TryGetValue(key, out var b)) leafBrushes[key] = b = new ImmutableSolidColorBrush(c);
            return b;
        }

        foreach (var t in _tiles)
        {
            var r = t.Rect;
            var rect = new Rect(r.X, r.Y, r.W, r.H);
            switch (t.Kind)
            {
                case TreemapTileKind.FolderWithHeader:
                case TreemapTileKind.Folder:
                {
                    IBrush bg = (t.Depth % 2 == 0) ? folderA : folderB;
                    if (_byDepth) bg = new ImmutableSolidColorBrush(Mix(DepthColor(t.Depth), light ? Colors.White : Colors.Black, 0.78));
                    dc.DrawRectangle(bg, folderLine, Snap(r, 0.5));
                    if (t.Kind == TreemapTileKind.FolderWithHeader)
                    {
                        var hr = new Rect(r.X + 1, r.Y + 1, Math.Max(0, r.W - 2), _opt.HeaderHeight - 2);
                        dc.DrawRectangle(_byDepth ? new ImmutableSolidColorBrush(Mix(DepthColor(t.Depth), light ? Colors.White : Colors.Black, 0.55)) : headerBg, null, hr);
                        if (hr.Width > 24)
                        {
                            string name = t.Title ?? (t.Depth == 0 ? t.Node.FullPath : t.Node.Name);
                            string sz = SpaceFormat.Size(t.Node.Size);
                            var szText = Text(sz, 10.5, headerMuted, FontWeight.Normal);
                            double avail = hr.Width - 10;
                            bool showSize = avail > szText.Width + 40;
                            var nameText = Text(name, 11, headerFg, FontWeight.SemiBold);
                            nameText.MaxTextWidth = Math.Max(1, showSize ? avail - szText.Width - 8 : avail);
                            nameText.MaxLineCount = 1;
                            nameText.Trimming = TextTrimming.CharacterEllipsis;
                            double ty = hr.Y + (hr.Height - nameText.Height) / 2;
                            Label(nameText, new Point(hr.X + 5, ty), hr);
                            if (showSize) Label(szText, new Point(hr.X + 5 + nameText.WidthIncludingTrailingWhitespace + 8, hr.Y + (hr.Height - szText.Height) / 2), hr);
                        }
                    }
                    break;
                }
                case TreemapTileKind.Rest:
                {
                    if (r.W < 2 || r.H < 2) break;
                    var rr = Snap(r, 0.5);
                    dc.DrawRectangle(restBrush, null, rr);
                    if (r.W < 12 || r.H < 12) break;
                    // Hachura: "muitos itens pequenos demais para desenhar".
                    using (dc.PushClip(rr))
                    {
                        for (double d = -r.H; d < r.W; d += 7)
                            dc.DrawLine(hatchPen, new Point(r.X + d, r.Bottom), new Point(r.X + d + r.H, r.Y));
                        if (r.W >= 110 && r.H >= 40)
                        {
                            var l1 = Text(L.F("{0} itens pequenos", SpaceFormat.Count(t.RestCount)), 11, headerMuted, FontWeight.SemiBold);
                            var l2 = Text(SpaceFormat.Size(t.RestBytes), 10.5, headerMuted, FontWeight.Normal);
                            double bw = Math.Max(l1.Width, l2.Width) + 16, bh = l1.Height + l2.Height + 8;
                            var box = new Rect(r.X + (r.W - bw) / 2, r.Y + (r.H - bh) / 2, bw, bh);
                            dc.DrawRectangle(restBrush, null, box, 4, 4);
                            Label(l1, new Point(box.X + (bw - l1.Width) / 2, box.Y + 4), rr);
                            Label(l2, new Point(box.X + (bw - l2.Width) / 2, box.Y + 4 + l1.Height), rr);
                        }
                    }
                    break;
                }
                case TreemapTileKind.Leaf:
                {
                    bool match = !filter || (t.Node.Kind == SpaceKind.File && _highlight.Contains(SpaceTypes.Extension(t.Node.Name)));
                    var fill = match ? LeafBrush(t) : dimBrush;
                    var lr = r.W > 3 && r.H > 3 ? Snap(r, 0.5) : rect;
                    dc.DrawRectangle(fill, filter && match && r.W > 4 && r.H > 4 ? matchPen : null, lr);
                    if (match && r.W >= 6 && r.H >= 6) dc.DrawRectangle(Sheen, null, lr);
                    if (r.W >= 46 && r.H >= 16 && match)
                    {
                        {
                            var nm = Text(t.Node.Name, 11, leafFg, FontWeight.Normal);
                            nm.MaxTextWidth = Math.Max(1, r.W - 8);
                            nm.MaxLineCount = 1;
                            nm.Trimming = TextTrimming.CharacterEllipsis;
                            bool two = r.H >= 32;
                            double y0 = two ? r.Y + 4 : r.Y + (r.H - nm.Height) / 2;
                            Label(nm, new Point(r.X + 4, y0), lr);
                            if (two)
                            {
                                var sz = Text(SpaceFormat.Size(t.Node.Size), 10.5, leafMuted, FontWeight.Normal);
                                Label(sz, new Point(r.X + 4, y0 + nm.Height), lr);
                            }
                        }
                    }
                    break;
                }
            }
        }
    }

    private FormattedText Text(string s, double size, IBrush brush, FontWeight weight)
        => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
               new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, weight), size, brush);

    // ---------- Dica (desenhada, segue o mouse) ----------

    private void DrawTip(DrawingContext ctx, TreemapTile t, Size size)
    {
        var lines = new List<(string Text, double Size, FontWeight W, string Brush)>();
        var n = t.Node;
        if (t.Kind == TreemapTileKind.Rest)
        {
            lines.Add((L.F("{0} itens pequenos", SpaceFormat.Count(t.RestCount)), 12.5, FontWeight.SemiBold, "Fg"));
            lines.Add((TailFit(n.FullPath, 11, 420), 11, FontWeight.Normal, "Muted"));
            lines.Add((L.F("{0} · {1} da pasta", SpaceFormat.Size(t.RestBytes), SpaceFormat.Percent(n.Size > 0 ? (double)t.RestBytes / n.Size : 0)), 11.5, FontWeight.Normal, "Fg"));
            lines.Add((L.T("Pequenos demais para o mapa (ou abaixo do tamanho mínimo)."), 11, FontWeight.Normal, "Muted"));
        }
        else
        {
            lines.Add((n.Name, 12.5, FontWeight.SemiBold, "Fg"));
            lines.Add((TailFit(n.FullPath, 11, 420), 11, FontWeight.Normal, "Muted"));
            string alloc = n.Allocated != n.Size ? " · " + L.F("{0} no disco", SpaceFormat.Size(n.Allocated)) : "";
            lines.Add(($"{SpaceFormat.Size(n.Size)}{alloc}", 11.5, FontWeight.Normal, "Fg"));
            var parent = n.Parent;
            var top = n; while (top.Parent != null) top = top.Parent;
            string pct = parent != null && parent.Size > 0 ? L.F("{0} de {1}", SpaceFormat.Percent((double)n.Size / parent.Size), parent.Name) : "";
            if (top != n && top != parent && top.Size > 0) pct += " · " + L.F("{0} do total", SpaceFormat.Percent((double)n.Size / top.Size));
            if (pct.Length > 0) lines.Add((pct, 11, FontWeight.Normal, "Muted"));
            if (n.IsFolder)
                lines.Add((L.F("{0} arquivos · {1} pastas", SpaceFormat.Count(n.Files), SpaceFormat.Count(n.Folders)), 11, FontWeight.Normal, "Muted"));
            else if (n.Kind == SpaceKind.SmallFiles)
                lines.Add((L.F("{0} arquivos pequenos somados · {1}", SpaceFormat.Count(n.Files), SpaceTypes.GroupName(n.Group)), 11, FontWeight.Normal, "Muted"));
            else
                lines.Add((SpaceTypes.GroupName(n.Group), 11, FontWeight.Normal, "Muted"));
        }

        const double maxW = 420, pad = 10;
        var fts = lines.Select(l =>
        {
            var ft = Text(l.Text, l.Size, ThemeService.Brush(l.Brush), l.W);
            ft.MaxTextWidth = maxW;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
            return ft;
        }).ToList();
        double w = Math.Min(maxW, fts.Max(f => f.WidthIncludingTrailingWhitespace)) + pad * 2;
        double h = fts.Sum(f => f.Height) + pad * 2 + (fts.Count - 1) * 2;
        double x = _mouse.X + 16, y = _mouse.Y + 18;
        if (x + w > size.Width - 4) x = Math.Max(4, _mouse.X - w - 12);
        if (y + h > size.Height - 4) y = Math.Max(4, _mouse.Y - h - 12);
        var box = new Rect(x, y, w, h);
        ctx.DrawRectangle(ThemeService.Brush("Card"), new Pen(ThemeService.Brush("LineStrong"), 1), box, 8, 8);
        double cy = y + pad;
        foreach (var ft in fts)
        {
            ctx.DrawText(ft, new Point(x + pad, cy));
            cy += ft.Height + 2;
        }
    }

    /// <summary>Caminho longo: corta o começo ("…\\pasta\\arquivo"), que é a parte menos útil.</summary>
    private string TailFit(string s, double size, double maxW)
    {
        if (Text(s, size, Brushes.Gray, FontWeight.Normal).Width <= maxW) return s;
        int keep = s.Length;
        while (keep > 8)
        {
            keep = (int)(keep * 0.9);
            string t = "…" + s[^keep..];
            if (Text(t, size, Brushes.Gray, FontWeight.Normal).Width <= maxW) return t;
        }
        return "…" + s[^Math.Min(8, s.Length)..];
    }

    // ---------- Mouse ----------

    /// <summary>Pasta que um clique neste retângulo abriria (null = nenhuma).</summary>
    private SpaceNode? ZoomTarget(TreemapTile t)
    {
        SpaceNode? f = t.Kind == TreemapTileKind.Leaf ? t.Node.Parent : t.Node;
        if (f == null || f == _root || !f.IsFolder) return null;
        return f;
    }

    private void UpdateHover(Point p, bool raise)
    {
        int i = SpaceTreemapLayout.HitTest(_tiles, p.X, p.Y);
        if (i == _hover) return;
        _hover = i;
        if (raise) HoverChanged?.Invoke(i >= 0 ? _tiles[i].Node : null);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _mouse = e.GetPosition(this);
        _mouseInside = true;
        UpdateHover(_mouse, raise: true);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _mouseInside = false;
        if (_hover != -1) { _hover = -1; HoverChanged?.Invoke(null); }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsXButton1Pressed) { UpRequested?.Invoke(); e.Handled = true; }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var p = e.GetPosition(this);
        int i = SpaceTreemapLayout.HitTest(_tiles, p.X, p.Y);
        if (i < 0) return;
        var t = _tiles[i];
        if (e.InitialPressMouseButton == MouseButton.Left)
        {
            if (ZoomTarget(t) is { } f) ZoomRequested?.Invoke(f);
            e.Handled = true;
        }
        else if (e.InitialPressMouseButton == MouseButton.Right)
        {
            ItemContextRequested?.Invoke(t.Node);
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Back or Key.BrowserBack || (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt))
        {
            UpRequested?.Invoke();
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Delta.Y > 0) UpRequested?.Invoke();
        else if (e.Delta.Y < 0 && _hover >= 0 && _hover < _tiles.Count && _root != null)
        {
            // Desce um nível em direção ao item sob o mouse.
            for (var n = _tiles[_hover].Node; n != null; n = n.Parent)
                if (n.Parent == _root) { if (n.IsFolder) ZoomRequested?.Invoke(n); break; }
        }
        e.Handled = true;
    }
}
