using Avalonia.Controls;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Inicialização: programas que abrem junto com o sistema. Windows: registro e pasta Inicializar. Linux: autostart
/// (.desktop) do usuário e do sistema e serviços do systemd do usuário.
/// </summary>
public partial class StartupPage : PageBase
{
    public StartupPage()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
        {
            StartupSub.Text = L.T("Programas que abrem quando você entra na sessão · desative o que não precisa");
            StartupNote.Text = L.T("O interruptor ativa ou desativa na hora. Itens do sistema são desligados só para você: o PhantomOverlay grava uma cópia desativada em ~/.config/autostart, sem precisar de senha, e religar apaga a cópia. REMOVER (só itens seus) tira o arquivo da pasta, com cópia para desfazer em \"Restaurar removidos\". Serviços do systemd do usuário são desligados com systemctl --user disable. Vale na próxima vez que você entrar na sessão.");
            BtnStartupFolder.IsVisible = true;
        }
    }

    /// <summary>Quando a mudança passa a valer (texto do fim das mensagens).</summary>
    private static string WhenText => OperatingSystem.IsLinux()
        ? L.T("Vale na próxima vez que você entrar na sessão.")
        : L.T("Vale na próxima inicialização do Windows.");

    public override void OnShown() => ScanStartup();

    /// <summary>Ações em HKLM / pasta comum precisam do app como administrador.</summary>
    private static async Task<bool> RequireAdmin()
    {
        if (SensorMonitor.IsElevated) return true;
        await Dialogs.Warn(L.T("Esta ação precisa do PhantomOverlay aberto como administrador."));
        return false;
    }

    private void ScanStartup()
    {
        List<StartupEntry> list;
        try { list = StartupManager.List(); }
        catch (Exception ex) { StartupResult.Text = L.F("Não foi possível listar: {0}", ex.Message); return; }

        StartupList.ItemsSource = list;
        int on = list.Count(e => e.Enabled);
        StartupSummary.Text = list.Count == 0 ? L.T("NENHUM PROGRAMA NA INICIALIZAÇÃO")
                            : L.F("{0} PROGRAMAS · {1} ATIVADOS · {2} DESATIVADOS", list.Count, on, list.Count - on);
        var removed = Hub.Settings.StartupRemoved;
        BtnStartupRestore.IsEnabled = removed.Count > 0;
        BtnStartupRestore.Content = removed.Count > 0 ? L.F("RESTAURAR REMOVIDOS ({0})", removed.Count) : L.T("RESTAURAR REMOVIDOS");
    }

    /// <summary>Linux: abre ~/.config/autostart no gerenciador de arquivos (cria a pasta se ainda não existir).</summary>
    private void BtnStartupFolder_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LinuxStartup.UserDir);
            Dialogs.OpenUrl(LinuxStartup.UserDir);
        }
        catch (Exception ex) { StartupResult.Text = L.F("Não foi possível abrir a pasta: {0}", ex.Message); }
    }

    private void BtnStartupScan_Click(object? sender, RoutedEventArgs e)
    {
        StartupResult.Text = "";
        ScanStartup();
    }

    private async void StartupToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: StartupEntry item } box) return;
        bool turnOn = box.IsChecked == true;
        if (item.Machine && !await RequireAdmin()) { box.IsChecked = item.Enabled; return; }
        try
        {
            StartupManager.SetEnabled(item, turnOn);
            StartupResult.Text = (turnOn ? L.F("{0}: ativado.", item.Name) : L.F("{0}: desativado.", item.Name)) + " " + WhenText;
        }
        catch (Exception ex) { StartupResult.Text = L.F("{0}: falhou ({1}).", item.Name, ex.Message); }
        ScanStartup();
    }

    private async void StartupRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: StartupEntry item }) return;
        if (item.Machine && !await RequireAdmin()) return;
        string ask = OperatingSystem.IsLinux()
            ? L.F("Remover \"{0}\" da inicialização?\n\n{1}\n\nO programa continua instalado, só deixa de abrir sozinho. Dá para desfazer em \"Restaurar removidos\".\n\nSe só quiser testar, prefira desligar o interruptor.", item.Name, item.Command)
            : L.F("Remover \"{0}\" da inicialização do Windows?\n\n{1}\n\nO programa continua instalado, só deixa de abrir sozinho. Dá para desfazer em \"Restaurar removidos\".\n\nSe só quiser testar, prefira desligar o interruptor.", item.Name, item.Command);
        bool yes = await Dialogs.Confirm(ask, L.T("Inicialização"));
        if (!yes) return;
        try
        {
            Hub.Settings.StartupRemoved.Add(StartupManager.Remove(item));
            Hub.Settings.Save();
            StartupResult.Text = L.F("{0} removido da inicialização.", item.Name);
        }
        catch (Exception ex) { StartupResult.Text = L.F("{0}: não foi possível remover ({1}).", item.Name, ex.Message); }
        ScanStartup();
    }

    private async void BtnStartupRestore_Click(object? sender, RoutedEventArgs e)
    {
        var removed = Hub.Settings.StartupRemoved;
        if (removed.Count == 0) return;
        if (removed.Any(b => b.Machine) && !await RequireAdmin()) return;
        string names = string.Join("\n", removed.Take(12).Select(b => $"  • {b.Name}"))
                       + (removed.Count > 12 ? "\n  " + L.F("… e mais {0}", removed.Count - 12) : "");
        string ask = OperatingSystem.IsLinux() ? L.F("Devolver {0} programas à inicialização?\n\n{1}", removed.Count, names)
                                               : L.F("Devolver {0} programas à inicialização do Windows?\n\n{1}", removed.Count, names);
        if (!await Dialogs.Confirm(ask, L.T("Inicialização"))) return;

        var failed = new List<string>();
        foreach (var b in removed.ToList())
        {
            try { StartupManager.Restore(b); removed.Remove(b); }
            catch (Exception ex) { failed.Add($"{b.Name} ({ex.Message})"); }
        }
        Hub.Settings.Save();
        StartupResult.Text = failed.Count == 0 ? L.T("Programas restaurados.") : L.F("Não restaurados: {0}", string.Join("; ", failed));
        ScanStartup();
    }
}
