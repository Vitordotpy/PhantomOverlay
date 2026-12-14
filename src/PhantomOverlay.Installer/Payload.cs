using System.IO.Compression;

namespace PhantomOverlay.Installer;

/// <summary>O app publicado, embutido no instalador como recurso "payload.zip" (veja o .csproj).</summary>
public static class Payload
{
    private const string ResourceName = "payload.zip";

    public static string MissingMessage =>
        L.T("payload ausente: este instalador foi compilado sem o PhantomOverlay embutido. Gere-o com publicar.bat / publicar.sh (ou baixe o instalador da página de releases).");

    public static bool Exists =>
        typeof(Payload).Assembly.GetManifestResourceInfo(ResourceName) != null;

    public static Stream Open() =>
        typeof(Payload).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InstallException(MissingMessage);

    /// <summary>Tamanho do zip embutido (bytes), 0 se ausente.</summary>
    public static long CompressedSize
    {
        get
        {
            try { using var s = typeof(Payload).Assembly.GetManifestResourceStream(ResourceName); return s?.Length ?? 0; }
            catch { return 0; }
        }
    }

    /// <summary>Confere o pacote: quantos arquivos, tamanho descompactado e se o executável do app está nele.</summary>
    public static (int Files, long Bytes, bool HasApp) Inspect()
    {
        using var s = Open();
        using var zip = new ZipArchive(s, ZipArchiveMode.Read);
        int files = 0; long bytes = 0; bool hasApp = false;
        foreach (var e in zip.Entries)
        {
            if (string.IsNullOrEmpty(e.Name)) continue;
            files++; bytes += e.Length;
            if (e.FullName.Replace('\\', '/').Equals(Platform.AppExeName, StringComparison.OrdinalIgnoreCase)) hasApp = true;
        }
        return (files, bytes, hasApp);
    }

    /// <summary>Extrai tudo para dest (que deve existir e estar vazia). progress(feitos, total).</summary>
    public static void ExtractTo(string dest, Action<int, int>? progress = null)
    {
        string root = Platform.Normalize(dest) + Path.DirectorySeparatorChar;
        using var s = Open();
        using var zip = new ZipArchive(s, ZipArchiveMode.Read);
        var entries = zip.Entries.ToList();
        int done = 0;
        foreach (var e in entries)
        {
            string rel = e.FullName.Replace('\\', '/').TrimStart('/');
            string full = Path.GetFullPath(Path.Combine(dest, rel.Replace('/', Path.DirectorySeparatorChar)));
            // Zip Slip: nada pode sair da pasta de destino.
            if (!full.StartsWith(root, Platform.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InstallException(L.F("Pacote inválido (caminho fora da pasta): {0}", e.FullName));
            if (rel.EndsWith('/') || e.Name.Length == 0)
                Directory.CreateDirectory(full);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                e.ExtractToFile(full, overwrite: true);
            }
            done++;
            if (done % 20 == 0 || done == entries.Count) progress?.Invoke(done, entries.Count);
        }
    }
}

/// <summary>Erro esperado, com mensagem para o usuário.</summary>
public sealed class InstallException(string message) : Exception(message);
