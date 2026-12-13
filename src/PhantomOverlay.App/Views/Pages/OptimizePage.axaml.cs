using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>OTIMIZAÇÃO (só Windows): libera memória, fecha programas em segundo plano e ajustes do Windows para jogos.</summary>
public partial class OptimizePage : PageBase
{
    private List<BackgroundApp> _apps = new();
    private readonly List<Tweak> _tweaks = WindowsTweaks.All(); // só as definições; o estado é lido ao abrir a página
    private bool _optInit;

    public OptimizePage()
    {
        InitializeComponent();
        Hub.Tick += () => { if (IsVisible) UpdateRamStatus(); };
    }

    /// <summary>Carrega a página quando ela é aberta (os ajustes do Windows só na primeira vez).</summary>
    public override void OnShown()
    {
        if (!_optInit)
        {
            _optInit = true;
            foreach (var t in _tweaks)
                try { t.Refresh(); } catch (Exception ex) { t.Status = $"Não foi possível ler: {ex.Message}"; }
            OptTweaks.ItemsSource = _tweaks;
        }
        RefreshApps();
        UpdateRamStatus();
    }

    private void UpdateRamStatus()
    {
        var (total, avail) = Optimizer.MemoryStatus();
        if (total == 0) return;
        double used = total - avail;
        OptRamText.Text = $"{used / 1073741824.0:0.0} de {total / 1073741824.0:0.0} GB · {used / total:P0}";
        OptRamBar.Value = used / total;
    }

    private void RefreshApps()
    {
        _apps = Optimizer.ListApps();
        OptApps.ItemsSource = _apps;
    }

    private void BtnRefreshApps_Click(object? sender, RoutedEventArgs e) => RefreshApps();

    private async void BtnOptimize_Click(object? sender, RoutedEventArgs e)
    {
        var toClose = _apps.Where(a => a.Selected).ToList();
        string list = toClose.Count == 0 ? "nenhum programa marcado"
                                         : string.Join("\n", toClose.Select(a => $"  • {a.Title}"));
        if (!await Dialogs.Confirm("O OTIMIZAÇÃO vai:\n\n" +
                                   "1. Limpar a memória em espera e enxugar a RAM dos programas.\n" +
                                   $"2. Fechar os programas marcados:\n{list}\n\n" +
                                   "Salve o que estiver aberto nesses programas antes. Continuar?", "OTIMIZAÇÃO")) return;

        BtnOptimize.IsEnabled = false;
        BtnOptimize.Content = "OTIMIZANDO…";
        OptResult.Text = "";
        var closeResult = await Task.Run(() => Optimizer.CloseApps(toClose));
        var mem = await Task.Run(Optimizer.CleanMemory); // depois de fechar, para contar a memória liberada por eles também
        BtnOptimize.IsEnabled = true;
        BtnOptimize.Content = "OTIMIZAÇÃO";

        var parts = new List<string> { $"Memória liberada: {mem.FreedBytes / 1048576.0:N0} MB" };
        parts.Add(mem.StandbyPurged ? "memória em espera limpa" : $"memória em espera não limpa ({mem.StandbyError})");
        if (closeResult.Closed.Count > 0) parts.Add($"fechados: {string.Join(", ", closeResult.Closed)}");
        if (closeResult.NotClosed.Count > 0)
            parts.Add($"não fecharam (podem ter algo não salvo ou pedir confirmação): {string.Join(", ", closeResult.NotClosed)}");
        OptResult.Text = string.Join(" · ", parts) + ".";
        RefreshApps();
        UpdateRamStatus();
    }

    private void Tweak_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Tweak t } box) return;
        bool turnOn = box.IsChecked == true;
        try
        {
            t.Write(turnOn, Hub.Settings);
            Hub.Settings.Save();
            t.Refresh();
            t.Status = t.IsOn == turnOn
                ? (turnOn ? "Aplicado." : "Desligado.") + (t.NeedsRestart ? " Reinicie o PC para valer." : "")
                : "O Windows não aceitou a mudança (pode exigir administrador).";
        }
        catch (Exception ex)
        {
            t.Refresh();
            t.Status = $"Falhou: {ex.Message}";
        }
        // O binding é só leitura: volta ao estado real sem desligar o binding (SetCurrentValue em vez de valor local).
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, t.IsOn);
    }

    private async void BtnRestoreTweaks_Click(object? sender, RoutedEventArgs e)
    {
        if (Hub.Settings.TweakBackup.Count == 0)
        {
            await Dialogs.Info("Nenhum ajuste foi alterado pelo PhantomOverlay ainda.", "OTIMIZAÇÃO");
            return;
        }
        if (!await Dialogs.Confirm("Voltar todos os ajustes do Windows para como estavam antes do PhantomOverlay alterá-los?", "OTIMIZAÇÃO")) return;
        bool restart = _tweaks.Any(t => t.NeedsRestart && Hub.Settings.TweakBackup.ContainsKey(t.Id));
        WindowsTweaks.RestoreAll(_tweaks, Hub.Settings);
        foreach (var t in _tweaks) { t.Refresh(); t.Status = "Restaurado."; }
        if (restart) await Dialogs.Info("Alguns ajustes só voltam ao original depois de reiniciar o PC.", "OTIMIZAÇÃO");
    }
}
