using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhantomOverlay.Services;

/// <summary>Release publicada no GitHub.</summary>
public sealed record ReleaseInfo(string Version, string Tag, string PageUrl, string Notes,
                                 string? InstallerUrl, long InstallerSize, string? InstallerName, string? ChecksumsUrl);

/// <summary>
/// Atualização pelo GitHub Releases (mesmo fluxo do Attack Shark): uma consulta ao endpoint público "latest release"
/// do repositório, sem enviar nada sobre o usuário ou a máquina. Havendo versão nova, baixa o instalador anexado à release,
/// confere tamanho e SHA-256 (SHA256SUMS.txt da mesma release) e o roda com --silent --update: ele fecha o app, troca os
/// arquivos mantendo as configurações e abre a versão nova.
/// </summary>
public static class Updater
{
    public const string Repo = "Vitordotpy/PhantomOverlay";
    private const string ApiUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
    public const string ReleasesUrl = $"https://github.com/{Repo}/releases";
    private const long MaxInstallerBytes = 400L * 1024 * 1024;
    // Onde os downloads podem estar (o GitHub redireciona os anexos para a CDN dele).
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
    };

    public static string CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Nome do instalador desta plataforma na release, ex.: PhantomOverlay-Setup-win-x64.exe.</summary>
    public static string InstallerAssetName
    {
        get
        {
            string arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.X86 => "x86", Architecture.Arm64 => "arm64", _ => "x64",
            };
            return OperatingSystem.IsWindows() ? $"PhantomOverlay-Setup-win-{arch}.exe" : $"PhantomOverlay-Setup-linux-{arch}";
        }
    }

    public static int[] ParseVersion(string text)
    {
        var nums = Regex.Matches(text ?? "", @"\d+").Select(m => int.Parse(m.Value)).Take(4).ToArray();
        return nums.Length > 0 ? nums : new[] { 0 };
    }

    public static bool IsNewer(string remote, string? local = null)
    {
        var a = ParseVersion(remote); var b = ParseVersion(local ?? CurrentVersion);
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            int x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    private static HttpClient NewClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PhantomOverlay-Updater", CurrentVersion));
        return c;
    }

    private static string Flat(string s) => Regex.Replace(s, @"[\s._-]+", "").ToLowerInvariant();

    /// <summary>A release mais nova publicada. Lança exceção com mensagem amigável se não conseguir consultar.</summary>
    public static async Task<ReleaseInfo> LatestAsync(CancellationToken ct = default)
    {
        using var http = NewClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException(L.F("Não consegui consultar o GitHub: {0}", ex.Message)); }
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException(L.T("Nenhuma versão publicada ainda."));
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (tag.Length == 0) throw new InvalidOperationException(L.T("Nenhuma versão publicada ainda."));

        // O GitHub renomeia anexos ("Instalar X.exe" vira "Instalar.X.exe"): compara sem separadores.
        string wanted = Flat(InstallerAssetName);
        string? url = null, name = null, sums = null; long size = 0;
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                string n = a.GetProperty("name").GetString() ?? "";
                if (Flat(n) == wanted)
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    name = n;
                }
                else if (n.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    sums = a.GetProperty("browser_download_url").GetString();
            }

        return new ReleaseInfo(
            string.Join('.', ParseVersion(tag)), tag,
            root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesUrl : ReleasesUrl,
            (root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "").Trim(),
            url, size, name, sums);
    }

    /// <summary>A release mais nova se for mais nova que esta cópia; senão null.</summary>
    public static async Task<ReleaseInfo?> CheckAsync(CancellationToken ct = default)
    {
        var r = await LatestAsync(ct);
        return IsNewer(r.Version) ? r : null;
    }

    /// <summary>Instalado pelo instalador (atualiza sozinho) ou rodando de uma pasta qualquer/IDE (só avisa).</summary>
    public static bool IsInstalled =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "install.json"));

    public static bool CanSelfUpdate(ReleaseInfo r) => r.InstallerUrl != null && IsInstalled;

    private static void CheckHost(string url)
    {
        var u = new Uri(url);
        if (u.Scheme != Uri.UriSchemeHttps || !AllowedHosts.Contains(u.Host))
            throw new InvalidOperationException(L.F("Endereço de download inesperado: {0}", u.Host));
    }

    /// <summary>Baixa o instalador para uma pasta temporária e confere tamanho e SHA-256. progress(baixado, total).</summary>
    public static async Task<string> DownloadAsync(ReleaseInfo r, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        if (r.InstallerUrl == null) throw new InvalidOperationException(L.T("Esta versão não tem o instalador anexado."));
        CheckHost(r.InstallerUrl);

        using var http = NewClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        string dir = Path.Combine(Path.GetTempPath(), "phantomoverlay-update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, r.InstallerName ?? InstallerAssetName);

        using (var resp = await http.GetAsync(r.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            if (resp.RequestMessage?.RequestUri is { } final && !AllowedHosts.Contains(final.Host))
                throw new InvalidOperationException(L.F("Download redirecionado para um endereço inesperado: {0}", final.Host));
            long total = resp.Content.Headers.ContentLength ?? r.InstallerSize;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(path);
            var buf = new byte[256 * 1024];
            long done = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                done += n;
                if (done > MaxInstallerBytes) throw new InvalidOperationException(L.T("Download maior que o esperado; cancelado."));
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                progress?.Invoke(done, total);
            }
        }

        if (r.InstallerSize > 0 && new FileInfo(path).Length != r.InstallerSize)
            throw new InvalidOperationException(L.T("O download veio incompleto. Tente de novo."));

        // SHA-256 publicado na mesma release (gerado pelo GitHub Actions).
        if (r.ChecksumsUrl != null)
        {
            CheckHost(r.ChecksumsUrl);
            string sums = await http.GetStringAsync(r.ChecksumsUrl, ct);
            string? expected = sums.Split('\n')
                .Select(l => l.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length == 2 && Flat(p[1].TrimStart('*')) == Flat(r.InstallerName ?? InstallerAssetName))
                .Select(p => p[0].ToLowerInvariant()).FirstOrDefault();
            if (expected != null)
            {
                await using var fs = File.OpenRead(path);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                if (actual != expected) throw new InvalidOperationException(L.T("O arquivo baixado não confere com o publicado (SHA-256). Cancelado."));
            }
        }

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>Roda o instalador baixado; ele fecha este app, atualiza e abre a versão nova.</summary>
    public static void RunInstaller(string path)
    {
        var psi = new ProcessStartInfo(path, $"--silent --update --pid {Environment.ProcessId}")
        {
            UseShellExecute = OperatingSystem.IsWindows(), // no Windows pode pedir elevação (UAC)
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        Process.Start(psi);
    }

    public static void OpenReleasePage(ReleaseInfo? r = null) => Dialogs.OpenUrl(r?.PageUrl ?? ReleasesUrl);
}
