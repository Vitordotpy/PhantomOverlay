using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Space;

/// <summary>Opções da varredura.</summary>
public sealed class SpaceScanOptions
{
    /// <summary>Arquivos menores que isto são somados no nó "&lt;arquivos menores&gt;" da pasta (memória limitada).</summary>
    public long SmallFileThreshold { get; set; } = 256 * 1024;
    /// <summary>Pastas lidas ao mesmo tempo.</summary>
    public int Parallelism { get; set; } = Math.Clamp(Environment.ProcessorCount, 2, 8);
    /// <summary>Tamanho do cluster para o "tamanho no disco"; 0 = descobrir pela unidade.</summary>
    public long ClusterSize { get; set; }
    /// <summary>Linux: não entrar em outros sistemas de arquivos montados dentro da pasta (como du -x).</summary>
    public bool StayOnFileSystem { get; set; } = true;

    /// <summary>Limite sugerido: raiz de unidade junta mais (1 MB), pasta comum menos (64 KB).</summary>
    public static long SuggestedThreshold(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            bool isRoot = root != null && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            if (!OperatingSystem.IsWindows() && SpaceDrives.IsMountPoint(full)) isRoot = true;
            return isRoot ? 1024 * 1024 : 64 * 1024;
        }
        catch { return 256 * 1024; }
    }
}

/// <summary>Retrato do andamento da varredura.</summary>
public readonly record struct SpaceScanProgress(long Files, long Folders, long Bytes, long Errors, string CurrentPath, TimeSpan Elapsed, bool Running);

/// <summary>
/// Varredura paralela de uma pasta para a árvore de espaço.
///
/// Estratégia: cada pasta é lida uma vez, sem recursão do .NET (RecurseSubdirectories = false), por um
/// FileSystemEnumerator próprio que processa as entradas dentro de ShouldIncludeEntry (nenhum FileInfo, nenhuma string
/// para arquivos pequenos). As subpastas encontradas entram numa pilha compartilhada consumida por N threads
/// (Parallelism), o que dá paralelismo limitado e percorre em profundidade (memória da fila pequena).
/// Ao terminar uma pasta, os bytes/arquivos diretos dela são somados (Interlocked) nela e em todos os ancestrais
/// até a raiz da varredura: a árvore parcial é sempre coerente para desenhar ao vivo.
/// Pastas que são ponto de reparse (junções, links simbólicos, pastas montadas) não são seguidas.
/// </summary>
public sealed class SpaceScanner
{
    private readonly string _rootPath;
    private readonly SpaceScanOptions _opt;
    private readonly long _cluster;
    private readonly HashSet<string>? _otherMounts;
    private long _filesScanned, _foldersScanned, _bytesScanned, _errors;
    private volatile string _current = "";
    private readonly Stopwatch _sw = new();
    private volatile bool _running;

    /// <param name="path">Pasta ou raiz de unidade.</param>
    /// <param name="options">Opções (null = padrão).</param>
    /// <param name="attachTo">
    /// Para escanear de novo uma subpasta: o nó antigo. A raiz nova ganha o mesmo nome e pai (o caminho completo
    /// continua certo), mas só entra na árvore em <see cref="SpliceInto"/>.
    /// </param>
    public SpaceScanner(string path, SpaceScanOptions? options = null, SpaceNode? attachTo = null)
    {
        _opt = options ?? new SpaceScanOptions();
        _rootPath = attachTo != null ? path : Path.GetFullPath(path);
        Root = attachTo != null
            ? new SpaceNode(attachTo.Name, SpaceKind.Folder, attachTo.Parent)
            : new SpaceNode(_rootPath, SpaceKind.Folder, null);
        Replaces = attachTo;
        _cluster = _opt.ClusterSize > 0 ? _opt.ClusterSize : SpaceDrives.ClusterSize(_rootPath);
        if (!OperatingSystem.IsWindows() && _opt.StayOnFileSystem)
        {
            var mounts = SpaceDrives.MountPoints();
            string me = _rootPath.TrimEnd('/');
            mounts.RemoveWhere(m => m.TrimEnd('/') == me || m == "/");
            _otherMounts = mounts.Count > 0 ? mounts : null;
        }
    }

    public SpaceNode Root { get; }
    /// <summary>Nó que esta varredura substitui (escanear de novo uma pasta), ou null.</summary>
    public SpaceNode? Replaces { get; }
    public string RootPath => _rootPath;
    public bool IsRunning => _running;
    public bool Completed { get; private set; }
    public bool Canceled { get; private set; }
    public TimeSpan Elapsed => _sw.Elapsed;
    public long ClusterSize => _cluster;

    public SpaceScanProgress Progress => new(
        Interlocked.Read(ref _filesScanned), Interlocked.Read(ref _foldersScanned), Interlocked.Read(ref _bytesScanned),
        Interlocked.Read(ref _errors), _current, _sw.Elapsed, _running);

    /// <summary>Roda a varredura em threads próprias; termina quando acabar ou for cancelada.</summary>
    public Task RunAsync(CancellationToken ct = default)
        => Task.Factory.StartNew(() => Run(ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Varredura síncrona (bloqueia a thread que chamou).</summary>
    public void Run(CancellationToken ct = default)
    {
        _running = true;
        _sw.Restart();
        try
        {
            var stack = new ConcurrentStack<(SpaceNode Node, string Path)>();
            long pending = 1;
            stack.Push((Root, _rootPath));
            using var signal = new SemaphoreSlim(1);
            int workers = Math.Max(1, _opt.Parallelism);

            void Worker()
            {
                var buffer = new List<(SpaceNode, string)>();
                while (true)
                {
                    if (ct.IsCancellationRequested) { signal.Release(workers); return; }
                    if (Interlocked.Read(ref pending) == 0) { signal.Release(workers); return; }
                    if (!stack.TryPop(out var item))
                    {
                        // Fila vazia mas pastas em leitura podem trazer mais: espera um sinal (ou um instante).
                        signal.Wait(5);
                        continue;
                    }
                    buffer.Clear();
                    ReadFolder(item.Node, item.Path, buffer);
                    if (buffer.Count > 0)
                    {
                        Interlocked.Add(ref pending, buffer.Count);
                        // Empilha ao contrário para a primeira subpasta sair primeiro (ordem natural).
                        for (int i = buffer.Count - 1; i >= 0; i--) stack.Push(buffer[i]);
                        signal.Release(Math.Min(buffer.Count, workers));
                    }
                    if (Interlocked.Decrement(ref pending) == 0) { signal.Release(workers); return; }
                }
            }

            var threads = new Thread[workers];
            for (int i = 0; i < workers; i++)
            {
                threads[i] = new Thread(Worker) { IsBackground = true, Name = "SpaceScan" + i, Priority = ThreadPriority.BelowNormal };
                threads[i].Start();
            }
            foreach (var t in threads) t.Join();

            Canceled = ct.IsCancellationRequested;
            Completed = !Canceled;
            FinalizeTree(Root);
        }
        finally
        {
            _sw.Stop();
            _running = false;
            _current = "";
        }
    }

    private static readonly EnumerationOptions EnumOptions = new()
    {
        RecurseSubdirectories = false,
        // Erros de acesso caem em ContinueOnError (que sempre continua) para serem contados; o efeito é o de IgnoreInaccessible.
        IgnoreInaccessible = false,
        // Nada é pulado pelos atributos (ocultos e de sistema também ocupam espaço); pontos de reparse são tratados
        // à mão: pastas não são seguidas, arquivos de nuvem contam o tamanho mas não ocupam disco.
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
    };

    private void ReadFolder(SpaceNode node, string path, List<(SpaceNode, string)> subdirs)
    {
        _current = path;
        var reader = new FolderReader(path, this, node);
        try
        {
            while (reader.MoveNext()) { }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _errors);
        }
        finally
        {
            reader.Dispose();
        }
        if (reader.Error) Interlocked.Increment(ref _errors);

        // Monta os filhos: pastas, arquivos grandes e o agregado dos pequenos.
        int count = reader.Folders.Count + reader.BigFiles.Count + (reader.SmallCount > 0 ? 1 : 0);
        var kids = count == 0 ? Array.Empty<SpaceNode>() : new SpaceNode[count];
        int k = 0;
        foreach (var f in reader.Folders) kids[k++] = f;
        foreach (var f in reader.BigFiles) kids[k++] = f;
        if (reader.SmallCount == 1)
        {
            var one = new SpaceNode(reader.FirstSmallName!, SpaceKind.File, node)
            { _size = reader.SmallBytes, _alloc = reader.SmallAlloc, _files = 1, Group = reader.FirstSmallGroup };
            kids[k++] = one;
        }
        else if (reader.SmallCount > 1)
        {
            var agg = new SpaceNode(L.T(SpaceNode.SmallFilesName), SpaceKind.SmallFiles, node)
            { _size = reader.SmallBytes, _alloc = reader.SmallAlloc, _files = reader.SmallCount, Group = reader.DominantSmallGroup() };
            kids[k++] = agg;
        }
        Volatile.Write(ref node._children, kids);

        // Soma os diretos da pasta nela e nos ancestrais (até a raiz desta varredura).
        long bytes = reader.BigBytes + reader.SmallBytes, alloc = reader.BigAlloc + reader.SmallAlloc;
        long files = reader.BigFiles.Count + reader.SmallCount, folders = reader.Folders.Count;
        for (var n = node; n != null; n = n == Root ? null : n.Parent)
        {
            if (bytes != 0) Interlocked.Add(ref n._size, bytes);
            if (alloc != 0) Interlocked.Add(ref n._alloc, alloc);
            if (files != 0) Interlocked.Add(ref n._files, files);
            if (folders != 0) Interlocked.Add(ref n._folders, folders);
        }
        Interlocked.Add(ref _filesScanned, files);
        Interlocked.Increment(ref _foldersScanned);
        Interlocked.Add(ref _bytesScanned, bytes);

        foreach (var f in reader.Folders)
        {
            string sub = Path.Join(path, f.Name);
            if (_otherMounts != null && _otherMounts.Contains(sub)) continue; // outro sistema de arquivos (Linux)
            subdirs.Add((f, sub));
        }
    }

    /// <summary>Lê uma pasta processando cada entrada sem criar objetos para os arquivos pequenos.</summary>
    private sealed class FolderReader : FileSystemEnumerator<byte>
    {
        private const FileAttributes CloudOnly = (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */ |
                                                 (FileAttributes)0x40000 /* RECALL_ON_OPEN */ | FileAttributes.Offline;
        private readonly SpaceScanner _s;
        private readonly SpaceNode _parent;
        private long[]? _groupBytes;

        public readonly List<SpaceNode> Folders = new();
        public readonly List<SpaceNode> BigFiles = new();
        public long BigBytes, BigAlloc, SmallBytes, SmallAlloc, SmallCount;
        public string? FirstSmallName;
        public SpaceGroup FirstSmallGroup;
        public bool Error;

        public FolderReader(string dir, SpaceScanner s, SpaceNode parent) : base(dir, EnumOptions)
        {
            _s = s;
            _parent = parent;
        }

        protected override bool ContinueOnError(int error)
        {
            Error = true;
            return true;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry e)
        {
            var attr = e.Attributes;
            if (e.IsDirectory)
            {
                if ((attr & FileAttributes.ReparsePoint) == 0)
                    Folders.Add(new SpaceNode(e.FileName.ToString(), SpaceKind.Folder, _parent));
                return false;
            }

            long len = e.Length;
            if ((attr & FileAttributes.ReparsePoint) != 0)
            {
                // Linux/macOS: link simbólico de arquivo não ocupa o tamanho do alvo. Windows: links simbólicos já
                // vêm com 0; arquivos de nuvem/deduplicados mantêm o tamanho lógico.
                if (!OperatingSystem.IsWindows()) return false;
            }
            long alloc = (attr & CloudOnly) != 0 ? 0 : RoundUp(len, _s._cluster);
            var group = SpaceTypes.Classify(e.FileName);

            if (len >= _s._opt.SmallFileThreshold)
            {
                BigFiles.Add(new SpaceNode(e.FileName.ToString(), SpaceKind.File, _parent)
                { _size = len, _alloc = alloc, _files = 1, Group = group });
                BigBytes += len;
                BigAlloc += alloc;
            }
            else
            {
                if (SmallCount == 0) { FirstSmallName = e.FileName.ToString(); FirstSmallGroup = group; }
                else if (SmallCount == 1) FirstSmallName = null; // virou agregado: o nome não importa mais
                SmallCount++;
                SmallBytes += len;
                SmallAlloc += alloc;
                (_groupBytes ??= new long[8])[(int)group] += len;
            }
            return false;
        }

        protected override byte TransformEntry(ref FileSystemEntry entry) => 0;

        public SpaceGroup DominantSmallGroup()
        {
            if (_groupBytes == null) return SpaceGroup.Other;
            int best = 0;
            for (int i = 1; i < _groupBytes.Length; i++) if (_groupBytes[i] > _groupBytes[best]) best = i;
            return (SpaceGroup)best;
        }

        private static long RoundUp(long len, long cluster)
            => len <= 0 || cluster <= 1 ? len : (len + cluster - 1) / cluster * cluster;
    }

    /// <summary>Ordena os filhos de cada pasta do maior para o menor (arrays novos: leitores concorrentes veem o antigo ou o novo).</summary>
    private static void FinalizeTree(SpaceNode root)
    {
        var folders = new List<SpaceNode>();
        var stack = new Stack<SpaceNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            folders.Add(n);
            foreach (var c in n.Children) if (c.IsFolder) stack.Push(c);
        }
        Parallel.ForEach(folders, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) }, n =>
        {
            var kids = n.Children;
            if (kids.Length > 1) Volatile.Write(ref n._children, n.SortedChildren());
        });
    }

    /// <summary>
    /// Escanear de novo uma pasta: troca o nó antigo pela raiz nova na árvore e corrige os totais dos ancestrais.
    /// Chamar na thread da interface, com a varredura terminada. Retorna o nó que ficou na árvore.
    /// </summary>
    public SpaceNode SpliceInto()
    {
        var old = Replaces;
        if (old?.Parent is not { } parent) return Root;
        var kids = parent.Children;
        int idx = Array.IndexOf(kids, old);
        if (idx < 0) return Root;
        var copy = (SpaceNode[])kids.Clone();
        copy[idx] = Root;
        Volatile.Write(ref parent._children, copy);
        long dSize = Root.Size - old.Size, dAlloc = Root.Allocated - old.Allocated,
             dFiles = Root.Files - old.Files, dFolders = Root.Folders - old.Folders;
        for (var n = parent; n != null; n = n.Parent)
        {
            Interlocked.Add(ref n._size, dSize);
            Interlocked.Add(ref n._alloc, dAlloc);
            Interlocked.Add(ref n._files, dFiles);
            Interlocked.Add(ref n._folders, dFolders);
        }
        // Reordena os irmãos (o tamanho mudou).
        Volatile.Write(ref parent._children, parent.SortedChildren());
        return Root;
    }
}
