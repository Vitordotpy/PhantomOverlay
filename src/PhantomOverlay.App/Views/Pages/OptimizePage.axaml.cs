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
                try { t.Refresh(); } catch (Exception ex) { t.Status = L.F("Não foi possível ler: {0}", ex.Message); }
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
        OptRamText.Text = L.F("{0:0.0} de {1:0.0} GB · {2:P0}", used / 1073741824.0, total / 1073741824.0, used / total);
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
        string list = toClose.Count == 0 ? L.T("nenhum programa marcado")
                                         : string.Join("\n", toClose.Select(a => $"  • {a.Title}"));
        if (!await Dialogs.Confirm(L.F("O OTIMIZAÇÃO vai:\n\n1. Limpar a memória em espera e enxugar a RAM dos programas.\n2. Fechar os programas marcados:\n{0}\n\nSalve o que estiver aberto nesses programas antes. Continuar?", list), L.T("OTIMIZAÇÃO"))) return;

        BtnOptimize.IsEnabled = false;
        BtnOptimize.Content = L.T("OTIMIZANDO…");
        OptResult.Text = "";
        var closeResult = await Task.Run(() => Optimizer.CloseApps(toClose));
        var mem = await Task.Run(Optimizer.CleanMemory); // depois de fechar, para contar a memória liberada por eles também
        BtnOptimize.IsEnabled = true;
        BtnOptimize.Content = L.T("OTIMIZAÇÃO");

        var parts = new List<string> { L.F("Memória liberada: {0:N0} MB", mem.FreedBytes / 1048576.0) };
        parts.Add(mem.StandbyPurged ? L.T("memória em espera limpa") : L.F("memória em espera não limpa ({0})", mem.StandbyError));
        if (closeResult.Closed.Count > 0) parts.Add(L.F("fechados: {0}", string.Join(", ", closeResult.Closed)));
        if (closeResult.NotClosed.Count > 0)
            parts.Add(L.F("não fecharam (podem ter algo não salvo ou pedir confirmação): {0}", string.Join(", ", closeResult.NotClosed)));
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
                ? (turnOn ? L.T("Aplicado.") : L.T("Desligado.")) + (t.NeedsRestart ? " " + L.T("Reinicie o PC para valer.") : "")
                : L.T("O Windows não aceitou a mudança (pode exigir administrador).");
        }
        catch (Exception ex)
        {
            t.Refresh();
            t.Status = L.F("Falhou: {0}", ex.Message);
        }
        // O binding é só leitura: volta ao estado real sem desligar o binding (SetCurrentValue em vez de valor local).
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, t.IsOn);
    }

    private async void BtnRestoreTweaks_Click(object? sender, RoutedEventArgs e)
    {
        if (Hub.Settings.TweakBackup.Count == 0)
        {
            await Dialogs.Info(L.T("Nenhum ajuste foi alterado pelo PhantomOverlay ainda."), L.T("OTIMIZAÇÃO"));
            return;
        }
        if (!await Dialogs.Confirm(L.T("Voltar todos os ajustes do Windows para como estavam antes do PhantomOverlay alterá-los?"), L.T("OTIMIZAÇÃO"))) return;
        bool restart = _tweaks.Any(t => t.NeedsRestart && Hub.Settings.TweakBackup.ContainsKey(t.Id));
        WindowsTweaks.RestoreAll(_tweaks, Hub.Settings);
        foreach (var t in _tweaks) { t.Refresh(); t.Status = L.T("Restaurado."); }
        if (restart) await Dialogs.Info(L.T("Alguns ajustes só voltam ao original depois de reiniciar o PC."), L.T("OTIMIZAÇÃO"));
    }
}
