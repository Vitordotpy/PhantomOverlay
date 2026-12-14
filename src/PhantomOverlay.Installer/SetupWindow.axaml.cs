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
        UiTranslator.Apply(this);
        _o = o;
        _uninstallMode = o.Uninstall;
        _payload = Payload.Exists;
        _existing = Platform.FindExisting();
        _uninstallDir = _uninstallMode ? SetupEngine.ResolveUninstallDir(o.Dir) : null;
        _steps = _uninstallMode
            ? new[] { L.T("Confirmar"), L.T("Remoção"), L.T("Pronto") }
            : new[] { L.T("Bem-vindo"), L.T("Opções"), L.T("Instalação"), L.T("Pronto") };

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
        Title = _uninstallMode ? L.T("Desinstalar o PhantomOverlay") : L.T("Instalar o PhantomOverlay");
        TitleMode.Text = _uninstallMode ? L.T("Desinstalador") : L.T("Instalador");
        HeaderSub.Text = _uninstallMode
            ? L.F("Desinstalador · versão {0}", (_uninstallDir != null ? Platform.ReadInstalledVersion(_uninstallDir) : null) ?? _existing?.Version ?? v)
            : L.F("Instalador · versão {0}", v);

        foreach (var text in new[]
                 {
                     L.T("Sensores de CPU, GPU, memória e discos em tempo real"),
                     L.T("Overlay de FPS por cima dos jogos (Ctrl + Shift + O)"),
                     L.T("PHANTOM BENCH, stress tests e detector de gargalo"),
                     L.T("Atualiza sozinho quando sai uma versão nova"),
                 })
            Bullets.Children.Add(Bullet(text));

        if (_existing != null)
        {
            int cmp = Platform.CompareVersions(v, _existing.Version);
            string what = cmp > 0 ? L.F("Ela será atualizada para a versão {0}.", v)
                : cmp == 0 ? L.T("Você pode reinstalá-la (mesma versão).")
                : L.F("Atenção: a versão instalada é mais nova que esta ({0}).", v);
            ExistingText.Text = L.F("O PhantomOverlay {0} já está instalado em {1}.", _existing.Version ?? "", _existing.Dir).Replace("  ", " ")
                                + " " + what + " " + L.T("Suas configurações e histórico são mantidos.");
            ExistingNote.IsVisible = true;
        }
        if (!_payload)
        {
            PayloadText.Text = L.T("Pacote ausente (payload ausente): este instalador foi compilado sem o PhantomOverlay embutido e não pode instalar. Gere-o com publicar.bat / publicar.sh ou baixe-o da página de releases.");
            PayloadNote.IsVisible = true;
        }

        DirBox.Text = _o.Dir ?? _existing?.Dir ?? Platform.DefaultInstallDir;
        long mb = 0;
        if (_payload) try { mb = Payload.Inspect().Bytes / 1048576; } catch { }
        SpaceText.Text = mb > 0 ? L.F("Espaço necessário: cerca de {0} MB", mb) : "";
        if (_existing != null && _o.Dir == null)
            ChkDesktop.IsChecked = Platform.IsWindows ? WinIntegration.DesktopShortcutExists : LinuxIntegration.DesktopShortcutExists;
        if (_o.NoDesktop) ChkDesktop.IsChecked = false;
        if (_o.NoLaunch) ChkLaunch.IsChecked = false;
        KeepDataText.Text = L.F("Suas configurações ficam em {0} e não são alteradas pela instalação.", Platform.UserDataDir);

        UninstallText.Text = _uninstallDir != null
            ? (Platform.IsWindows
                ? L.F("O PhantomOverlay será removido de {0}, junto com os atalhos, a entrada em Aplicativos instalados e o início automático com o Windows.", _uninstallDir)
                : L.F("O PhantomOverlay será removido de {0}, junto com os atalhos, o item do menu de aplicativos e o início automático.", _uninstallDir))
            : L.T("Nenhuma instalação do PhantomOverlay foi encontrada neste computador.");
        PurgeHint.Text = L.F("Remove a pasta {0}. Deixe desmarcado para manter tudo caso instale de novo.", Platform.UserDataDir);
        ChkPurge.IsVisible = PurgeHint.IsVisible = _uninstallDir != null;
        ErrorLog.Text = L.F("Detalhes no registro: {0}", LogFile.DefaultPath);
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

    private bool IsUpgrade => _existing != null && Platform.CompareVersions(Platform.SetupVersion, _existing.Version) > 0;

    private string InstallVerb =>
        _existing == null ? L.T("Instalar")
        : IsUpgrade ? L.T("Atualizar")
        : L.T("Reinstalar");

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
        BtnCancel.Content = p == Page.Error ? L.T("Fechar") : L.T("Cancelar");
        BtnBack.IsVisible = p == Page.Options || (p == Page.Error && !_uninstallMode);
        BtnNext.IsVisible = p != Page.Progress;
        BtnNext.IsEnabled = true;
        BtnClose.IsEnabled = p != Page.Progress;

        switch (p)
        {
            case Page.Welcome:
                BtnNext.Content = L.T("Próximo");
                BtnNext.IsEnabled = _payload;
                break;
            case Page.Options:
                BtnNext.Content = InstallVerb;
                break;
            case Page.Uninstall:
                BtnNext.Content = L.T("Desinstalar");
                BtnNext.IsEnabled = _uninstallDir != null;
                break;
            case Page.Done:
                BtnNext.Content = _uninstallMode ? L.T("Fechar") : L.T("Concluir");
                break;
            case Page.Error:
                BtnNext.Content = L.T("Tentar de novo");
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
                Title = L.T("Escolha onde instalar o PhantomOverlay"), AllowMultiple = false,
            });
            if (list.Count == 0 || list[0].TryGetLocalPath() is not string chosen) return;
            chosen = Platform.Normalize(chosen);
            // Sempre uma subpasta própria: uma atualização nunca deve trocar uma pasta com outros arquivos do usuário.
            if (!string.Equals(Path.GetFileName(chosen), Platform.AppName, StringComparison.OrdinalIgnoreCase))
                chosen = Path.Combine(chosen, Platform.AppName);
            DirBox.Text = chosen;
        }
        catch (Exception ex) { LogFile.Write(L.F("Seletor de pasta: {0}", ex.Message)); }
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
            ShowError(L.T("Escolha uma pasta válida."));
            return;
        }

        bool desktop = ChkDesktop.IsChecked == true, launch = ChkLaunch.IsChecked == true;
        ProgressTitle.Text = IsUpgrade ? L.T("Atualizando...") : L.T("Instalando...");
        Bar.Value = 0; ProgressText.Text = "";
        _busy = true;
        Show(Page.Progress);
        try
        {
            var req = new InstallRequest(dir, desktop, _o.Pid, _existing);
            _installedExe = await Task.Run(() => SetupEngine.Install(req, Report, LogFile.Write));
            if (launch) SetupEngine.Launch(_installedExe, LogFile.Write);
            DoneTitle.Text = L.T("Tudo pronto!");
            string where = Path.GetDirectoryName(_installedExe) ?? _installedExe;
            DoneText.Text = (launch ? L.T("O PhantomOverlay já está abrindo.") + " " : "") +
                            (Platform.IsWindows
                                ? L.F("Ele foi instalado em {0} e aparece no Menu Iniciar.", where)
                                : L.F("Ele foi instalado em {0} e aparece no menu de aplicativos (comando: phantomoverlay).", where));
            _busy = false;
            Show(Page.Done);
        }
        catch (Exception ex)
        {
            _busy = false;
            LogFile.Write(L.T("ERRO: ") + ex);
            ErrorTitle.Text = L.T("Não foi possível instalar");
            ShowError(ex is InstallException ? ex.Message : L.F("Erro inesperado: {0}", ex.Message));
        }
    }

    private async Task RunUninstall()
    {
        if (_uninstallDir == null) return;
        bool purge = ChkPurge.IsChecked == true;
        ProgressTitle.Text = L.T("Desinstalando...");
        Bar.Value = 0; ProgressText.Text = "";
        _busy = true;
        Show(Page.Progress);
        try
        {
            await Task.Run(() => SetupEngine.Uninstall(_uninstallDir, purge, _o.Pid, Report, LogFile.Write));
            DoneTitle.Text = L.T("PhantomOverlay removido");
            DoneText.Text = purge
                ? L.T("O programa e as suas configurações foram apagados.")
                : L.F("O programa foi removido. Suas configurações continuam em {0}.", Platform.UserDataDir);
            _busy = false;
            Show(Page.Done);
        }
        catch (Exception ex)
        {
            _busy = false;
            LogFile.Write(L.T("ERRO: ") + ex);
            ErrorTitle.Text = L.T("Não foi possível desinstalar");
            ShowError(ex is InstallException ? ex.Message : L.F("Erro inesperado: {0}", ex.Message));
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
                case "progress": ProgressTitle.Text = L.T("Instalando..."); Bar.Value = 46; ProgressText.Text = L.F("Copiando arquivos... {0}/{1}", 212, 460); Show(Page.Progress); break;
                case "done": DoneText.Text = L.T("O PhantomOverlay já está abrindo.") + " " + L.F("Ele foi instalado em {0} e aparece no Menu Iniciar.", DirBox.Text); Show(Page.Done); break;
                case "error": ShowError(L.F("A pasta escolhida já tem outros arquivos:\n{0}\n\nEscolha uma pasta vazia (ou a pasta onde o PhantomOverlay já está instalado).", @"C:\Exemplo")); break;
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
