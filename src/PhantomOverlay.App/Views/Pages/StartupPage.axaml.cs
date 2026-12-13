using Avalonia.Controls;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Inicialização (só Windows): programas que abrem junto com o Windows.</summary>
public partial class StartupPage : PageBase
{
    public StartupPage()
    {
        InitializeComponent();
    }

    public override void OnShown() => ScanStartup();

    /// <summary>Ações em HKLM / pasta comum precisam do app como administrador.</summary>
    private static async Task<bool> RequireAdmin()
    {
        if (SensorMonitor.IsElevated) return true;
        await Dialogs.Warn("Esta ação precisa do PhantomOverlay aberto como administrador.");
        return false;
    }

    private void ScanStartup()
    {
        List<StartupEntry> list;
        try { list = StartupManager.List(); }
        catch (Exception ex) { StartupResult.Text = $"Não foi possível listar: {ex.Message}"; return; }

        StartupList.ItemsSource = list;
        int on = list.Count(e => e.Enabled);
        StartupSummary.Text = list.Count == 0 ? "NENHUM PROGRAMA NA INICIALIZAÇÃO"
                            : $"{list.Count} PROGRAMAS · {on} ATIVADOS · {list.Count - on} DESATIVADOS";
        var removed = Hub.Settings.StartupRemoved;
        BtnStartupRestore.IsEnabled = removed.Count > 0;
        BtnStartupRestore.Content = removed.Count > 0 ? $"RESTAURAR REMOVIDOS ({removed.Count})" : "RESTAURAR REMOVIDOS";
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
            StartupResult.Text = $"{item.Name}: {(turnOn ? "ativado" : "desativado")}. Vale na próxima inicialização do Windows.";
        }
        catch (Exception ex) { StartupResult.Text = $"{item.Name}: falhou ({ex.Message})."; }
        ScanStartup();
    }

    private async void StartupRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: StartupEntry item }) return;
        if (item.Machine && !await RequireAdmin()) return;
        bool yes = await Dialogs.Confirm($"Remover \"{item.Name}\" da inicialização do Windows?\n\n{item.Command}\n\n" +
                                         "O programa continua instalado, só deixa de abrir sozinho. " +
                                         "Dá para desfazer em \"Restaurar removidos\".\n\n" +
                                         "Se só quiser testar, prefira desligar o interruptor.",
                                         "Inicialização");
        if (!yes) return;
        try
        {
            Hub.Settings.StartupRemoved.Add(StartupManager.Remove(item));
            Hub.Settings.Save();
            StartupResult.Text = $"{item.Name} removido da inicialização.";
        }
        catch (Exception ex) { StartupResult.Text = $"{item.Name}: não foi possível remover ({ex.Message})."; }
        ScanStartup();
    }

    private async void BtnStartupRestore_Click(object? sender, RoutedEventArgs e)
    {
        var removed = Hub.Settings.StartupRemoved;
        if (removed.Count == 0) return;
        if (removed.Any(b => b.Machine) && !await RequireAdmin()) return;
        string names = string.Join("\n", removed.Take(12).Select(b => $"  • {b.Name}"))
                       + (removed.Count > 12 ? $"\n  … e mais {removed.Count - 12}" : "");
        if (!await Dialogs.Confirm($"Devolver {removed.Count} programas à inicialização do Windows?\n\n{names}", "Inicialização")) return;

        var failed = new List<string>();
        foreach (var b in removed.ToList())
        {
            try { StartupManager.Restore(b); removed.Remove(b); }
            catch (Exception ex) { failed.Add($"{b.Name} ({ex.Message})"); }
        }
        Hub.Settings.Save();
        StartupResult.Text = failed.Count == 0 ? "Programas restaurados." : $"Não restaurados: {string.Join("; ", failed)}";
        ScanStartup();
    }
}
