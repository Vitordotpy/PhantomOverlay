using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.Services;
using PhantomOverlay.Views.Pages;

namespace PhantomOverlay.Views;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, PageBase> _pages = new();
    private readonly Dictionary<string, RadioButton> _navButtons = new();
    private readonly Dictionary<string, ToggleButton> _groupOf = new();
    private string _current = "";

    /// <summary>Quando true, fechar a janela encerra o app (Sair na bandeja); senão só esconde.</summary>
    public bool ReallyClose { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        Hub.MainWindow = this;
        Hub.Navigate = ShowPage;
        SideVersion.Text = "v" + (Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "?");
        UpdateThemeButton();

        BuildNav();
        CreatePages();
        RestoreWindow();
        string start = Hub.Settings.LastPage is string lp && _pages.ContainsKey(lp) ? lp : "Dash";
        ShowPage(start);

        TitleBar.PointerPressed += TitleBar_PointerPressed;
        TitleBar.DoubleTapped += (_, _) => ToggleMaximize();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                MaxIcon.Kind = WindowState == WindowState.Maximized ? MaterialIconKind.WindowRestore : MaterialIconKind.WindowMaximize;
                // Saiu da tela cheia por fora (atalho do sistema): volta o menu e a barra de título.
                if (Immersive && WindowState != WindowState.FullScreen) SetImmersive(false);
            }
        };

        Hub.Tick += UpdateSidebar;
        Hub.SensorsLoaded += UpdateSidebar;

        if (OperatingSystem.IsWindows())
            Win32Properties.AddWndProcHookCallback(this, (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
                => Hub.RaiseWndProc(hwnd, msg, wParam, lParam, ref handled));
    }

    // ---------------- Tela cheia só com o conteúdo ----------------

    private WindowState _beforeImmersive = WindowState.Normal;

    /// <summary>Tela cheia sem menu nem barra de título (o vídeo de Compartilhar tela).</summary>
    public bool Immersive { get; private set; }
    public event Action? ImmersiveChanged;

    public void SetImmersive(bool on)
    {
        if (on == Immersive) return;
        Immersive = on;
        if (on) _beforeImmersive = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState;
        Layout.RowDefinitions[0].Height = new GridLength(on ? 0 : 44);
        Layout.ColumnDefinitions[0].Width = new GridLength(on ? 0 : 256);
        TitleBar.IsVisible = !on;
        Sidebar.IsVisible = !on;
        Root.BorderThickness = new Thickness(on ? 0 : 1);
        WindowState = on ? WindowState.FullScreen : _beforeImmersive;
        ImmersiveChanged?.Invoke();
    }

    // ---------------- Menu ----------------

    private void BuildNav()
    {
        foreach (var group in Nav.Groups)
        {
            var items = group.Items.Where(i => !i.WindowsOnly || OperatingSystem.IsWindows()).ToList();
            if (items.Count == 0) continue;

            Panel target = NavPanel;
            ToggleButton? toggle = null;
            if (group.Title != null)
            {
                toggle = new ToggleButton { Content = L.T(group.Title) };
                toggle.Classes.Add("navgroup");
                var holder = new StackPanel { Margin = new Thickness(10, 0, 0, 4), IsVisible = false };
                string groupTitle = group.Title;
                toggle.IsChecked = Hub.Settings.OpenNavGroups.Contains(groupTitle);
                holder.IsVisible = toggle.IsChecked == true;
                toggle.IsCheckedChanged += (_, _) =>
                {
                    holder.IsVisible = toggle.IsChecked == true;
                    Hub.Settings.OpenNavGroups.Remove(groupTitle);
                    if (toggle.IsChecked == true) Hub.Settings.OpenNavGroups.Add(groupTitle);
                };
                NavPanel.Children.Add(toggle);
                NavPanel.Children.Add(holder);
                target = holder;
            }

            foreach (var item in items)
            {
                var rb = new RadioButton
                {
                    Tag = item.Page,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new MaterialIcon { Kind = item.Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 12, 0) },
                            new TextBlock { Text = L.T(item.Label), VerticalAlignment = VerticalAlignment.Center },
                        }
                    }
                };
                rb.Classes.Add("nav");
                rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) ShowPage(item.Page); };
                target.Children.Add(rb);
                _navButtons[item.Page] = rb;
                if (toggle != null) _groupOf[item.Page] = toggle;
            }
        }
    }

    /// <summary>Cria todas as telas na abertura (como no WPF): algumas acompanham dados em segundo plano (histórico do painel, avisos).</summary>
    private void CreatePages()
    {
        foreach (var item in Nav.AllItems.Where(i => !i.WindowsOnly || OperatingSystem.IsWindows()))
        {
            PageBase page;
            var type = typeof(PageBase).Assembly.GetType($"PhantomOverlay.Views.Pages.{item.Page}Page");
            try { page = type != null ? (PageBase)Activator.CreateInstance(type)! : new PlaceholderPage(L.T(item.Label)); }
            catch (Exception ex)
            {
                page = new PlaceholderPage(L.T(item.Label));
                AppLog.Error("App", $"Falha ao criar a tela {item.Page}", ex);
            }
            page.IsVisible = false;
            _pages[item.Page] = page;
            PageHost.Children.Add(page);
        }
    }

    /// <summary>Mostra uma tela pelo nome (ex.: "Bench"), marca o item no menu e abre a categoria dele.</summary>
    public void ShowPage(string name)
    {
        if (!_pages.TryGetValue(name, out var page)) return;
        if (_navButtons.TryGetValue(name, out var rb) && rb.IsChecked != true) { rb.IsChecked = true; return; } // volta por IsCheckedChanged

        foreach (var (key, p) in _pages) p.IsVisible = key == name;
        _current = name;
        Hub.Settings.LastPage = name;

        var item = Nav.AllItems.First(i => i.Page == name);
        string title = L.T(item.Label);
        if (_groupOf.TryGetValue(name, out var group))
        {
            group.IsChecked = true;
            title = $"{group.Content} · {title}";
        }
        TitlePage.Text = title;

        try { page.OnShown(); }
        catch (Exception ex) { AppLog.Error("App", $"Erro ao abrir {name}", ex); }
    }

    // ---------------- Rodapé do menu ----------------

    private void UpdateSidebar()
    {
        var m = Hub.Monitor;
        float? t = m.CpuTemperature, l = m.CpuLoad;
        SideTemp.Text = t is float ft ? Units.FormatTemp(ft, "0.#") : "—";
        SideLoad.Text = l is float fl ? $"{fl:0} %" : "—";
        SideGpuTemp.Text = Hub.MainGpuTemp() is float gt ? Units.FormatTemp(gt, "0.#") : "—";
        SideGpuLoad.Text = Hub.MainGpuLoad() is float gl ? $"{gl:0} %" : "—";
        SideStress.Text = L.T(Hub.TestStatus);
        UpdateCpuSensorWarning();
    }

    private void UpdateCpuSensorWarning()
    {
        if (OperatingSystem.IsLinux()) { UpdateLinuxSensorWarning(); return; }
        if (!Hub.SensorsReady || !OperatingSystem.IsWindows()) { CpuSensorWarn.IsVisible = false; return; }
        var p = Hub.Monitor.DiagnoseCpuSensors();
        CpuSensorWarn.IsVisible = p != SensorMonitor.CpuSensorProblem.None;
        CpuSensorWarnText.Text = p switch
        {
            SensorMonitor.CpuSensorProblem.NotElevated => L.T("Sem permissão de administrador."),
            SensorMonitor.CpuSensorProblem.PawnIOMissing => L.T("Falta o driver PawnIO."),
            SensorMonitor.CpuSensorProblem.ReadFailed => L.T("O driver não respondeu."),
            _ => ""
        };
    }

    /// <summary>NVIDIA sem NVML no Linux: driver livre (nouveau) ou nenhum driver; sem o proprietário não há leituras da GPU.</summary>
    private static LinuxGpu? NvidiaWithoutNvml() =>
        LinuxHardware.Gpus.FirstOrDefault(g => g.Ven == "10DE" && g.NvmlHandle == IntPtr.Zero);

    private void UpdateLinuxSensorWarning()
    {
        if (!Hub.SensorsReady || !Hub.GpusReady) { CpuSensorWarn.IsVisible = false; return; }
        if (Hub.Monitor.DiagnoseCpuSensors() == SensorMonitor.CpuSensorProblem.LinuxNoTempSensor)
        {
            CpuSensorWarn.IsVisible = true;
            CpuSensorWarnTitle.Text = L.T("Sem temperatura da CPU");
            CpuSensorWarnText.Text = L.F("Falta carregar o módulo {0} do kernel.", SensorMonitor.LinuxCpuTempModule);
            return;
        }
        if (NvidiaWithoutNvml() is { } nv)
        {
            CpuSensorWarn.IsVisible = true;
            CpuSensorWarnTitle.Text = L.T("Sem leituras da GPU NVIDIA");
            CpuSensorWarnText.Text = nv.Driver == "nvidia" ? L.T("O driver NVIDIA não respondeu.") : L.T("Falta o driver proprietário da NVIDIA.");
            return;
        }
        CpuSensorWarn.IsVisible = false;
    }

    private async Task FixLinuxSensors()
    {
        if (Hub.Monitor.DiagnoseCpuSensors() == SensorMonitor.CpuSensorProblem.LinuxNoTempSensor)
        {
            string module = SensorMonitor.LinuxCpuTempModule;
            string why = SensorMonitor.Explain(SensorMonitor.CpuSensorProblem.LinuxNoTempSensor);
            string manual = L.F("No terminal: sudo modprobe {0}\nPara carregar sempre ao ligar: echo {0} | sudo tee /etc/modules-load.d/{0}.conf", module);
            string? pkexec = new[] { "/usr/bin/pkexec", "/bin/pkexec" }.FirstOrDefault(File.Exists);
            if (pkexec == null) { await Dialogs.Info(why + "\n\n" + manual); return; }
            if (!await Dialogs.Confirm(why + "\n\n" + L.F(
                    "Carregar o módulo {0} agora? O sistema vai pedir sua senha, e o módulo também fica configurado para carregar ao ligar o PC.", module))) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(pkexec) { UseShellExecute = false };
                foreach (var a in new[] { "/bin/sh", "-c", $"modprobe {module} && echo {module} > /etc/modules-load.d/{module}.conf" })
                    psi.ArgumentList.Add(a);
                using var proc = System.Diagnostics.Process.Start(psi)!;
                await proc.WaitForExitAsync();
                if (proc.ExitCode != 0) { await Dialogs.Warn(L.T("O módulo não foi carregado (senha cancelada ou módulo indisponível neste kernel).") + "\n\n" + manual); return; }
            }
            catch (Exception ex) { await Dialogs.Warn(ex.Message + "\n\n" + manual); return; }
            Hub.Monitor.Refresh(); // as pastas hwmon são relidas a cada leitura: a temperatura já aparece
            UpdateSidebar();
            if (Hub.Monitor.CpuTemperature == null)
                await Dialogs.Info(L.T("O módulo foi carregado, mas a CPU ainda não informou temperatura. Reinicie o PC e abra o PhantomOverlay de novo."));
            return;
        }
        if (NvidiaWithoutNvml() is { } nv)
        {
            string text = nv.Driver == "nvidia"
                ? L.T("O driver proprietário da NVIDIA está carregado, mas a biblioteca de leitura dele (libnvidia-ml.so.1) não respondeu. Reinstale o driver pelo app \"Drivers adicionais\" (ou \"sudo ubuntu-drivers install\") e reinicie o PC.")
                : L.F("A placa {0} está usando o driver \"{1}\", que não informa temperatura, uso nem consumo. Instale o driver proprietário da NVIDIA pelo app \"Drivers adicionais\" (Ubuntu, Zorin, Mint, Pop!_OS) ou com \"sudo ubuntu-drivers install\", e reinicie o PC.",
                      nv.Name, nv.Driver.Length > 0 ? nv.Driver : L.T("nenhum"));
            string? tool = new[] { "/usr/bin/software-properties-gtk" }.FirstOrDefault(File.Exists);
            if (tool == null) { await Dialogs.Info(text); return; }
            if (!await Dialogs.Confirm(text + "\n\n" + L.T("Abrir \"Drivers adicionais\" agora?"))) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(tool) { UseShellExecute = false };
                psi.ArgumentList.Add("--open-tab=4");
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex) { await Dialogs.Warn(ex.Message); }
        }
    }

    private async void FixCpuSensors_Click(object? sender, RoutedEventArgs e)
    {
        if (OperatingSystem.IsLinux()) { await FixLinuxSensors(); return; }
        var p = Hub.Monitor.DiagnoseCpuSensors();
        string why = SensorMonitor.Explain(p);
        if (p != SensorMonitor.CpuSensorProblem.PawnIOMissing) { await Dialogs.Info(why); return; }

        // winget vem com o Windows 11 e com o Windows 10 atualizado (App Installer).
        string winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
        if (!File.Exists(winget))
        {
            await Dialogs.Warn(why + "\n\n" + L.T(
                "O instalador de pacotes do Windows (winget) não foi encontrado neste PC. Atualize o \"Instalador de Aplicativo\" pela Microsoft Store e use o botão de novo, ou instale o PawnIO (autor: namazso) manualmente."));
            return;
        }
        if (!await Dialogs.Confirm(why + "\n\n" + L.T(
                "Instalar o PawnIO agora? Vai abrir uma janela com o instalador do Windows (winget). Quando terminar, feche o PhantomOverlay e abra de novo."))) return;
        // O texto traduzido do echo não pode ter & | < > ^ %.
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            "/k winget install --id namazso.PawnIO -e --accept-package-agreements --accept-source-agreements" +
            " && echo. && echo " + L.T("Pronto! Feche esta janela e reabra o PhantomOverlay.")) { UseShellExecute = true });
    }

    // ---------------- Janela ----------------

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
            BeginMoveDrag(e);
    }

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Min_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        ThemeService.Apply(!ThemeService.IsLight);
        Hub.Settings.LightTheme = ThemeService.IsLight;
        Hub.Settings.Save();
        UpdateThemeButton();
    }

    public void RefreshThemeButton() => UpdateThemeButton();

    private void UpdateThemeButton()
    {
        ThemeIcon.Kind = ThemeService.IsLight ? MaterialIconKind.WeatherNight : MaterialIconKind.WeatherSunny;
        ToolTip.SetTip(BtnTheme, ThemeService.IsLight ? L.T("Modo escuro") : L.T("Modo claro"));
        TitleLogo.Source = new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(
            new Uri(ThemeService.IsLight ? "avares://PhantomOverlay/Assets/logo-dark.png" : "avares://PhantomOverlay/Assets/logo.png")));
    }

    // ---------------- Posição e tamanho salvos ----------------

    private void RestoreWindow()
    {
        var s = Hub.Settings;
        if (s.WindowWidth is double w && s.WindowHeight is double h && w >= MinWidth && h >= MinHeight)
        {
            Width = w; Height = h;
        }
        if (s.WindowX is int x && s.WindowY is int y)
        {
            // Só usa a posição salva se ainda cair numa tela (monitor pode ter sido desconectado).
            var p = new PixelPoint(x, y);
            if (Screens.All.Any(sc => sc.WorkingArea.Contains(new PixelPoint(x + 60, y + 20))))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = p;
            }
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void SaveWindow()
    {
        var s = Hub.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            s.WindowX = Position.X; s.WindowY = Position.Y;
            s.WindowWidth = Width; s.WindowHeight = Height;
        }
        try { s.Save(); } catch { }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveWindow();
        // Fechar esconde na bandeja; "Sair" (bandeja) encerra de verdade.
        if (!ReallyClose && App.TrayAvailable && Hub.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var p in _pages.Values)
            try { p.OnAppClosing(); } catch { }
        base.OnClosed(e);
    }
}
