using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Win32;

namespace PhantomOverlay;

/// <summary>App do catálogo "Instalar apps" (pós-formatação), instalado pelo winget (Windows) ou pelo Flatpak (Linux).</summary>
public sealed class InstallableApp : INotifyPropertyChanged
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string WingetId { get; init; } = "";
    /// <summary>Começo do nome em "Aplicativos instalados" (Painel de Controle), para saber se já está instalado.</summary>
    public string DisplayPrefix { get; init; } = "";
    public bool PreSelect { get; init; } = true;
    /// <summary>Linux: ID no Flathub (null = não existe lá; o app não aparece no Linux).</summary>
    public string? FlatpakId { get; init; }
    /// <summary>Linux: comandos que indicam o app já instalado pelo pacote da distribuição (ex.: steam, vlc).</summary>
    public string[] LinuxCommands { get; init; } = Array.Empty<string>();

    private bool _selected, _installed;
    private string _status = "";

    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public bool Installed
    {
        get => _installed;
        set { Set(ref _installed, value); OnChanged(nameof(CanSelect)); }
    }
    public bool CanSelect => !Installed;
    public string Status { get => _status; set => Set(ref _status, value); }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    private void Set<T>(ref T field, T value, [CallerMemberName] string? p = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnChanged(p);
    }
}

/// <summary>
/// Catálogo de apps essenciais e instalação silenciosa pelo winget (Gerenciador de Pacotes do Windows), que baixa
/// sempre a versão oficial mais recente do site do fabricante e confere o hash do instalador.
/// </summary>
public static class AppInstaller
{
    /// <summary>Catálogo do sistema atual: no Linux, só os apps que existem no Flathub.</summary>
    public static List<InstallableApp> Catalog() =>
        OperatingSystem.IsLinux() ? FullCatalog().Where(a => a.FlatpakId != null).ToList() : FullCatalog();

    // IDs do Flathub conferidos com "flatpak remote-info flathub <id>". Lightshot, 7-Zip e WinRAR não existem lá.
    private static List<InstallableApp> FullCatalog() => new()
    {
        new() { Name = "Steam", Description = L.T("Loja e biblioteca de jogos da Valve."), WingetId = "Valve.Steam", DisplayPrefix = "Steam",
                FlatpakId = "com.valvesoftware.Steam", LinuxCommands = new[] { "steam" } },
        new() { Name = "Google Chrome", Description = L.T("Navegador do Google."), WingetId = "Google.Chrome", DisplayPrefix = "Google Chrome",
                FlatpakId = "com.google.Chrome", LinuxCommands = new[] { "google-chrome", "google-chrome-stable" } },
        new() { Name = "Discord", Description = L.T("Chat de voz e texto para jogar com os amigos."), WingetId = "Discord.Discord", DisplayPrefix = "Discord",
                FlatpakId = "com.discordapp.Discord", LinuxCommands = new[] { "discord" } },
        new() { Name = "Lightshot", Description = L.T("Captura de tela rápida com a tecla Print Screen."), WingetId = "Skillbrains.Lightshot", DisplayPrefix = "Lightshot" },
        new() { Name = "7-Zip", Description = L.T("Compactador gratuito (zip, rar, 7z). Abre e cria arquivos compactados."), WingetId = "7zip.7zip", DisplayPrefix = "7-Zip" },
        new() { Name = "WinRAR", Description = L.T("Compactador clássico (pago após o teste). Escolha ele ou o 7-Zip."), WingetId = "RARLab.WinRAR", DisplayPrefix = "WinRAR", PreSelect = false },
        new() { Name = "VLC", Description = L.T("Player de vídeo e música que abre qualquer formato."), WingetId = "VideoLAN.VLC", DisplayPrefix = "VLC media player",
                FlatpakId = "org.videolan.VLC", LinuxCommands = new[] { "vlc" } },
    };

    public static string WingetPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");

    public static bool WingetAvailable => File.Exists(WingetPath);

    /// <summary>Nomes em "Aplicativos instalados" (máquina 64/32 bits e usuário atual).</summary>
    public static HashSet<string> InstalledNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32),
                                             (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(path);
                if (root == null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(sub);
                    if (k?.GetValue("DisplayName") is string n && !string.IsNullOrWhiteSpace(n)) names.Add(n.Trim());
                }
            }
            catch { }
        }
        return names;
    }

    public static void RefreshInstalled(IEnumerable<InstallableApp> apps) => ApplyInstalled(apps, ProbeInstalled(apps));

    /// <summary>
    /// Quais apps do catálogo já estão instalados (pelo nome). Pode rodar fora da thread da tela (no Linux chama o
    /// flatpak, que leva alguns segundos); depois aplique com <see cref="ApplyInstalled"/> na thread da tela.
    /// </summary>
    public static HashSet<string> ProbeInstalled(IEnumerable<InstallableApp> apps)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            var ids = FlatpakApps();
            foreach (var a in apps)
                if ((a.FlatpakId != null && ids.Contains(a.FlatpakId)) || a.LinuxCommands.Any(c => LinuxCmd.Which(c) != null)) done.Add(a.Name);
            return done;
        }
        var names = InstalledNames();
        foreach (var a in apps)
            if (names.Any(n => n.StartsWith(a.DisplayPrefix, StringComparison.OrdinalIgnoreCase))) done.Add(a.Name);
        return done;
    }

    public static void ApplyInstalled(IEnumerable<InstallableApp> apps, HashSet<string> installed)
    {
        foreach (var a in apps)
        {
            a.Installed = installed.Contains(a.Name);
            if (a.Installed) a.Selected = false;
        }
    }

    // ---------------------------------------------------------------- Linux (Flatpak)

    public const string FlathubRepo = "https://dl.flathub.org/repo/flathub.flatpakrepo";

    public static bool FlatpakAvailable => OperatingSystem.IsLinux() && LinuxCmd.Which("flatpak") != null;

    /// <summary>Apps Flatpak instalados (do usuário e do sistema).</summary>
    public static HashSet<string> FlatpakApps()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (LinuxCmd.Which("flatpak") is not { } fp) return ids;
        try
        {
            var (code, o, _) = LinuxCmd.Run(fp, new[] { "list", "--app", "--columns=application" }, 15000);
            if (code == 0)
                foreach (var line in o.Split('\n'))
                    if (line.Trim() is { Length: > 0 } id && id.Contains('.')) ids.Add(id);
        }
        catch { }
        return ids;
    }

    /// <summary>
    /// Linux: instala do Flathub só para o usuário (--user: sem senha de administrador). Antes, adiciona o Flathub
    /// à instalação do usuário se ainda não estiver (muitas distribuições só o configuram no sistema).
    /// </summary>
    private static async Task<(bool Ok, string Message)> InstallFlatpakAsync(InstallableApp app, CancellationToken ct)
    {
        string fp = LinuxCmd.Which("flatpak") ?? throw new InvalidOperationException(L.T("O Flatpak não está instalado."));
        var (rc, _, rerr) = await LinuxCmd.RunAsync(fp, new[] { "remote-add", "--user", "--if-not-exists", "flathub", FlathubRepo }, ct);
        if (rc != 0) return (false, L.F("Não foi possível adicionar o Flathub: {0}", LinuxCmd.LastLine(rerr)));
        var (code, o, e) = await LinuxCmd.RunAsync(fp, new[] { "install", "--user", "-y", "--noninteractive", "flathub", app.FlatpakId! }, ct);
        if (code == 0) return (true, L.T("Instalado."));
        string msg = LinuxCmd.LastLine(e);
        if (msg.Length == 0) msg = LinuxCmd.LastLine(o);
        return (false, L.F("Falhou (código {0}). {1}", code, msg).Trim());
    }

    /// <summary>Instala um app em silêncio. Retorna (ok, mensagem curta).</summary>
    public static async Task<(bool Ok, string Message)> InstallAsync(InstallableApp app, CancellationToken ct, bool upgrade = false)
    {
        if (OperatingSystem.IsLinux()) return await InstallFlatpakAsync(app, ct);
        var psi = new ProcessStartInfo(WingetPath,
            $"{(upgrade ? "upgrade" : "install")} --id {app.WingetId} -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.T("Não foi possível iniciar o winget."));
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        string output = await outTask + await errTask;

        return p.ExitCode switch
        {
            0 => (true, L.T("Instalado.")),
            unchecked((int)0x8A15002B) or unchecked((int)0x8A150061) => (true, L.T("Já estava instalado.")),
            unchecked((int)0x8A150014) => (false, L.T("Pacote não encontrado no winget.")),
            unchecked((int)0x8A150008) => (false, L.T("Falha no download: confira a internet e tente de novo.")),
            _ => (false, L.F("Falhou (código 0x{0:X8}). {1}", p.ExitCode, LastLine(output)).Trim()),
        };
    }

    /// <summary>Última linha útil da saída do winget (sem as barras de progresso).</summary>
    private static string LastLine(string output) =>
        output.Split('\n', '\r').Select(l => l.Trim())
              .LastOrDefault(l => l.Length > 3 && !l.All(c => "-\\|/█▒ ".Contains(c)) && !l.Contains("KB /") && !l.Contains("MB /")) ?? "";
}
