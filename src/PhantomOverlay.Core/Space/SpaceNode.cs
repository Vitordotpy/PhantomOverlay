namespace PhantomOverlay.Space;

/// <summary>Tipo de nó da árvore de espaço.</summary>
public enum SpaceKind : byte
{
    Folder,
    File,
    /// <summary>Arquivos pequenos de uma pasta somados num nó só ("&lt;arquivos menores&gt;"), para a memória não explodir.</summary>
    SmallFiles,
}

/// <summary>Grupo de tipo de arquivo (cor do mapa).</summary>
public enum SpaceGroup : byte
{
    Other,
    Video,
    Image,
    Audio,
    Archive,
    Binary,
    Document,
    Code,
}

/// <summary>
/// Nó da árvore de espaço: pasta, arquivo grande ou o agregado de arquivos pequenos de uma pasta.
/// Guarda só o nome (o caminho completo é montado subindo pelos pais), tamanhos em long e os filhos num array.
/// Durante a varredura os tamanhos crescem (Interlocked) e o array de filhos de uma pasta é publicado uma vez,
/// por isso a interface pode ler a árvore parcial a qualquer momento.
/// </summary>
public sealed class SpaceNode
{
    /// <summary>Nome do agregado de arquivos pequenos (traduzido com L.T ao criar o nó).</summary>
    public const string SmallFilesName = "<arquivos menores>";
    private static readonly SpaceNode[] Empty = Array.Empty<SpaceNode>();

    internal SpaceNode[]? _children;
    internal long _size, _alloc, _files, _folders;

    internal SpaceNode(string name, SpaceKind kind, SpaceNode? parent)
    {
        Name = name;
        Kind = kind;
        Parent = parent;
    }

    /// <summary>Nome do item; na raiz de uma varredura, o caminho completo.</summary>
    public string Name { get; }
    public SpaceKind Kind { get; }
    public SpaceGroup Group { get; internal set; }
    public SpaceNode? Parent { get; internal set; }

    /// <summary>Filhos (pastas, arquivos grandes e o agregado). Vazio enquanto a pasta não foi lida.</summary>
    public SpaceNode[] Children => Volatile.Read(ref _children) ?? Empty;
    /// <summary>A pasta já foi lida (os filhos são conhecidos; as subpastas podem ainda estar crescendo).</summary>
    public bool IsListed => Volatile.Read(ref _children) != null;

    /// <summary>Tamanho lógico em bytes (soma dos arquivos).</summary>
    public long Size => Interlocked.Read(ref _size);
    /// <summary>Tamanho ocupado no disco, aproximado (arredondado ao cluster; arquivos só na nuvem contam 0).</summary>
    public long Allocated => Interlocked.Read(ref _alloc);
    /// <summary>Quantidade de arquivos (recursiva).</summary>
    public long Files => Interlocked.Read(ref _files);
    /// <summary>Quantidade de subpastas (recursiva, sem contar a própria).</summary>
    public long Folders => Interlocked.Read(ref _folders);

    public bool IsFolder => Kind == SpaceKind.Folder;
    public bool IsRoot => Parent == null;

    public int Depth
    {
        get { int d = 0; for (var n = Parent; n != null; n = n.Parent) d++; return d; }
    }

    /// <summary>Caminho completo. Para o agregado de arquivos pequenos, o caminho da pasta dele.</summary>
    public string FullPath
    {
        get
        {
            if (Kind == SpaceKind.SmallFiles) return Parent?.FullPath ?? Name;
            if (Parent == null) return Name;
            var parts = new List<string>();
            var n = this;
            for (; n.Parent != null; n = n.Parent) parts.Add(n.Name);
            parts.Add(n.Name);
            parts.Reverse();
            return Path.Combine(parts.ToArray());
        }
    }

    /// <summary>Caminho da pasta que contém o item (ou a própria pasta, se for uma).</summary>
    public string FolderPath => Kind == SpaceKind.Folder ? FullPath : (Parent?.FullPath ?? FullPath);

    public bool IsAncestorOf(SpaceNode? n)
    {
        for (var p = n?.Parent; p != null; p = p.Parent) if (p == this) return true;
        return false;
    }

    /// <summary>Filhos ordenados do maior para o menor, a partir de um retrato dos tamanhos (seguro durante a varredura).</summary>
    public SpaceNode[] SortedChildren()
    {
        var kids = Children;
        if (kids.Length == 0) return kids;
        var sizes = new long[kids.Length];
        for (int i = 0; i < kids.Length; i++) sizes[i] = -kids[i].Size;
        var copy = (SpaceNode[])kids.Clone();
        Array.Sort(sizes, copy);
        return copy;
    }

    public override string ToString() => $"{Name} ({SpaceFormat.Size(Size)})";
}
