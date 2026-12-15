using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// OTIMIZAÇÃO: fecha programas em segundo plano e ajusta o sistema para jogos. Windows: também limpa a memória e
/// mostra os ajustes do Windows. Linux: perfil de energia (powerprofilesctl), Feral GameMode e governor da CPU.
/// </summary>
public partial class OptimizePage : PageBase
{
    private List<BackgroundApp> _apps = new();
    private readonly List<Tweak> _tweaks = OperatingSystem.IsWindows() ? WindowsTweaks.All() : new(); // só as definições; o estado é lido ao abrir a página
    private bool _optInit;
    private string? _profile;               // Linux: perfil de energia atual
    private List<string> _profiles = new(); // Linux: perfis oferecidos por este PC

    public OptimizePage()
    {
        InitializeComponent();
        Hub.Tick += () => { if (IsVisible) UpdateRamStatus(); };
        if (OperatingSystem.IsLinux())
        {
            OptSub.Text = L.T("Fecha o que atrapalha e ajusta o Linux para jogos");
            OptIntro.Text = L.T("Um clique: fecha os programas marcados na lista abaixo e liga o perfil de energia Desempenho. Use antes de abrir um jogo.");
            OptAppsNote.Text = L.T("Programas do seu usuário que usam mais de 150 MB de RAM. Fechar pede para o programa encerrar (como no Monitor do Sistema), sem forçar; salve antes o que estiver aberto. Marcados = seguros de fechar durante o jogo.");
            WinTweaksCard.IsVisible = false;
            LinuxTweaksCard.IsVisible = true;
            LxGameModeCmd.Text = "gamemoderun %command%";
        }
    }

    /// <summary>Carrega a página quando ela é aberta (os ajustes do Windows só na primeira vez).</summary>
    public override void OnShown()
    {
        if (OperatingSystem.IsLinux())
        {
            RefreshApps();
            UpdateRamStatus();
            _ = RefreshLinuxTweaks();
            return;
        }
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
        if (OperatingSystem.IsLinux()) { await OptimizeLinux(); return; }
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

    // ---------------------------------------------------------------- Linux

    /// <summary>Lê perfil de energia, GameMode e governor fora da tela (são comandos) e mostra.</summary>
    private async Task RefreshLinuxTweaks()
    {
        var (profile, profiles, gmInstalled, gmActive, governor) = await Task.Run(() =>
            (LinuxTweaks.PowerProfile(), LinuxTweaks.PowerProfiles(), LinuxTweaks.GameModeInstalled, LinuxTweaks.GameModeActive(), LinuxTweaks.Governor()));
        _profile = profile;
        _profiles = profiles;

        if (profile == null)
        {
            LxProfileBadge.Text = L.T("INDISPONÍVEL");
            LxProfileButtons.IsVisible = false;
            LxProfileStatus.Text = L.T("Este sistema não tem o power-profiles-daemon (powerprofilesctl). Use o controle de energia da sua distribuição.");
        }
        else
        {
            LxProfileBadge.Text = LinuxTweaks.ProfileText(profile).ToUpperInvariant();
            LxProfileButtons.IsVisible = true;
            foreach (var b in new[] { LxProfSaver, LxProfBalanced, LxProfPerf })
            {
                string tag = (string)b.Tag!;
                b.IsVisible = profiles.Contains(tag) || tag == profile;
                b.Classes.Set("primary", tag == profile);
                b.Classes.Set("outline", tag != profile);
            }
            if (string.IsNullOrEmpty(LxProfileStatus.Text) || profile == "power-saver")
                LxProfileStatus.Text = profile == "power-saver"
                    ? L.T("Em economia de energia agora: troque antes de jogar.")
                    : !profiles.Contains("performance") ? L.T("Este PC não oferece o perfil Desempenho (o hardware ou o driver não tem).") : "";
        }

        LxGameModeBadge.Text = !gmInstalled ? L.T("NÃO INSTALADO") : gmActive == true ? L.T("ATIVO AGORA") : L.T("INSTALADO");
        LxGameModeStatus.Text = gmInstalled
            ? L.T("Instalado. Ele só age enquanto um jogo aberto com gamemoderun está rodando.")
            : L.T("Não instalado. Instale o pacote \"gamemode\" pela loja de apps ou pelo terminal: sudo apt install gamemode (Ubuntu, Zorin, Mint, Pop!_OS), sudo dnf install gamemode (Fedora) ou sudo pacman -S gamemode (Arch).");

        if (governor is (string gov, string driver))
        {
            bool slow = LinuxTweaks.GovernorIsSlow(gov, driver);
            LxGovBadge.Text = gov.ToUpperInvariant();
            LxGovText.Text = slow
                ? L.F("Governor \"{0}\" com o driver {1}: a CPU fica no clock mínimo. Troque o perfil de energia ou, no terminal, use sudo cpupower frequency-set -g schedutil.", gov, driver)
                : L.F("Governor \"{0}\" com o driver {1}: o clock sobe sozinho quando o jogo precisa. Não precisa mexer.", gov, driver);
        }
        else
        {
            LxGovBadge.Text = L.T("INDISPONÍVEL");
            LxGovText.Text = L.T("A CPU não informa o governor (comum em máquina virtual).");
        }
    }

    private async void LxProfile_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string profile } || profile == _profile) return;
        LxProfileButtons.IsEnabled = false;
        string? err = await Task.Run(() => LinuxTweaks.SetPowerProfile(profile));
        LxProfileButtons.IsEnabled = true;
        LxProfileStatus.Text = err == null ? L.F("Perfil trocado para {0}.", LinuxTweaks.ProfileText(profile)) : L.F("Falhou: {0}", err);
        await RefreshLinuxTweaks();
    }

    /// <summary>Linux: fecha os programas marcados e liga o perfil Desempenho (se o PC tiver e não estiver nele).</summary>
    private async Task OptimizeLinux()
    {
        var toClose = _apps.Where(a => a.Selected).ToList();
        string list = toClose.Count == 0 ? L.T("nenhum programa marcado")
                                         : string.Join("\n", toClose.Select(a => $"  • {a.Title}"));
        bool setPerf = _profile != null && _profile != "performance" && _profiles.Contains("performance");
        string ask = setPerf
            ? L.F("O OTIMIZAÇÃO vai:\n\n1. Fechar os programas marcados:\n{0}\n2. Trocar o perfil de energia para Desempenho.\n\nSalve o que estiver aberto nesses programas antes. Continuar?", list)
            : L.F("O OTIMIZAÇÃO vai fechar os programas marcados:\n{0}\n\nSalve o que estiver aberto nesses programas antes. Continuar?", list);
        if (!await Dialogs.Confirm(ask, L.T("OTIMIZAÇÃO"))) return;

        BtnOptimize.IsEnabled = false;
        BtnOptimize.Content = L.T("OTIMIZANDO…");
        OptResult.Text = "";
        var closeResult = await Task.Run(() => Optimizer.CloseApps(toClose));
        string? profileErr = setPerf ? await Task.Run(() => LinuxTweaks.SetPowerProfile("performance")) : null;
        BtnOptimize.IsEnabled = true;
        BtnOptimize.Content = L.T("OTIMIZAÇÃO");

        var parts = new List<string>();
        if (setPerf) parts.Add(profileErr == null ? L.T("perfil de energia em Desempenho") : L.F("perfil de energia não trocado ({0})", profileErr));
        if (closeResult.Closed.Count > 0) parts.Add(L.F("fechados: {0}", string.Join(", ", closeResult.Closed)));
        if (closeResult.NotClosed.Count > 0)
            parts.Add(L.F("não fecharam (podem ter algo não salvo ou pedir confirmação): {0}", string.Join(", ", closeResult.NotClosed)));
        if (parts.Count == 0) parts.Add(L.T("nada a fazer"));
        OptResult.Text = string.Join(" · ", parts) + ".";
        RefreshApps();
        UpdateRamStatus();
        await RefreshLinuxTweaks();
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
