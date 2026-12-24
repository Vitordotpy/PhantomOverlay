using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Material.Icons;
using PhantomOverlay.Services;
using PhantomOverlay.Share;
using PhantomOverlay.Share.Capture;
using PhantomOverlay.Share.Codec;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Compartilhar tela (issues #28 e #29). Três vistas na mesma página:
/// - Ajustes: hospedar (o que mostrar, qualidade, abrir a sala) e assistir (salas da rede, chave, código ou link).
/// - Transmitindo (sala aberta): prévia ao vivo do que sai, convite, quem está assistindo com EXPULSAR, estatísticas e
///   FECHAR SALA, por cima dos ajustes (que continuam valendo na hora).
/// - Assistindo: o vídeo ocupa o conteúdo, com tela cheia (F11), estatísticas (S), destacar numa janela, sair da sala e a
///   lista de quem assiste.
/// A transmissão e a sala continuam quando se navega para outra página: quem guarda é o ShareService (App) e o Core.
/// </summary>
public partial class SharePage : PageBase
{
    private bool _loading = true;
    private List<UpscaleWindow> _windows = new();
    private string _roomsSig = "", _viewersSig = "", _rosterSig = "";
    /// <summary>Assistindo, mas a pessoa pediu os ajustes (AJUSTES); volta ao vídeo pelo aviso no topo.</summary>
    private bool _setupWhileWatching;
    private ShareWatch? _shownWatch;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private WriteableBitmap? _previewBmp;
    private long _previewVersion = -1;

    public SharePage()
    {
        InitializeComponent();
        ShareService.StateChanged += () => { if (IsVisible) Refresh(); };
        Hub.Tick += () => { if (IsVisible) { RefreshRooms(); UpdateLive(); } };
        LinuxNote.IsVisible = OperatingSystem.IsLinux();
        WindowsNote.IsVisible = OperatingSystem.IsWindows();
        FillEncoders();
        if (string.IsNullOrWhiteSpace(TxtRoom.Text)) TxtRoom.Text = L.F("Sala de {0}", Environment.UserName is { Length: > 0 } u ? u : Environment.MachineName);
        if (string.IsNullOrWhiteSpace(TxtName.Text)) TxtName.Text = ShareService.DefaultViewerName();
        // O link aberto pelo sistema usa o nome escolhido aqui.
        TxtName.TextChanged += (_, _) => ShareService.SavedViewerName = ViewerName;
        ShareService.SavedViewerName = ViewerName;
        UpdateBitrateText();
        SizeChanged += (_, e) => Relayout(e.NewSize.Width);
        _previewTimer.Tick += (_, _) => UpdatePreview();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) UpdatePreviewWanted();
        };
        Video.FirstFrame += OnFirstFrame;
        _loading = false;
    }

    private bool _audioSynced;

    public override void OnShown()
    {
        FillMonitors();
        RefreshWindows();
        if (!ShareService.StartBrowsing(out var err)) { BrowseError.Text = err; BrowseError.IsVisible = true; }
        if (!_audioSynced)
        {
            _audioSynced = true;
            // Som e sensores de quem assiste: o que ficou salvo nesta página vale para a sala (teste: PHANTOM_SHARE_SENSORS=1).
            bool was = _loading;
            _loading = true;
            if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_SENSORS") == "1") BtnSensors.IsChecked = true;
            if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_MUTE") == "1") BtnMute.IsChecked = true;
            if (int.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_VOLUME"), out int vol)) SldVolume.Value = Math.Clamp(vol, 0, 100);
            _loading = was;
            ShareService.SetSensors(BtnSensors.IsChecked == true);
            ShareService.SetAudio(BtnMute.IsChecked == true, SldVolume.Value / 100);
        }
        Refresh();
        RefreshRooms();
    }

    public override void OnAppClosing() => ShareService.Shutdown();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Teclas da vista "Assistindo" (F11, S, Esc) valem na janela toda, antes dos botões.
        TopLevel.GetTopLevel(this)?.AddHandler(KeyDownEvent, OnWindowKey, RoutingStrategies.Tunnel);
        if (TopLevel.GetTopLevel(this) is MainWindow mw) mw.ImmersiveChanged += ApplyImmersive;
    }

    // Janela estreita: os dois cartões um embaixo do outro (lado a lado, cada um ficava com menos de 400 px), e a coluna
    // do convite da sala aberta passa para baixo da prévia.
    private bool? _narrow;
    private void Relayout(double width)
    {
        bool narrow = width < 980;
        if (_narrow == narrow) return;
        _narrow = narrow;
        Columns.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,14,*");
        Grid.SetColumn(RightColumn, narrow ? 0 : 2);
        Grid.SetRow(RightColumn, narrow ? 1 : 0);
        RightColumn.Margin = new Thickness(0, narrow ? 14 : 0, 0, 0);
        LiveGrid.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,18,340");
        LiveGrid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
        Grid.SetColumn(LiveSide, narrow ? 0 : 2);
        Grid.SetRow(LiveSide, narrow ? 1 : 0);
        LiveSide.Margin = new Thickness(0, narrow ? 18 : 0, 0, 0);
    }

    // ---------------- Fonte ----------------

    private void FillMonitors()
    {
        bool was = _loading;
        _loading = true;
        int keep = Math.Max(0, CmbMonitor.SelectedIndex);
        var items = ShareMonitors.List().Select(m => new ComboBoxItem
        {
            Content = L.F("Tela {0} ({1}×{2})", m.Index + 1, m.Width, m.Height),
            Tag = m.Index,
        }).ToList();
        CmbMonitor.ItemsSource = items;
        CmbMonitor.SelectedIndex = items.Count == 0 ? -1 : Math.Min(keep, items.Count - 1);
        CmbMonitor.PlaceholderText = items.Count == 0 ? L.T("Nenhum monitor encontrado") : null;
        _loading = was;
    }

    private void RefreshWindows()
    {
        bool was = _loading;
        _loading = true;
        var keep = (CmbWindow.SelectedItem as ComboBoxItem)?.Tag as UpscaleWindow;
        _windows = UpscaleService.VisibleWindows();
        var items = _windows.Select(w => new ComboBoxItem { Content = w.Title, Tag = w }).ToList();
        CmbWindow.ItemsSource = items;
        CmbWindow.SelectedItem = items.FirstOrDefault(i => keep != null && ((UpscaleWindow)i.Tag!).Window == keep.Window)
                                 ?? items.FirstOrDefault(i => UpscaleService.LastGame is { } g && ((UpscaleWindow)i.Tag!).Window == g.Window)
                                 ?? items.FirstOrDefault();
        CmbWindow.PlaceholderText = items.Count == 0 ? L.T("Nenhuma janela encontrada") : null;
        _loading = was;
    }

    private void BtnRefreshWindows_Click(object? sender, RoutedEventArgs e) => RefreshWindows();

    private ShareSource? CurrentSource()
    {
        if (RbSrcTest.IsChecked == true) return new ShareSource(ShareSourceKind.TestPattern, Title: L.T("Imagem de teste"));
        if (RbSrcWindow.IsChecked == true)
            return (CmbWindow.SelectedItem as ComboBoxItem)?.Tag is UpscaleWindow w ? new ShareSource(ShareSourceKind.Window, 0, w.Window, w.Title) : null;
        int mon = (CmbMonitor.SelectedItem as ComboBoxItem)?.Tag is int i ? i : 0;
        return new ShareSource(ShareSourceKind.Screen, mon, 0, L.F("Tela {0}", mon + 1));
    }

    private void Source_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is RadioButton { IsChecked: false }) return;
        ApplySource();
    }

    private void ApplySource()
    {
        if (ShareService.Host is { Running: true } h && CurrentSource() is { } s) h.UpdateSource(s);
    }

    private void Monitor_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (RbSrcScreen.IsChecked != true) RbSrcScreen.IsChecked = true;
        else ApplySource();
    }

    private void Window_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (RbSrcWindow.IsChecked != true) RbSrcWindow.IsChecked = true;
        else ApplySource();
    }

    // ---------------- Qualidade ----------------

    private void FillEncoders()
    {
        var items = new List<ComboBoxItem> { new() { Content = L.T("Automático (placa de vídeo, se houver)"), Tag = H264Encoders.Auto } };
        foreach (var id in H264Encoders.Order(H264Encoders.Auto))
            items.Add(new ComboBoxItem { Content = H264Encoders.Display(id), Tag = id });
        CmbEncoder.ItemsSource = items;
        CmbEncoder.SelectedIndex = 0;
    }

    private ShareQuality CurrentQuality() => new()
    {
        MaxHeight = RbRes720.IsChecked == true ? 720 : RbResSrc.IsChecked == true ? 0 : 1080,
        Fps = RbFps30.IsChecked == true ? 30 : 60,
        BitrateKbps = (int)Math.Round(SldBitrate.Value) * 1000,
        Encoder = (CmbEncoder.SelectedItem as ComboBoxItem)?.Tag as string ?? H264Encoders.Auto,
        Auto = ChkShareAuto.IsChecked == true,
        Audio = ChkShareAudio.IsChecked == true,
    };

    private void QualityCheck_Changed(object? sender, RoutedEventArgs e) => ApplyQuality();

    // ---------------- Som e sensores de quem assiste (#31) ----------------

    private void Sensors_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ShareService.SetSensors(BtnSensors.IsChecked == true);
    }

    private void Mute_Changed(object? sender, RoutedEventArgs e)
    {
        bool muted = BtnMute.IsChecked == true;
        MuteIcon.Kind = muted ? Material.Icons.MaterialIconKind.VolumeOff : Material.Icons.MaterialIconKind.VolumeHigh;
        if (!_loading) ShareService.SetAudio(muted, SldVolume.Value / 100);
    }

    private void Volume_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_loading && SldVolume != null) ShareService.SetAudio(BtnMute.IsChecked == true, SldVolume.Value / 100);
    }

    private void Quality_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is RadioButton { IsChecked: false }) return;
        ApplyQuality();
    }

    private void ApplyQuality()
    {
        if (!_loading && ShareService.Host is { Running: true } h) h.UpdateQuality(CurrentQuality());
    }

    private void Encoder_Changed(object? sender, SelectionChangedEventArgs e) => ApplyQuality();

    private void Bitrate_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        UpdateBitrateText();
        ApplyQuality();
    }

    private void UpdateBitrateText() => BitrateText.Text = L.F("{0} Mbit/s", (int)Math.Round(SldBitrate.Value));

    // ---------------- Abrir e fechar ----------------

    private void BtnToggle_Click(object? sender, RoutedEventArgs e)
    {
        ErrorText.IsVisible = false;
        if (ShareService.Hosting) { ShareService.StopHost(); Refresh(); return; }
        var src = CurrentSource();
        if (src == null)
        {
            ErrorText.Text = L.T("Escolha uma janela na lista.");
            ErrorText.IsVisible = true;
            return;
        }
        string room = string.IsNullOrWhiteSpace(TxtRoom.Text) ? Environment.MachineName : TxtRoom.Text.Trim();
        if (!ShareService.StartHost(src, CurrentQuality(), room, out var err))
        {
            ErrorText.Text = err;
            ErrorText.IsVisible = true;
        }
        _setupWhileWatching = ShareService.Watch != null;
        Refresh();
    }

    private void BtnNewKey_Click(object? sender, RoutedEventArgs e)
    {
        // Nova chave = sala nova: quem estava assistindo sai e precisa do convite novo.
        if (ShareService.Host is not { Running: true } h) return;
        var src = h.Source;
        var q = h.Quality;
        string room = h.RoomName;
        ShareService.StopHost();
        if (!ShareService.StartHost(src, q, room, out var err)) { ErrorText.Text = err; ErrorText.IsVisible = true; }
        Refresh();
    }

    private async void BtnCopyLog_Click(object? sender, RoutedEventArgs e)
    {
        // O mesmo filtro de PHANTOM_LOG_EXPORT (App.Shutdown), usado nos testes.
        bool ok = await LogsPage.CopyLog(this, x => x.Area == "Share" || x.Level == LogLevel.Error);
        CopyLogStatus.Text = ok ? L.T("Log copiado: cole na conversa com quem está ajudando.") : L.T("Não foi possível copiar.");
    }

    private async Task<bool> Copy(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            {
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, text);
                return true;
            }
        }
        catch { }
        return false;
    }

    private async void BtnCopyLink_Click(object? sender, RoutedEventArgs e)
    {
        if (ShareService.Host is not { Running: true } h) return;
        ShowCopied(await Copy(h.Invite(Share.Net.ShareNet.LocalAddresses().FirstOrDefault()?.Ip).Link));
    }

    // ---------------- Troca manual ----------------

    private async void BtnManualAnswer_Click(object? sender, RoutedEventArgs e)
    {
        ManualHostError.IsVisible = false;
        if (ShareService.Host is not { Running: true } h) return;
        string text = TxtManualRequest.Text ?? "";
        if (!Share.Net.ShareManualCode.LooksLikeRequest(text))
        {
            ManualHostError.Text = L.T("Cole o código de pedido (começa com PO-PEDIDO-).");
            ManualHostError.IsVisible = true;
            return;
        }
        try
        {
            string answer = await h.AnswerManualAsync(text);
            ManualAnswerText.Text = answer;
            ManualAnswerPanel.IsVisible = true;
            TxtManualRequest.Text = "";
            ShowManualCopied(await Copy(answer));
        }
        catch (Exception ex)
        {
            ManualHostError.Text = ex.Message;
            ManualHostError.IsVisible = true;
        }
    }

    private void ShowManualCopied(bool ok)
    {
        CopyStatus.Text = ok ? L.T("Resposta copiada: mande para quem pediu.") : L.T("Não foi possível copiar.");
        CopyStatus.IsVisible = true;
    }

    private async void BtnCopyManualAnswer_Click(object? sender, RoutedEventArgs e) => ShowManualCopied(await Copy(ManualAnswerText.Text ?? ""));

    private void BtnStartManual_Click(object? sender, RoutedEventArgs e)
    {
        JoinError.IsVisible = false;
        if (!ShareInvite.TryParse(TxtCode.Text, out var inv, out var err))
        {
            JoinError.Text = L.T("Para a troca manual, cole antes o link do convite ou a chave da sala.");
            JoinError.IsVisible = true;
            TxtCode.Focus();
            return;
        }
        ShareService.StartManual(inv.Key, ViewerName);
    }

    private void BtnWatchManual_Click(object? sender, RoutedEventArgs e)
    {
        if (ShareService.Watch is { } w && w.Key.Length > 0) ShareService.StartManual(w.Key, w.ViewerName);
    }

    private async void BtnCopyManualRequest_Click(object? sender, RoutedEventArgs e)
    {
        if (ShareService.Watch?.ManualRequest is not { } code) return;
        ManualViewerStatus.Text = await Copy(code) ? L.T("Pedido copiado: mande para quem hospeda.") : L.T("Não foi possível copiar.");
    }

    private void BtnManualConnect_Click(object? sender, RoutedEventArgs e)
    {
        if (!ShareService.SubmitManualAnswer(TxtManualAnswer.Text ?? "", out var err) && err != null) ManualViewerStatus.Text = err;
        else TxtManualAnswer.Text = "";
    }

    private void ShowCopied(bool ok)
    {
        CopyStatus.Text = ok ? L.T("Copiado: cole na conversa com quem vai assistir.") : L.T("Não foi possível copiar.");
        CopyStatus.IsVisible = true;
    }

    // ---------------- Estado ----------------

    private void Refresh()
    {
        var h = ShareService.Host;
        bool on = h?.Running == true;
        var w = ShareService.Watch;
        if (w != _shownWatch) { _shownWatch = w; _setupWhileWatching = false; _rosterSig = ""; }
        bool watchView = w != null && !_setupWhileWatching;
        SetupView.IsVisible = !watchView;
        WatchView.IsVisible = watchView;
        WatchBanner.IsVisible = w != null && !watchView;
        if (w != null) WatchBannerText.Text = L.F("Assistindo {0}", w.Title);
        if (!watchView && TopLevel.GetTopLevel(this) is MainWindow { Immersive: true } mw) mw.SetImmersive(false);

        StatusDot.Fill = new SolidColorBrush(Color.Parse(on ? "#3DDC84" : "#6B6B6B"));
        int watching = h?.Viewers.Count(v => v.State == "watching") ?? 0;
        StatusText.Text = on ? L.F("Sala aberta: {0} assistindo", watching) : L.T("Sala fechada");
        HostCardTitle.Text = on ? L.T("AJUSTES DA TRANSMISSÃO") : L.T("HOSPEDAR");
        HostStatus.IsVisible = !on;
        BtnToggle.IsVisible = !on;
        if (!on && ShareService.LastError is { } le) { ErrorText.Text = le; ErrorText.IsVisible = true; }
        LiveCard.IsVisible = on;
        if (on)
        {
            LiveTitle.Text = h!.RoomName;
            LiveSub.Text = watching == 0 ? L.T("Ninguém assistindo: a captura e a codificação estão paradas até alguém entrar.")
                                         : L.F("{0} assistindo", watching);
            KeyText.Text = h.Key;
            var addrs = Share.Net.ShareNet.LocalAddresses();
            LinkText.Text = h.Invite(addrs.FirstOrDefault()?.Ip).Link;
            CodeText.Text = L.F("Quem ainda está na v0.30 (só na mesma rede) usa o código {0}", h.InviteCode(addrs.FirstOrDefault()?.Ip));
            var (listening, total) = h.Relays;
            InternetText.Text = !h.Internet ? ""
                : !h.RelaysReady ? L.T("Pela internet: conectando nos relays...")
                : listening > 0 ? L.F("Pela internet: {0} de {1} relays ouvindo a sala.", listening, total)
                : L.T("Pela internet: nenhum relay respondeu. O link só funciona na mesma rede; de fora, use a troca manual abaixo.");
            if (h.Nat is { } nat)
                InternetText.Text += " " + (nat.MapMethod != null
                    ? L.F("O roteador abre portas ({0}).", nat.MapMethod)
                    : L.T("O roteador não abre portas (UPnP desligado ou sem suporte)."));
            NatWarning.Text = h.Nat switch
            {
                { Cgnat: true } => L.T("A sua internet está atrás de CGNAT (a operadora divide o mesmo IP entre vários clientes): quem está fora da sua rede talvez não consiga conectar direto. Se não der, peça para a outra pessoa hospedar."),
                { EndpointIndependent: false } => L.T("O seu roteador muda a porta para cada destino (NAT simétrico): de fora, a conexão direta talvez não dê. Ligue o UPnP no roteador ou peça para a outra pessoa hospedar."),
                { PublicIp: null } => L.T("O servidor STUN não respondeu: a internet deste PC pode estar bloqueando UDP."),
                _ => "",
            };
            NatWarning.IsVisible = NatWarning.Text.Length > 0;
            OtherAddresses.Text = addrs.Count > 1
                ? L.F("Outros endereços deste PC: {0}", string.Join(", ", addrs.Skip(1).Select(a =>
                    $"{a.Ip}:{h.Port}" + (a.Virtual ? " (" + L.F("rede virtual {0}", a.VirtualName) + ")" : ""))))
                : "";
            OtherAddresses.IsVisible = addrs.Count > 1;
            FirewallText.Text = ShareService.FirewallNote ?? "";
            FirewallText.IsVisible = ShareService.FirewallNote != null;
        }
        else CopyStatus.IsVisible = false;
        UpdatePreviewWanted();
        RefreshViewers();
        UpdateLive();
        RefreshWatch();
    }

    private void UpdateLive()
    {
        var h = ShareService.Host;
        var s = h?.Stats;
        var inv = CultureInfo.CurrentCulture;
        bool live = s != null && s.Viewers > 0 && s.Width > 0;
        StatRes.Text = live ? $"{s!.Width}×{s.Height}" : "—";
        StatFps.Text = live ? s!.CaptureFps.ToString("F0", inv) : "—";
        StatKbps.Text = live ? (s!.Kbps / 1000).ToString("F1", inv) : "—";
        StatEncMs.Text = live ? s!.EncodeMs.ToString("F1", inv) : "—";
        StatEncoder.Text = live && s!.Encoder.Length > 0
            ? H264Encoders.Display(s.Encoder) + (s.Hardware ? "" : " · " + L.T("software"))
            : h?.Running == true ? L.T("parado até alguém entrar") : "—";
        AutoNote.IsVisible = live && s!.AutoKbps > 0 && s.AutoKind != null;
        if (AutoNote.IsVisible)
            AutoNote.Text = L.F("Qualidade automática: {0} Mbit/s agora ({1}).", (s!.AutoKbps / 1000.0).ToString("F1", inv), s.AutoKind switch
            {
                "loss" => L.F("{0} perdeu {1}% dos pacotes", s.AutoViewer ?? "", s.AutoValue.ToString("0.#", inv)),
                "latency" => L.F("o vídeo de {0} atrasou {1} ms a mais", s.AutoViewer ?? "", s.AutoValue.ToString("0", inv)),
                _ => L.T("a rede melhorou"),
            });
        AudioNote.IsVisible = live && s!.Audio != null;
        if (AudioNote.IsVisible) AudioNote.Text = L.F("Som: {0}, Opus a 128 kbit/s.", s!.Audio!);
        EncoderNotes.Text = h?.EncoderNotes is { } n ? L.F("Não funcionaram: {0}", n) : "";
        EncoderNotes.IsVisible = h?.EncoderNotes != null;
        CiscoNotice.IsVisible = s?.Encoder == H264Encoders.OpenH264;
        if (h?.Running == true) RefreshViewers();
        if (ShareService.Watch != null) RefreshWatch();
    }

    private void RefreshViewers()
    {
        var list = ShareService.Host?.Viewers ?? new();
        var inv = CultureInfo.CurrentCulture;
        string sig = string.Join("|", list.Select(v => $"{v.Id}:{v.State}:{(int)(v.Kbps / 100)}:{v.Route}:{v.RelayedBy}"));
        if (sig == _viewersSig) return;
        _viewersSig = sig;
        NoViewers.IsVisible = list.Count == 0;
        ViewersTitle.Text = list.Count == 0 ? L.T("QUEM ESTÁ ASSISTINDO") : L.F("QUEM ESTÁ ASSISTINDO ({0})", list.Count);
        ViewerList.Children.Clear();
        foreach (var v in list)
        {
            var kick = new Button { Classes = { "outline" }, Content = L.T("EXPULSAR"), Padding = new Thickness(10, 5), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Tag = v.Id };
            kick.Click += (_, _) => ShareService.Host?.Kick(v.Id);
            string detail = v.State == "watching"
                ? (v.RelayedBy.Length > 0 ? L.F("repassado por {0}", v.RelayedBy)
                   : $"{(v.Kbps / 1000).ToString("F1", inv)} Mbit/s" + (v.Route != ShareRoute.Unknown ? " · " + ShareRoutes.Text(v.Route) : ""))
                  + (v.Via == "nostr" ? " · " + L.T("entrou pelo link") : v.Via == "manual" ? " · " + L.T("entrou pela troca manual") : "")
                : ShareHost.Describe(v.State);
            var info = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = v.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Classes = { "note" }, Text = (v.Address.Length > 0 ? v.Address + " · " : "") + detail },
                },
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { info } };
            Grid.SetColumn(kick, 1);
            g.Children.Add(kick);
            ViewerList.Children.Add(new Border { Classes = { "row" }, Child = g });
        }
    }

    // ---------------- Prévia de quem hospeda ----------------

    private void UpdatePreviewWanted()
    {
        bool want = IsVisible && SetupView.IsVisible && ShareService.Host is { Running: true };
        if (ShareService.Host is { } h) h.PreviewWanted = want;
        if (want && !_previewTimer.IsEnabled) _previewTimer.Start();
        else if (!want && _previewTimer.IsEnabled) _previewTimer.Stop();
        if (!want) _previewVersion = -1;
    }

    private unsafe void UpdatePreview()
    {
        var h = ShareService.Host;
        if (h == null) return;
        bool got = h.ReadPreview(ref _previewVersion, (data, w, ht) =>
        {
            if (_previewBmp == null || _previewBmp.PixelSize.Width != w || _previewBmp.PixelSize.Height != ht)
            {
                _previewBmp?.Dispose();
                _previewBmp = new WriteableBitmap(new PixelSize(w, ht), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }
            using var fb = _previewBmp.Lock();
            fixed (byte* src = data)
                for (int y = 0; y < ht; y++)
                    Buffer.MemoryCopy(src + (long)y * w * 4, (byte*)fb.Address + (long)y * fb.RowBytes, fb.RowBytes, w * 4);
        });
        if (!got) return;
        // Um bitmap só, trocado no lugar: o Image precisa ser avisado.
        PreviewImage.Source = null;
        PreviewImage.Source = _previewBmp;
        PreviewNote.IsVisible = false;
    }

    // ---------------- Assistindo ----------------

    private void RefreshWatch()
    {
        var w = ShareService.Watch;
        if (w == null)
        {
            Video.Attach(null);
            Video.Clear();
            return;
        }
        var c = w.Client;
        // Volume só quando a sala manda som (salas sem som ou de versões antigas não mandam).
        AudioBox.IsVisible = c.AudioActive;
        if (BtnSensors.IsChecked != ShareService.SensorsOn || BtnMute.IsChecked != ShareService.AudioMuted)
        {
            // A janela destacada muda pelo teclado (O, M): a página acompanha.
            bool was = _loading;
            _loading = true;
            BtnSensors.IsChecked = ShareService.SensorsOn;
            BtnMute.IsChecked = ShareService.AudioMuted;
            _loading = was;
        }
        bool detached = ShareService.Detached != null;
        Video.Attach(detached ? null : c);
        Video.IsVisible = !detached;
        DetachedNote.IsVisible = detached;
        Video.Status = w.Ended || !Video.HasFrame ? w.Status : "";
        if (ShareService.Detached is { } d) d.Video.Status = w.Ended || !d.Video.HasFrame ? w.Status : "";

        bool live = c.Connected && !w.Ended;
        WatchDot.Fill = new SolidColorBrush(Color.Parse(live ? "#3DDC84" : w.Ended ? "#FF5A5A" : "#FFC24B"));
        WatchState.Text = live ? L.T("ASSISTINDO") : w.Ended ? L.T("FORA DA SALA") : L.T("ENTRANDO");
        WatchTitle.Text = w.Title;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(c.HostName)) parts.Add(L.F("de {0}", c.HostName));
        if (live && c.RouteKind != ShareRoute.Unknown) parts.Add(c.Route);
        if (live && c.RelayingTo is { Count: > 0 } to) parts.Add(L.F("repassando para {0}", string.Join(", ", to)));
        WatchSub.Text = parts.Count > 0 ? string.Join(" · ", parts) : w.Target;
        LeaveText.Text = w.Ended ? L.T("VOLTAR") : L.T("SAIR DA SALA");
        BtnRetry.IsVisible = w.Ended && w.Retry != null;
        BtnWatchManual.IsVisible = w.Ended && w.Key.Length > 0 && w.Failure is ShareJoinFailure.RelaysDown or ShareJoinFailure.RoomSilent;
        bool manual = w.ManualRequest != null && !c.Connected && !w.Ended;
        ManualPanel.IsVisible = manual;
        if (manual)
        {
            ManualRequestText.Text = w.ManualRequest;
            if (!w.AwaitingAnswer) ManualViewerStatus.Text = w.Status;
            Video.Status = "";
        }
        BtnDetach.IsEnabled = live;
        RosterPanel.IsVisible = BtnRoster.IsChecked == true && !(TopLevel.GetTopLevel(this) is MainWindow { Immersive: true });

        var roster = c.Roster;
        string sig = string.Join("\n", roster) + "|" + c.HostName;
        if (sig != _rosterSig)
        {
            _rosterSig = sig;
            RosterHost.Text = string.IsNullOrEmpty(c.HostName) ? "" : L.F("Quem hospeda: {0}", c.HostName);
            RosterHost.IsVisible = RosterHost.Text.Length > 0;
            RosterButtonText.Text = roster.Count > 0 ? L.F("QUEM ASSISTE ({0})", roster.Count) : L.T("QUEM ASSISTE");
            RosterEmpty.IsVisible = roster.Count == 0;
            RosterList.Children.Clear();
            foreach (var name in roster)
                RosterList.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children =
                    {
                        new Material.Icons.Avalonia.MaterialIcon { Kind = MaterialIconKind.Account, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 },
                    },
                });
        }
    }

    private void OnFirstFrame()
    {
        RefreshWatch();
        // Teste: PHANTOM_SHARE_SHOT=arquivo.png salva a janela principal PHANTOM_SHARE_SHOT_AT segundos depois do 1º quadro.
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_SHOT") is { Length: > 0 } path)
        {
            if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_SHOT_STATS") == "1") Video.StatsVisible = true;
            double at = double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_SHOT_AT"), NumberStyles.Float, CultureInfo.InvariantCulture, out double a) ? a : 4;
            DispatcherTimer.RunOnce(() => ShareService.DevShotMainWindow(path), TimeSpan.FromSeconds(at));
        }
    }

    private void ApplyImmersive()
    {
        bool im = TopLevel.GetTopLevel(this) is MainWindow { Immersive: true };
        WatchView.Margin = im ? new Thickness(0) : new Thickness(36, 26, 36, 24);
        WatchBar.IsVisible = !im;
        VideoFrame.CornerRadius = new CornerRadius(im ? 0 : 14);
        VideoFrame.BorderThickness = new Thickness(im ? 0 : 1);
        RefreshWatch();
    }

    private void ToggleFullScreen()
    {
        if (TopLevel.GetTopLevel(this) is MainWindow mw && ShareService.Watch != null) mw.SetImmersive(!mw.Immersive);
    }

    private void OnWindowKey(object? sender, KeyEventArgs e)
    {
        if (!IsVisible || !WatchView.IsVisible || ShareService.Watch == null) return;
        if (e.Source is TextBox) return;
        if (e.Key == Key.F11 || (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Alt))) { ToggleFullScreen(); e.Handled = true; }
        else if (e.Key == Key.Escape && TopLevel.GetTopLevel(this) is MainWindow { Immersive: true } mw) { mw.SetImmersive(false); e.Handled = true; }
        else if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.None) { Video.StatsVisible = !Video.StatsVisible; e.Handled = true; }
        else if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.None) { BtnSensors.IsChecked = BtnSensors.IsChecked != true; e.Handled = true; }
        else if (e.Key == Key.M && e.KeyModifiers == KeyModifiers.None) { BtnMute.IsChecked = BtnMute.IsChecked != true; e.Handled = true; }
    }

    private void Video_DoubleTapped(object? sender, TappedEventArgs e) => ToggleFullScreen();
    private void BtnFullScreen_Click(object? sender, RoutedEventArgs e) => ToggleFullScreen();
    private void BtnStats_Click(object? sender, RoutedEventArgs e) => Video.StatsVisible = !Video.StatsVisible;
    private void BtnDetach_Click(object? sender, RoutedEventArgs e) => ShareService.Detach();
    private void BtnAttach_Click(object? sender, RoutedEventArgs e) => ShareService.Detached?.Close();
    private void Roster_Changed(object? sender, RoutedEventArgs e) { if (!_loading) RefreshWatch(); }
    private void BtnLeave_Click(object? sender, RoutedEventArgs e) => ShareService.Leave();
    private void BtnRetry_Click(object? sender, RoutedEventArgs e) => ShareService.Watch?.Retry?.Invoke();

    private void BtnShowSetup_Click(object? sender, RoutedEventArgs e)
    {
        _setupWhileWatching = true;
        Refresh();
    }

    private void BtnShowWatch_Click(object? sender, RoutedEventArgs e)
    {
        _setupWhileWatching = false;
        Refresh();
    }

    // ---------------- Salas da rede e entrar ----------------

    private void RefreshRooms()
    {
        var rooms = ShareService.Rooms;
        string sig = string.Join("|", rooms.Select(r => $"{r.RoomId}:{r.Name}:{r.Endpoint}"));
        if (sig == _roomsSig) return;
        _roomsSig = sig;
        NoRooms.Text = L.T("Nenhuma sala na rede local agora. Se quem hospeda está em outra casa, cole o link do convite abaixo.");
        NoRooms.IsVisible = rooms.Count == 0;
        RoomList.Children.Clear();
        foreach (var r in rooms)
        {
            var join = new Button { Classes = { "primary" }, Content = L.T("ENTRAR"), Padding = new Thickness(16, 7), VerticalAlignment = VerticalAlignment.Center };
            join.Click += (_, _) => JoinRoom(r);
            var info = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = r.Name.Length > 0 ? r.Name : r.HostName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Classes = { "note" }, Text = $"{r.HostName} · {r.Endpoint}" },
                },
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { info } };
            var icon = new Material.Icons.Avalonia.MaterialIcon { Kind = MaterialIconKind.MonitorShare, Width = 20, Height = 20, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            g.Children.Insert(0, icon);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(join, 2);
            g.Children.Add(join);
            RoomList.Children.Add(new Border { Classes = { "row" }, Child = g });
        }
    }

    private string ViewerName => string.IsNullOrWhiteSpace(TxtName.Text) ? ShareService.DefaultViewerName() : TxtName.Text.Trim();

    private void JoinRoom(ShareRoomInfo r)
    {
        JoinError.IsVisible = false;
        string text = TxtCode.Text ?? "";
        string? key = ShareCode.NormalizeKey(text);
        if (key == null && ShareCode.TryParse(text, out _, out _, out var k2, out _)) key = k2;
        if (key == null)
        {
            JoinError.Text = L.T("Digite a chave da sala (16 letras e números) no campo acima e clique em ENTRAR na sala.");
            JoinError.IsVisible = true;
            TxtCode.Focus();
            return;
        }
        ShareService.JoinInvite(new ShareInvite(key, r.Address, r.Port, r.Name), ViewerName);
    }

    private void BtnJoinCode_Click(object? sender, RoutedEventArgs e)
    {
        JoinError.IsVisible = false;
        if (!ShareInvite.TryParse(TxtCode.Text, out var inv, out var err))
        {
            JoinError.Text = err;
            JoinError.IsVisible = true;
            return;
        }
        // Só a chave e uma sala só na lista, de uma versão que não manda o rótulo da chave (v0.30): entra nela.
        if (inv.LanHost == null && ShareService.Rooms is { Count: 1 } rooms && rooms[0].KeyTag.Length == 0)
            inv = inv with { LanHost = rooms[0].Address, LanPort = rooms[0].Port, RoomName = rooms[0].Name };
        ShareService.JoinInvite(inv, ViewerName);
    }
}
