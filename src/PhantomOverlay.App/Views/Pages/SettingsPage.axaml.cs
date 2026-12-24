using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Configurações: iniciar com o sistema, bandeja, atualizações, leituras fixas na bandeja, dados.</summary>
public partial class SettingsPage : PageBase
{
    private bool _loading;
    private ReleaseInfo? _available;

    // Os controles daqui gravam direto nas propriedades de AppSettings (não no estado genérico de UiState).
    protected override bool PersistState => false;

    public SettingsPage()
    {
        InitializeComponent();
        var s = Hub.Settings;
        VersionText.Text = $"PhantomOverlay {Updater.CurrentVersion}";
        UpdateStatus.Text = s.LastUpdateCheck is DateTime d ? L.F("Última verificação: {0:dd/MM/yyyy HH:mm}", d) : L.T("Ainda não verificado.");
        DataFolder.Text = L.F("Configurações e históricos em {0}", AppSettings.Folder);

        _loading = true;
        ChkStartMin.IsChecked = s.StartMinimized;
        ChkCloseToTray.IsChecked = s.CloseToTray;
        ChkLight.IsChecked = s.LightTheme;
        ChkAutoCheck.IsChecked = s.AutoCheckUpdates;
        ChkAutoInstall.IsChecked = s.AutoInstallUpdates;
        TrayModePanel.IsVisible = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
        if (OperatingSystem.IsLinux()) RbTrayTaskbar.Content = L.T("Texto no painel");
        bool taskbarMode = (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && s.TrayReadoutsMode == "taskbar";
        RbTrayTaskbar.IsChecked = taskbarMode;
        RbTrayIcons.IsChecked = !taskbarMode;
        UpdateTrayModeNote();

        CmbLanguage.ItemsSource = new[] { L.F("Automático (do sistema: {0})", L.Languages.First(l => l.Code == L.SystemLang()).Name) }
            .Concat(L.Languages.Select(l => l.Name)).ToList();
        int li = Array.FindIndex(L.Languages, l => l.Code == s.Language);
        CmbLanguage.SelectedIndex = li < 0 ? 0 : li + 1;
        RbCelsius.IsChecked = !s.Fahrenheit;
        RbFahrenheit.IsChecked = s.Fahrenheit;
        try { TrayColor.Color = Color.Parse(s.TrayReadoutColor); } catch { }
        BuildTrayList();
        LoadShare();
        _loading = false;

        ChkAutoStart.IsCheckedChanged += ChkAutoStart_Changed;
        ChkShareRelay.IsCheckedChanged += (_, _) => Save(() => s.ScreenShare.AllowRelay = ChkShareRelay.IsChecked == true);
        CmbTurn.SelectionChanged += (_, _) =>
        {
            if (_loading || CmbTurn.SelectedIndex < 0) return;
            Save(() => s.ScreenShare.TurnMode = TurnModes[CmbTurn.SelectedIndex]);
            UpdateTurn();
        };
        TxtTurnUrl.LostFocus += (_, _) => Save(() => s.ScreenShare.TurnUrl = (TxtTurnUrl.Text ?? "").Trim());
        TxtTurnUser.LostFocus += (_, _) => Save(() => s.ScreenShare.TurnUser = (TxtTurnUser.Text ?? "").Trim());
        TxtTurnPass.LostFocus += (_, _) => Save(() => s.ScreenShare.TurnPassword = TxtTurnPass.Text ?? "");
        ChkStartMin.IsCheckedChanged += (_, _) => Save(() =>
        {
            s.StartMinimized = ChkStartMin.IsChecked == true;
            AutoStart.Refresh(s.StartMinimized);
        });
        ChkCloseToTray.IsCheckedChanged += (_, _) => Save(() => s.CloseToTray = ChkCloseToTray.IsChecked == true);
        ChkLight.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            ThemeService.Apply(ChkLight.IsChecked == true);
            (Hub.MainWindow as MainWindow)?.RefreshThemeButton();
            Save(() => s.LightTheme = ThemeService.IsLight);
        };
        ChkAutoCheck.IsCheckedChanged += (_, _) => Save(() => s.AutoCheckUpdates = ChkAutoCheck.IsChecked == true);
        RbTrayTaskbar.IsCheckedChanged += (_, _) =>
        {
            if (RbTrayTaskbar.IsChecked != true) return;
            Save(() => { s.TrayReadoutsMode = "taskbar"; TrayReadouts.Apply(); });
            UpdateTrayModeNote();
        };
        RbTrayIcons.IsCheckedChanged += (_, _) =>
        {
            if (RbTrayIcons.IsChecked != true) return;
            Save(() => { s.TrayReadoutsMode = "icons"; TrayReadouts.Apply(); });
            UpdateTrayModeNote();
        };
        RbFahrenheit.IsCheckedChanged += (_, _) => Save(() =>
        {
            s.Fahrenheit = RbFahrenheit.IsChecked == true;
            Units.Fahrenheit = s.Fahrenheit;
            TrayReadouts.Apply();
        });
        CmbLanguage.SelectionChanged += CmbLanguage_Changed;
        ChkAutoInstall.IsCheckedChanged += (_, _) => Save(() => s.AutoInstallUpdates = ChkAutoInstall.IsChecked == true);
        TrayColor.ColorChanged += (_, e) => Save(() =>
        {
            s.TrayReadoutColor = e.NewColor.ToString().Length == 9 ? "#" + e.NewColor.ToString()[3..] : e.NewColor.ToString();
            TrayReadouts.Apply();
        });

        UpdateService.AvailableChanged += ShowAvailable;
        ShowAvailable();
    }

    public override void OnShown()
    {
        _loading = true;
        bool on = AutoStart.IsEnabled();
        ChkAutoStart.IsChecked = on;
        AutoStartNote.Text = OperatingSystem.IsWindows()
            ? L.T("Usa uma tarefa agendada do Windows com privilégio de administrador (o app precisa dele para ler os sensores).")
            : L.F("Cria {0}.", "~/.config/autostart/phantomoverlay.desktop");
        _loading = false;
    }

    private void Save(Action apply)
    {
        if (_loading) return;
        apply();
        Hub.Settings.Save();
    }

    private async void ChkAutoStart_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = ChkAutoStart.IsChecked == true;
        string? err = await Task.Run(() => AutoStart.Set(want, Hub.Settings.StartMinimized));
        if (err != null)
        {
            _loading = true;
            ChkAutoStart.IsChecked = AutoStart.IsEnabled();
            _loading = false;
            await Dialogs.Warn(err);
        }
    }

    private async void CmbLanguage_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CmbLanguage.SelectedIndex < 0) return;
        string code = CmbLanguage.SelectedIndex == 0 ? "" : L.Languages[CmbLanguage.SelectedIndex - 1].Code;
        if (code == Hub.Settings.Language) return;
        Hub.Settings.Language = code;
        Hub.Settings.Save();
        string next = string.IsNullOrEmpty(code) ? L.SystemLang() : code;
        if (next == L.Lang) return; // "Automático" que cai no idioma atual: nada a trocar
        LanguageNote.IsVisible = true;
        if (await Dialogs.Confirm(L.T("Reiniciar o app agora para trocar o idioma?"))) App.Restart();
    }

    private void UpdateTrayModeNote()
    {
        bool taskbar = RbTrayTaskbar.IsChecked == true;
        TrayModeNote.Text = OperatingSystem.IsLinux()
            ? (taskbar
                ? L.T("Mostra \"CPU: 56%  GPU: 61°C\"... ao lado do ícone do PhantomOverlay no painel. Clique para abrir o app. O painel não aceita cores por item: os limites de atenção ficam só no overlay.")
                : L.T("Cada item vira um ícone com o número na área de notificação."))
            : !OperatingSystem.IsWindows()
            ? L.T("Cada item vira um ícone com o número na área de notificação.")
            : taskbar
                ? L.T("Mostra \"CPU: 56%\", \"GPU: 61°C\"... dentro da barra de tarefas, à esquerda da seta ^. Clique para abrir o app.")
                : L.T("Cada item vira um ícone com o número na bandeja, já fixado na barra (fora da seta ^).");
    }

    // ---------------- Bandeja ----------------

    private void BuildTrayList()
    {
        var s = Hub.Settings;
        var items = new List<Control>();
        foreach (var m in TrayReadouts.All)
        {
            var chk = new CheckBox { Content = L.T(m.Label), IsChecked = s.TrayReadouts.Contains(m.Key), Margin = new Avalonia.Thickness(0, 4) };
            chk.Classes.Add("nopersist");
            chk.IsCheckedChanged += (_, _) => Save(() =>
            {
                s.TrayReadouts.Remove(m.Key);
                if (chk.IsChecked == true)
                    s.TrayReadouts.Insert(Math.Min(TrayReadouts.All.TakeWhile(x => x.Key != m.Key).Count(x => s.TrayReadouts.Contains(x.Key)), s.TrayReadouts.Count), m.Key);
                TrayReadouts.Apply();
            });
            var picker = new ColorPicker { IsAlphaEnabled = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(0, 0, 18, 0) };
            picker.Classes.Add("nopersist");
            ToolTip.SetTip(picker, L.T("Cor deste item (vazio = cor padrão)"));
            if (s.TrayReadoutColors.TryGetValue(m.Key, out var hex)) { try { picker.Color = Color.Parse(hex); } catch { } }
            else { try { picker.Color = Color.Parse(s.TrayReadoutColor); } catch { } }
            picker.ColorChanged += (_, e) => Save(() =>
            {
                var c = e.NewColor;
                s.TrayReadoutColors[m.Key] = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                TrayReadouts.Apply();
            });
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(chk);
            Grid.SetColumn(picker, 1);
            row.Children.Add(picker);
            items.Add(row);
        }
        TrayList.ItemsSource = items;
        // Qual disco nas três leituras de disco: todos (o mais ocupado e a soma) ou um só.
        TrayDiskHost.Content = DiskPicker.Create(s.TrayDisk, key => Save(() => { s.TrayDisk = key; TrayReadouts.Apply(); }));
    }

    // ---------------- Atualizações ----------------

    private void ShowAvailable()
    {
        _available = UpdateService.Available;
        BtnUpdateNow.IsVisible = _available != null;
        BtnNotes.IsVisible = _available != null;
        if (_available != null)
            UpdateStatus.Text = L.F("Versão {0} disponível.", _available.Version) +
                (Updater.CanSelfUpdate(_available) ? "" : " " + L.T("Baixe pela página de releases (esta cópia não foi instalada pelo instalador)."));
    }

    private async void BtnCheck_Click(object? sender, RoutedEventArgs e)
    {
        BtnCheck.IsEnabled = false;
        UpdateStatus.Text = L.T("Procurando…");
        try
        {
            var r = await UpdateService.CheckNowAsync();
            if (r == null) UpdateStatus.Text = L.F("Você já tem a versão mais nova ({0}).", Updater.CurrentVersion);
        }
        catch (Exception ex) { UpdateStatus.Text = ex.Message; }
        finally { BtnCheck.IsEnabled = true; }
    }

    private async void BtnUpdateNow_Click(object? sender, RoutedEventArgs e)
    {
        if (_available == null) return;
        if (!Updater.CanSelfUpdate(_available)) { Updater.OpenReleasePage(_available); return; }
        BtnUpdateNow.IsEnabled = BtnCheck.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        try
        {
            await UpdateService.InstallAsync(_available, p => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                UpdateProgress.Value = p;
                UpdateStatus.Text = L.F("Baixando a versão {0}… {1:P0}", _available.Version, p);
            }));
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = ex.Message;
            BtnUpdateNow.IsEnabled = BtnCheck.IsEnabled = true;
            UpdateProgress.IsVisible = false;
        }
    }

    private async void BtnNotes_Click(object? sender, RoutedEventArgs e)
    {
        if (_available == null) return;
        bool? open = await Dialogs.Show(L.F("Novidades da versão {0}", _available.Version),
            string.IsNullOrWhiteSpace(_available.Notes) ? L.T("Sem notas nesta versão.") : _available.Notes, L.T("FECHAR"), L.T("ABRIR NO GITHUB"));
        if (open == false) Updater.OpenReleasePage(_available);
    }

    // ---------------- Dados ----------------

    private void BtnOpenFolder_Click(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppSettings.Folder);
        Dialogs.OpenUrl(AppSettings.Folder);
    }

    private async void BtnReset_Click(object? sender, RoutedEventArgs e)
    {
        if (!await Dialogs.Confirm(L.T(
                "Voltar todas as opções das telas (interruptores, escolhas, posição da janela) para o padrão? Históricos de benchmark, perfis de jogos e backups não são apagados. O app vai reiniciar."))) return;
        var s = Hub.Settings;
        s.UiState.Clear();
        s.OpenNavGroups.Clear();
        s.LastPage = null;
        s.WindowX = s.WindowY = null; s.WindowWidth = s.WindowHeight = null; s.WindowMaximized = false;
        s.Save();
        App.Restart();
    }

    // ---------------- Compartilhar tela (avançado) ----------------

    private static readonly string[] TurnModes = { "off", "custom" };

    private void LoadShare()
    {
        var sh = Hub.Settings.ScreenShare;
        ChkShareRelay.IsChecked = sh.AllowRelay;
        CmbTurn.ItemsSource = new[]
        {
            L.T("Nenhum (só conexão direta e repasse)"),
            L.T("Meu servidor TURN"),
        };
        CmbTurn.SelectedIndex = Math.Max(0, Array.IndexOf(TurnModes, sh.TurnMode));
        TxtTurnUrl.Text = sh.TurnUrl;
        TxtTurnUser.Text = sh.TurnUser;
        TxtTurnPass.Text = sh.TurnPassword;
        UpdateTurn();
    }

    private void UpdateTurn()
    {
        string mode = TurnModes[Math.Max(0, CmbTurn.SelectedIndex)];
        bool custom = mode == "custom";
        foreach (var c in new Control[] { LblTurnUrl, TxtTurnUrl, LblTurnUser, TxtTurnUser, LblTurnPass, TxtTurnPass }) c.IsVisible = custom;
        TurnNote.Text = mode switch
        {
            "custom" => L.T("Use um servidor TURN seu ou de um serviço com plano gratuito (ex.: Open Relay da Metered ou Cloudflare Realtime TURN, os dois pedem conta). O vídeo continua cifrado de ponta a ponta, mas o servidor vê os IPs dos dois lados. A senha fica salva nas configurações deste PC."),
            _ => L.T("Sem TURN, quando nem a conexão direta nem o repasse dão, a tela explica o motivo (CGNAT, NAT simétrico)."),
        };
    }
}
