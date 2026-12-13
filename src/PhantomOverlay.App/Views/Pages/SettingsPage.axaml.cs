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
        UpdateStatus.Text = s.LastUpdateCheck is DateTime d ? $"Última verificação: {d:dd/MM/yyyy HH:mm}" : "Ainda não verificado.";
        DataFolder.Text = $"Configurações e históricos em {AppSettings.Folder}";

        _loading = true;
        ChkStartMin.IsChecked = s.StartMinimized;
        ChkCloseToTray.IsChecked = s.CloseToTray;
        ChkLight.IsChecked = s.LightTheme;
        ChkAutoCheck.IsChecked = s.AutoCheckUpdates;
        ChkAutoInstall.IsChecked = s.AutoInstallUpdates;
        try { TrayColor.Color = Color.Parse(s.TrayReadoutColor); } catch { }
        BuildTrayList();
        _loading = false;

        ChkAutoStart.IsCheckedChanged += ChkAutoStart_Changed;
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
            ? "Usa uma tarefa agendada do Windows com privilégio de administrador (o app precisa dele para ler os sensores)."
            : "Cria ~/.config/autostart/phantomoverlay.desktop.";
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

    // ---------------- Bandeja ----------------

    private void BuildTrayList()
    {
        var s = Hub.Settings;
        var items = new List<Control>();
        foreach (var m in TrayReadouts.All)
        {
            var chk = new CheckBox { Content = m.Label, IsChecked = s.TrayReadouts.Contains(m.Key), Margin = new Avalonia.Thickness(0, 4) };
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
            ToolTip.SetTip(picker, "Cor deste item (vazio = cor padrão)");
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
    }

    // ---------------- Atualizações ----------------

    private void ShowAvailable()
    {
        _available = UpdateService.Available;
        BtnUpdateNow.IsVisible = _available != null;
        BtnNotes.IsVisible = _available != null;
        if (_available != null)
            UpdateStatus.Text = $"Versão {_available.Version} disponível." +
                (Updater.CanSelfUpdate(_available) ? "" : " Baixe pela página de releases (esta cópia não foi instalada pelo instalador).");
    }

    private async void BtnCheck_Click(object? sender, RoutedEventArgs e)
    {
        BtnCheck.IsEnabled = false;
        UpdateStatus.Text = "Procurando…";
        try
        {
            var r = await UpdateService.CheckNowAsync();
            if (r == null) UpdateStatus.Text = $"Você já tem a versão mais nova ({Updater.CurrentVersion}).";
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
                UpdateStatus.Text = $"Baixando a versão {_available.Version}… {p:P0}";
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
        bool? open = await Dialogs.Show($"Novidades da versão {_available.Version}",
            string.IsNullOrWhiteSpace(_available.Notes) ? "Sem notas nesta versão." : _available.Notes, "FECHAR", "ABRIR NO GITHUB");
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
        if (!await Dialogs.Confirm("Voltar todas as opções das telas (interruptores, escolhas, posição da janela) para o padrão? " +
                                   "Históricos de benchmark, perfis de jogos e backups não são apagados. O app vai reiniciar.")) return;
        var s = Hub.Settings;
        s.UiState.Clear();
        s.OpenNavGroups.Clear();
        s.LastPage = null;
        s.WindowX = s.WindowY = null; s.WindowWidth = s.WindowHeight = null; s.WindowMaximized = false;
        s.Save();
        App.Restart();
    }
}
