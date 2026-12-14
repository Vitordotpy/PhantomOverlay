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
    /// <summary>Idioma pedido em --lang (pt, en, es); null = configurações do app ou sistema.</summary>
    public string? Lang { get; set; }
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
                    else o.Error = L.T("--pid precisa de um número de processo.");
                    break;
                case "--dir":
                    if (i + 1 < args.Length && args[i + 1].Length > 0) { o.Dir = args[++i]; }
                    else o.Error = L.T("--dir precisa de uma pasta.");
                    break;
                case "--lang":
                    if (i + 1 < args.Length && L.IsKnown(args[i + 1].ToLowerInvariant())) { o.Lang = args[++i].ToLowerInvariant(); }
                    else o.Error = L.T("--lang precisa de pt, en ou es.");
                    break;
                case "--screenshot":
                    if (i + 1 < args.Length) { o.Screenshot = args[++i]; }
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) o.ScreenshotPage = args[++i];
                    break;
                default:
                    if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase)) o.Dir = a[6..];
                    else if (a.StartsWith("--pid=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a[6..], out int p2)) o.Pid = p2;
                    else if (a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase) && L.IsKnown(a[7..].ToLowerInvariant())) o.Lang = a[7..].ToLowerInvariant();
                    else o.Error = L.F("Opção desconhecida: {0}", a);
                    break;
            }
        }
        if (o.Dir != null)
        {
            try { o.Dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(o.Dir.Trim().Trim('"'))); }
            catch (Exception ex) { o.Error = L.F("Pasta inválida em --dir: {0}", ex.Message); }
        }
        return o;
    }

    /// <summary>Só o --lang (lido antes de tudo, para as próprias mensagens de erro das opções já saírem traduzidas).</summary>
    public static string? FindLang(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string? v = args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length ? args[i + 1]
                : args[i].StartsWith("--lang=", StringComparison.OrdinalIgnoreCase) ? args[i][7..] : null;
            if (v != null && L.IsKnown(v.ToLowerInvariant())) return v.ToLowerInvariant();
        }
        return null;
    }

    public static string HelpText(string version)
    {
        var sb = new System.Text.StringBuilder();
        void Line(string text = "") => sb.Append(text).Append('\n');
        void Opt(string name, string desc)
        {
            // Descrição quebrada em ~70 colunas, alinhada depois do nome da opção.
            const int col = 19, width = 92;
            var cur = new System.Text.StringBuilder("  " + name.PadRight(col - 3) + " ");
            foreach (var word in desc.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (cur.Length + word.Length > width && cur.Length > col)
                {
                    Line(cur.ToString().TrimEnd());
                    cur.Clear().Append(' ', col);
                }
                cur.Append(word).Append(' ');
            }
            Line(cur.ToString().TrimEnd());
        }

        Line(L.F("PhantomOverlay-Setup {0} - instalador do PhantomOverlay", version));
        Line();
        Line(L.F("Uso: {0} [opções]", OperatingSystem.IsWindows() ? "PhantomOverlay-Setup-win-x64.exe" : "./PhantomOverlay-Setup-linux-x64"));
        Line();
        Line(L.T("Sem opções abre o assistente de instalação."));
        Line();
        Opt("--silent", L.F("Sem janela. O registro vai para {0}", LogFile.DefaultPath));
        Opt("--update", L.T("Atualização: usa a pasta já instalada e mantém o atalho da área de trabalho como está (é o que o app usa ao se atualizar)."));
        Opt("--pid N", L.T("Espera o processo N (o app antigo) fechar antes de trocar os arquivos (até 30 s; depois fecha à força o PhantomOverlay da pasta instalada)."));
        Opt(L.T("--dir PASTA"), L.F("Pasta de instalação. Padrão: {0}", Platform.DefaultInstallDir));
        Opt("--no-desktop", L.T("Não cria o atalho na área de trabalho."));
        Opt("--no-launch", L.T("Não abre o PhantomOverlay ao terminar."));
        Opt("--uninstall", L.T("Desinstala (com --silent, sem perguntar nada)."));
        Opt("--purge-data", L.T("Com --uninstall --silent: apaga também as configurações do usuário."));
        Opt("--dry-run", L.T("Só mostra o que seria feito e confere o pacote embutido; não muda nada."));
        Opt(L.T("--lang IDIOMA"), L.T("Idioma do instalador: pt, en ou es. Padrão: o idioma escolhido no PhantomOverlay ou o do sistema."));
        Opt("--help", L.T("Esta ajuda."));
        Line();
        Line(L.F("Configurações do usuário ({0}) nunca são tocadas na instalação/atualização.", Platform.UserDataDir));
        Line(L.T("Códigos de saída: 0 = ok, 1 = falhou, 2 = opção inválida, 3 = payload ausente."));
        return sb.ToString().TrimEnd('\n');
    }
}
