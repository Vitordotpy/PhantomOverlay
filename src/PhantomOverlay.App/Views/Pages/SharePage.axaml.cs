using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using PhantomOverlay.Services;
using PhantomOverlay.Share;
using PhantomOverlay.Share.Capture;
using PhantomOverlay.Share.Codec;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Compartilhar tela (issue #28, fase 1: LAN). Hospedar: o que mostrar (tela, janela ou imagem de teste), a qualidade
/// (720p/1080p/original, 30/60 FPS, taxa de bits, codificador), abrir/fechar a sala, o convite (chave e código) e quem está
/// assistindo, com expulsar. Assistir: salas achadas na rede e entrada pela chave ou pelo código. O trabalho fica no
/// ShareService (App) e em PhantomOverlay.Share (Core).
/// </summary>
public partial class SharePage : PageBase
{
    private bool _loading = true;
    private List<UpscaleWindow> _windows = new();
    private string _roomsSig = "", _viewersSig = "";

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
        UpdateBitrateText();
        SizeChanged += (_, e) => Relayout(e.NewSize.Width);
        _loading = false;
    }

    // Janela estreita: os dois cartões um embaixo do outro (lado a lado, cada um ficava com menos de 400 px).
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
    }

    public override void OnShown()
    {
        FillMonitors();
        RefreshWindows();
        if (!ShareService.StartBrowsing(out var err)) { BrowseError.Text = err; BrowseError.IsVisible = true; }
        Refresh();
        RefreshRooms();
    }

    public override void OnAppClosing() => ShareService.Shutdown();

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
    };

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

    private async void BtnCopyCode_Click(object? sender, RoutedEventArgs e)
    {
        if (ShareService.Host is not { Running: true } h) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, h.InviteCode());
        }
        catch { }
    }

    // ---------------- Estado ----------------

    private void Refresh()
    {
        var h = ShareService.Host;
        bool on = h?.Running == true;
        StatusDot.Fill = new SolidColorBrush(Color.Parse(on ? "#3DDC84" : "#6B6B6B"));
        int watching = h?.Viewers.Count(v => v.State == "watching") ?? 0;
        StatusText.Text = on ? L.F("Sala aberta: {0} assistindo", watching) : L.T("Sala fechada");
        ToggleText.Text = on ? L.T("FECHAR SALA") : L.T("ABRIR SALA");
        ToggleIcon.Kind = on ? MaterialIconKind.Stop : MaterialIconKind.MonitorShare;
        if (!on && ShareService.LastError is { } le) { ErrorText.Text = le; ErrorText.IsVisible = true; }
        InvitePanel.IsVisible = on;
        if (on)
        {
            KeyText.Text = h!.Key;
            var addrs = Share.Net.ShareNet.LocalAddresses();
            CodeText.Text = h.InviteCode(addrs.FirstOrDefault()?.Ip);
            OtherAddresses.Text = addrs.Count > 1
                ? L.F("Outros endereços deste PC: {0}", string.Join(", ", addrs.Skip(1).Select(a =>
                    $"{a.Ip}:{h.Port}" + (a.Virtual ? " (" + L.F("rede virtual {0}", a.VirtualName) + ")" : ""))))
                : "";
            OtherAddresses.IsVisible = addrs.Count > 1;
            FirewallText.Text = ShareService.FirewallNote ?? "";
            FirewallText.IsVisible = ShareService.FirewallNote != null;
        }
        RefreshViewers();
        UpdateLive();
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
        EncoderNotes.Text = h?.EncoderNotes is { } n ? L.F("Não funcionaram: {0}", n) : "";
        EncoderNotes.IsVisible = h?.EncoderNotes != null;
        CiscoNotice.IsVisible = s?.Encoder == H264Encoders.OpenH264;
        if (h?.Running == true) RefreshViewers();
    }

    private void RefreshViewers()
    {
        var list = ShareService.Host?.Viewers ?? new();
        var inv = CultureInfo.CurrentCulture;
        string sig = string.Join("|", list.Select(v => $"{v.Id}:{v.State}:{(int)(v.Kbps / 100)}"));
        if (sig == _viewersSig) return;
        _viewersSig = sig;
        NoViewers.IsVisible = list.Count == 0;
        ViewerList.Children.Clear();
        foreach (var v in list)
        {
            var kick = new Button { Classes = { "outline" }, Content = L.T("EXPULSAR"), Padding = new Thickness(12, 6), VerticalAlignment = VerticalAlignment.Center, Tag = v.Id };
            kick.Click += (_, _) => ShareService.Host?.Kick(v.Id);
            var info = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = v.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock
                    {
                        Classes = { "note" },
                        Text = $"{v.Address} · {ShareHost.Describe(v.State)}" + (v.State == "watching" ? $" · {(v.Kbps / 1000).ToString("F1", inv)} Mbit/s" : ""),
                    },
                },
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { info } };
            Grid.SetColumn(kick, 1);
            g.Children.Add(kick);
            ViewerList.Children.Add(new Border { Classes = { "row" }, Child = g });
        }
    }

    // ---------------- Assistir ----------------

    private void RefreshRooms()
    {
        var rooms = ShareService.Rooms;
        string sig = string.Join("|", rooms.Select(r => $"{r.RoomId}:{r.Name}:{r.Endpoint}"));
        if (sig == _roomsSig) return;
        _roomsSig = sig;
        NoRooms.Text = L.T("Nenhuma sala na rede local agora. Quem hospeda precisa estar na mesma rede (e com a sala aberta).");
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
        ShareService.Join(r.Address, r.Port, key, ViewerName);
    }

    private void BtnJoinCode_Click(object? sender, RoutedEventArgs e)
    {
        JoinError.IsVisible = false;
        string text = TxtCode.Text ?? "";
        if (ShareCode.TryParse(text, out var host, out int port, out var key, out var err))
        {
            ShareService.Join(host, port, key, ViewerName);
            return;
        }
        // Só a chave: se houver uma sala só na rede, entra nela.
        if (ShareCode.NormalizeKey(text) is { } k)
        {
            var rooms = ShareService.Rooms;
            if (rooms.Count == 1) { ShareService.Join(rooms[0].Address, rooms[0].Port, k, ViewerName); return; }
            err = rooms.Count == 0
                ? L.T("Nenhuma sala na rede local: cole o código completo (endereço:porta/chave).")
                : L.T("Há mais de uma sala na rede: clique em ENTRAR na sala certa.");
        }
        JoinError.Text = err;
        JoinError.IsVisible = true;
    }
}
