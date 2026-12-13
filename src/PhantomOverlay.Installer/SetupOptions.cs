namespace PhantomOverlay.Installer;

/// <summary>Opções da linha de comando.</summary>
public sealed class SetupOptions
{
    public bool Silent { get; set; }
    public bool Update { get; set; }
    public bool Uninstall { get; set; }
    public int? Pid { get; set; }
    public string? Dir { get; set; }
    public bool NoDesktop { get; set; }
    public bool NoLaunch { get; set; }
    public bool PurgeData { get; set; }
    public bool DryRun { get; set; }
    public bool Help { get; set; }
    /// <summary>Interno: esta cópia já foi movida para a pasta temporária (não repetir).</summary>
    public bool Relocated { get; set; }
    /// <summary>Desenvolvimento: salva a janela em PNG e sai (--screenshot arquivo.png [pagina]).</summary>
    public string? Screenshot { get; set; }
    public string? ScreenshotPage { get; set; }
    public string? Error { get; set; }

    /// <summary>Os argumentos originais (para repassar ao relançar).</summary>
    public string[] Raw { get; private set; } = Array.Empty<string>();

    public static SetupOptions Parse(string[] args)
    {
        var o = new SetupOptions { Raw = args };
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string key = a.Length == 2 && a[0] == '/' ? "--" + a[1..] : a; // aceita /S e /? como atalhos
            switch (key.ToLowerInvariant())
            {
                case "--silent": case "-s": case "--s": case "--quiet": o.Silent = true; break;
                case "--update": o.Update = true; break;
                case "--uninstall": o.Uninstall = true; break;
                case "--no-desktop": o.NoDesktop = true; break;
                case "--no-launch": o.NoLaunch = true; break;
                case "--purge-data": o.PurgeData = true; break;
                case "--dry-run": o.DryRun = true; break;
                case "--relocated": o.Relocated = true; break;
                case "--help": case "-h": case "-?": case "--?": o.Help = true; break;
                case "--pid":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int pid) && pid > 0) { o.Pid = pid; i++; }
                    else o.Error = "--pid precisa de um número de processo.";
                    break;
                case "--dir":
                    if (i + 1 < args.Length && args[i + 1].Length > 0) { o.Dir = args[++i]; }
                    else o.Error = "--dir precisa de uma pasta.";
                    break;
                case "--screenshot":
                    if (i + 1 < args.Length) { o.Screenshot = args[++i]; }
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) o.ScreenshotPage = args[++i];
                    break;
                default:
                    if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase)) o.Dir = a[6..];
                    else if (a.StartsWith("--pid=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a[6..], out int p2)) o.Pid = p2;
                    else o.Error = $"Opção desconhecida: {a}";
                    break;
            }
        }
        if (o.Dir != null)
        {
            try { o.Dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(o.Dir.Trim().Trim('"'))); }
            catch (Exception ex) { o.Error = $"Pasta inválida em --dir: {ex.Message}"; }
        }
        return o;
    }

    public static string HelpText(string version) =>
        $"""
        PhantomOverlay-Setup {version} - instalador do PhantomOverlay

        Uso: {(OperatingSystem.IsWindows() ? "PhantomOverlay-Setup-win-x64.exe" : "./PhantomOverlay-Setup-linux-x64")} [opções]

        Sem opções abre o assistente de instalação.

          --silent         Sem janela. O registro vai para {LogFile.DefaultPath}
          --update         Atualização: usa a pasta já instalada e mantém o atalho da área de
                           trabalho como está (é o que o app usa ao se atualizar).
          --pid N          Espera o processo N (o app antigo) fechar antes de trocar os arquivos
                           (até 30 s; depois fecha à força o PhantomOverlay da pasta instalada).
          --dir PASTA      Pasta de instalação. Padrão: {Platform.DefaultInstallDir}
          --no-desktop     Não cria o atalho na área de trabalho.
          --no-launch      Não abre o PhantomOverlay ao terminar.
          --uninstall      Desinstala (com --silent, sem perguntar nada).
          --purge-data     Com --uninstall --silent: apaga também as configurações do usuário.
          --dry-run        Só mostra o que seria feito e confere o pacote embutido; não muda nada.
          --help           Esta ajuda.

        Configurações do usuário ({Platform.UserDataDir}) nunca são tocadas na instalação/atualização.
        Códigos de saída: 0 = ok, 1 = falhou, 2 = opção inválida, 3 = payload ausente.
        """;
}
