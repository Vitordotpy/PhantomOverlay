using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Path = System.IO.Path;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace PhantomOverlay.Installer;

public partial class SetupWindow : Window
{
    private enum Page { Welcome, Options, Progress, Done, Error, Uninstall }

    private readonly SetupOptions _o;
    private readonly bool _uninstallMode;
    private readonly ExistingInstall? _existing;
    private readonly string? _uninstallDir;
    private readonly bool _payload;
    private Page _page;
    private bool _busy;
    private string? _installedExe;
    private readonly string[] _steps;

    public SetupWindow() : this(new SetupOptions()) { } // designer

    public SetupWindow(SetupOptions o)
    {
        InitializeComponent();
        _o = o;
        _uninstallMode = o.Uninstall;
        _payload = Payload.Exists;
        _existing = Platform.FindExisting();
        _uninstallDir = _uninstallMode ? SetupEngine.ResolveUninstallDir(o.Dir) : null;
        _steps = _uninstallMode
            ? new[] { "Confirmar", "Remoção", "Pronto" }
            : new[] { "Bem-vindo", "Opções", "Instalação", "Pronto" };

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1) BeginMoveDrag(e);
        };
        BtnClose.Click += (_, _) => Close();
        BtnCancel.Click += (_, _) => Close();
        BtnBack.Click += Back_Click;
        BtnNext.Click += Next_Click;
        BtnBrowse.Click += Browse_Click;
        Closing += (_, e) => { if (_busy) e.Cancel = true; };

        Fill();
        Show(_uninstallMode ? Page.Uninstall : Page.Welcome);

        if (o.Screenshot != null) Opened += async (_, _) => await DevScreenshot(o.Screenshot, o.ScreenshotPage);
    }

    // ---------------------------------------------------------------- conteúdo

    private void Fill()
    {
        string v = Platform.SetupVersion;
        Title = _uninstallMode ? "Desinstalar o PhantomOverlay" : "Instalar o PhantomOverlay";
        TitleMode.Text = _uninstallMode ? "Desinstalador" : "Instalador";
        HeaderSub.Text = _uninstallMode
            ? $"Desinstalador · versão {(_uninstallDir != null ? Platform.ReadInstalledVersion(_uninstallDir) : null) ?? _existing?.Version ?? v}"
            : $"Instalador · versão {v}";

        foreach (var text in new[]
                 {
                     "Sensores de CPU, GPU, memória e discos em tempo real",
                     "Overlay de FPS por cima dos jogos (Ctrl + Shift + O)",
                     "PHANTOM BENCH, stress tests e detector de gargalo",
                     "Atualiza sozinho quando sai uma versão nova",
                 })
            Bullets.Children.Add(Bullet(text));

        if (_existing != null)
        {
            int cmp = Platform.CompareVersions(v, _existing.Version);
            string what = cmp > 0 ? $"Ela será atualizada para a versão {v}."
                : cmp == 0 ? "Você pode reinstalá-la (mesma versão)."
                : $"Atenção: a versão instalada é mais nova que esta ({v}).";
            ExistingText.Text = $"O PhantomOverlay {_existing.Version ?? ""} já está instalado em {_existing.Dir}. {what} " +
                                "Suas configurações e histórico são mantidos.";
            ExistingNote.IsVisible = true;
        }
        if (!_payload)
        {
            PayloadText.Text = "Pacote ausente (payload ausente): este instalador foi compilado sem o PhantomOverlay embutido " +
                               "e não pode instalar. Gere-o com publicar.bat / publicar.sh ou baixe-o da página de releases.";
            PayloadNote.IsVisible = true;
        }

        DirBox.Text = _o.Dir ?? _existing?.Dir ?? Platform.DefaultInstallDir;
        long mb = 0;
        if (_payload) try { mb = Payload.Inspect().Bytes / 1048576; } catch { }
        SpaceText.Text = mb > 0 ? $"Espaço necessário: cerca de {mb} MB" : "";
        if (_existing != null && _o.Dir == null)
            ChkDesktop.IsChecked = Platform.IsWindows ? WinIntegration.DesktopShortcutExists : LinuxIntegration.DesktopShortcutExists;
        if (_o.NoDesktop) ChkDesktop.IsChecked = false;
        if (_o.NoLaunch) ChkLaunch.IsChecked = false;
        KeepDataText.Text = $"Suas configurações ficam em {Platform.UserDataDir} e não são alteradas pela instalação.";

        UninstallText.Text = _uninstallDir != null
            ? $"O PhantomOverlay será removido de {_uninstallDir}, junto com os atalhos, " +
              (Platform.IsWindows ? "a entrada em Aplicativos instalados e o início automático com o Windows."
                                  : "o item do menu de aplicativos e o início automático.")
            : "Nenhuma instalação do PhantomOverlay foi encontrada neste computador.";
        PurgeHint.Text = $"Remove a pasta {Platform.UserDataDir}. Deixe desmarcado para manter tudo caso instale de novo.";
        ChkPurge.IsVisible = PurgeHint.IsVisible = _uninstallDir != null;
        ErrorLog.Text = $"Detalhes no registro: {LogFile.DefaultPath}";
    }

    private Control Bullet(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var check = new ShapePath
        {
            Data = Geometry.Parse("M 0 4 L 3.5 7.5 L 10 0"),
            StrokeThickness = 1.8,
            VerticalAlignment = VerticalAlignment.Center,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        };
        check.Bind(Shape.StrokeProperty, this.GetResourceObservable("Fg"));
        row.Children.Add(check);
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private string InstallVerb =>
        _existing == null ? "Instalar"
        : Platform.CompareVersions(Platform.SetupVersion, _existing.Version) > 0 ? "Atualizar"
        : "Reinstalar";

    // ---------------------------------------------------------------- navegação

    private void Show(Page p)
    {
        _page = p;
        PageWelcome.IsVisible = p == Page.Welcome;
        PageOptions.IsVisible = p == Page.Options;
        PageProgress.IsVisible = p == Page.Progress;
        PageDone.IsVisible = p == Page.Done;
        PageError.IsVisible = p == Page.Error;
        PageUninstall.IsVisible = p == Page.Uninstall;

        BtnCancel.IsVisible = p is Page.Welcome or Page.Options or Page.Uninstall or Page.Error;
        BtnCancel.Content = p == Page.Error ? "Fechar" : "Cancelar";
        BtnBack.IsVisible = p == Page.Options || (p == Page.Error && !_uninstallMode);
        BtnNext.IsVisible = p != Page.Progress;
        BtnNext.IsEnabled = true;
        BtnClose.IsEnabled = p != Page.Progress;

        switch (p)
        {
            case Page.Welcome:
                BtnNext.Content = "Próximo";
                BtnNext.IsEnabled = _payload;
                break;
            case Page.Options:
                BtnNext.Content = InstallVerb;
                break;
            case Page.Uninstall:
                BtnNext.Content = "Desinstalar";
                BtnNext.IsEnabled = _uninstallDir != null;
                break;
            case Page.Done:
                BtnNext.Content = _uninstallMode ? "Fechar" : "Concluir";
                break;
            case Page.Error:
                BtnNext.Content = "Tentar de novo";
                break;
        }

        int step = _uninstallMode
            ? p switch { Page.Uninstall => 0, Page.Progress or Page.Error => 1, _ => 2 }
            : p switch { Page.Welcome => 0, Page.Options => 1, Page.Progress or Page.Error => 2, _ => 3 };
        DrawSteps(step, p == Page.Done);
        if (BtnNext.IsVisible && BtnNext.IsEnabled) BtnNext.Focus();
    }

    private void DrawSteps(int current, bool allDone)
    {
        Stepper.Children.Clear();
        Stepper.ColumnDefinitions.Clear();
        for (int i = 0; i < _steps.Length; i++)
        {
            if (i > 0) Stepper.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Stepper.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        }
        for (int i = 0; i < _steps.Length; i++)
        {
            bool done = i < current || allDone, active = i == current && !allDone;
            var circle = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            };
            circle.Bind(Border.BorderBrushProperty, this.GetResourceObservable(done || active ? "Fg" : "LineStrong"));
            circle.Bind(Border.BackgroundProperty, this.GetResourceObservable(active ? "Fg" : "Card"));
            if (done)
            {
                var check = new ShapePath
                {
                    Data = Geometry.Parse("M 0 4 L 3.5 7.5 L 10 0"), StrokeThickness = 1.8,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                };
                check.Bind(Shape.StrokeProperty, this.GetResourceObservable("Fg"));
                circle.Child = check;
            }
            else
            {
                var num = new TextBlock
                {
                    Text = (i + 1).ToString(), FontSize = 11, FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
                num.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(active ? "Ink" : "Muted"));
                circle.Child = num;
            }
            var label = new TextBlock
            {
                Text = _steps[i], FontSize = 12, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            };
            label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(active || done ? "Fg" : "Muted"));
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Children = { circle, label } };
            Grid.SetColumn(cell, i * 2);
            Stepper.Children.Add(cell);

            if (i > 0)
            {
                var line = new Border { Height = 1, Margin = new Thickness(14, 0), VerticalAlignment = VerticalAlignment.Center };
                line.Bind(Border.BackgroundProperty, this.GetResourceObservable(i <= current || allDone ? "Muted" : "Line"));
                Grid.SetColumn(line, i * 2 - 1);
                Stepper.Children.Add(line);
            }
        }
    }

    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (_page is Page.Options or Page.Error) Show(_page == Page.Error ? Page.Options : Page.Welcome);
    }

    private async void Next_Click(object? sender, RoutedEventArgs e)
    {
        switch (_page)
        {
            case Page.Welcome: Show(Page.Options); break;
            case Page.Options: await RunInstall(); break;
            case Page.Uninstall: await RunUninstall(); break;
            case Page.Error: await (_uninstallMode ? RunUninstall() : RunInstall()); break;
            case Page.Done: Close(); break;
        }
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var list = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Escolha onde instalar o PhantomOverlay", AllowMultiple = false,
            });
            if (list.Count == 0 || list[0].TryGetLocalPath() is not string chosen) return;
            chosen = Platform.Normalize(chosen);
            // Sempre uma subpasta própria: uma atualização nunca deve trocar uma pasta com outros arquivos do usuário.
            if (!string.Equals(Path.GetFileName(chosen), Platform.AppName, StringComparison.OrdinalIgnoreCase))
                chosen = Path.Combine(chosen, Platform.AppName);
            DirBox.Text = chosen;
        }
        catch (Exception ex) { LogFile.Write($"Seletor de pasta: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- ações

    private void Report(double pct, string text) => Dispatcher.UIThread.Post(() =>
    {
        Bar.Value = pct;
        ProgressText.Text = text;
    });

    private async Task RunInstall()
    {
        string dir = (DirBox.Text ?? "").Trim().Trim('"');
        try { dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir)); } catch { dir = ""; }
        if (dir.Length == 0 || !Path.IsPathRooted(dir))
        {
            ShowError("Escolha uma pasta válida.");
            return;
        }

        bool desktop = ChkDesktop.IsChecked == true, launch = ChkLaunch.IsChecked == true;
        ProgressTitle.Text = _existing != null && InstallVerb == "Atualizar" ? "Atualizando..." : "Instalando...";
        Bar.Value = 0; ProgressText.Text = "";
        _busy = true;
        Show(Page.Progress);
        try
        {
            var req = new InstallRequest(dir, desktop, _o.Pid, _existing);
            _installedExe = await Task.Run(() => SetupEngine.Install(req, Report, LogFile.Write));
            if (launch) SetupEngine.Launch(_installedExe, LogFile.Write);
            DoneTitle.Text = "Tudo pronto!";
            DoneText.Text = (launch ? "O PhantomOverlay já está abrindo. " : "") +
                            $"Ele foi instalado em {Path.GetDirectoryName(_installedExe)} e aparece no " +
                            (Platform.IsWindows ? "Menu Iniciar." : "menu de aplicativos (comando: phantomoverlay).");
            _busy = false;
            Show(Page.Done);
        }
        catch (Exception ex)
        {
            _busy = false;
            LogFile.Write("ERRO: " + ex);
            ErrorTitle.Text = "Não foi possível instalar";
            ShowError(ex is InstallException ? ex.Message : $"Erro inesperado: {ex.Message}");
        }
    }

    private async Task RunUninstall()
    {
        if (_uninstallDir == null) return;
        bool purge = ChkPurge.IsChecked == true;
        ProgressTitle.Text = "Desinstalando...";
        Bar.Value = 0; ProgressText.Text = "";
        _busy = true;
        Show(Page.Progress);
        try
        {
            await Task.Run(() => SetupEngine.Uninstall(_uninstallDir, purge, _o.Pid, Report, LogFile.Write));
            DoneTitle.Text = "PhantomOverlay removido";
            DoneText.Text = purge
                ? "O programa e as suas configurações foram apagados."
                : $"O programa foi removido. Suas configurações continuam em {Platform.UserDataDir}.";
            _busy = false;
            Show(Page.Done);
        }
        catch (Exception ex)
        {
            _busy = false;
            LogFile.Write("ERRO: " + ex);
            ErrorTitle.Text = "Não foi possível desinstalar";
            ShowError(ex is InstallException ? ex.Message : $"Erro inesperado: {ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        Show(Page.Error);
    }

    // ---------------------------------------------------------------- desenvolvimento

    /// <summary>--screenshot arquivo.png [welcome|options|progress|done|error|uninstall]: salva a janela e fecha.</summary>
    private async Task DevScreenshot(string path, string? page)
    {
        try
        {
            switch (page?.ToLowerInvariant())
            {
                case "options": Show(Page.Options); break;
                case "progress": ProgressTitle.Text = "Instalando..."; Bar.Value = 46; ProgressText.Text = "Copiando arquivos... 212/460"; Show(Page.Progress); break;
                case "done": DoneText.Text = $"O PhantomOverlay já está abrindo. Ele foi instalado em {DirBox.Text} e aparece no Menu Iniciar."; Show(Page.Done); break;
                case "error": ShowError("A pasta escolhida já tem outros arquivos:\nC:\\Exemplo\n\nEscolha uma pasta vazia."); break;
                case "uninstall": break;
                default: Show(Page.Welcome); break;
            }
            await Task.Delay(1200);
            var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
            using var bmp = new RenderTargetBitmap(size);
            bmp.Render(this);
#pragma warning disable CS0618 // só ferramenta de desenvolvimento; o padrão (PNG) basta
            await using (var fs = File.Create(path)) bmp.Save(fs);
#pragma warning restore CS0618
        }
        catch (Exception ex) { await File.WriteAllTextAsync(path + ".err.txt", ex.ToString()); }
        Close();
    }
}
