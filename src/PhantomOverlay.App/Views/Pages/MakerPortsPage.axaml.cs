using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// MAKER · Portas COM. Windows: dispositivos USB/seriais "fantasmas" e números COM presos. Linux: diagnóstico das
/// portas /dev/ttyUSB*/ttyACM* (grupo dialout, brltty).
/// </summary>
public partial class MakerPortsPage : PageBase
{
    public sealed record LxCheck(string Title, string Detail, bool Ok);

    private List<UsbDevice> _usb = new();
    private bool _loaded;

    public MakerPortsPage()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
        {
            PortsSub.Text = L.T("Arduino, ESP32 e conversores seriais · por que a porta não aparece ou dá permissão negada");
            WinPortsCard.IsVisible = false;
            LinuxPortsCard.IsVisible = true;
            return;
        }
        // Placa plugada/removida: atualiza a lista se a tela está aberta.
        DeviceWatcher.UsbChanged += () => { if (IsVisible) ScanUsb(); };
    }

    public override void OnShown()
    {
        if (OperatingSystem.IsLinux()) ScanLinux();
        else ScanUsb();
    }

    private void BtnLxScan_Click(object? sender, RoutedEventArgs e) => ScanLinux();

    private void ScanLinux()
    {
        LinuxSerial.Report r;
        try { r = LinuxSerial.Read(); }
        catch (Exception ex) { LxPorts.Text = L.F("Não foi possível listar os dispositivos: {0}", ex.Message); return; }

        LxPorts.Text = r.Ports.Count == 0
            ? L.T("Nenhuma porta serial conectada. Plugue a placa e clique em PROCURAR.")
            : string.Join("\n", r.Ports.Select(p => string.Join(" · ", new[] { p.Device, p.Name, p.Driver }.Where(x => x.Length > 0))
                                                     + (p.CanOpen ? "" : " · " + L.T("sem permissão"))));

        var checks = new List<LxCheck>();
        var fix = new List<string>();
        string user = Environment.UserName;
        if (r.InGroupNow)
            checks.Add(new(L.F("Usuário no grupo {0}", r.Group), L.T("Os programas podem abrir as portas seriais."), true));
        else if (r.InGroupFile)
            checks.Add(new(L.F("Usuário no grupo {0}", r.Group), L.T("Você já foi adicionado ao grupo, mas esta sessão ainda não tem a permissão: saia da sessão e entre de novo (ou reinicie o PC)."), false));
        else
        {
            checks.Add(new(L.F("Usuário no grupo {0}", r.Group), L.F("Sem o grupo {0}, a IDE do Arduino mostra \"permissão negada\" ao enviar. Depois do comando abaixo, saia da sessão e entre de novo.", r.Group), false));
            fix.Add($"sudo usermod -aG {r.Group} {user}");
        }

        if (r.BrlttyInstalled)
        {
            checks.Add(new(L.T("brltty (leitor de braile)"), r.BrlttyRunning
                ? L.T("Está instalado e rodando. Ele costuma tomar o conversor CH340 (placas Arduino genéricas) logo depois de plugar, e a porta /dev/ttyUSB0 some. Se você não usa display braile, pode remover.")
                : L.T("Está instalado. Ele costuma tomar o conversor CH340 (placas Arduino genéricas) logo depois de plugar, e a porta /dev/ttyUSB0 some. Se você não usa display braile, pode remover."), false));
            fix.Add(LinuxCmd.Which("apt") != null ? "sudo apt remove brltty" : LinuxCmd.Which("dnf") != null ? "sudo dnf remove brltty" : "sudo pacman -R brltty");
        }
        else checks.Add(new(L.T("brltty (leitor de braile)"), L.T("Não está instalado: não vai tomar o conversor CH340."), true));

        if (r.Ports.FirstOrDefault(p => !p.CanOpen) is { } locked && r.InGroupNow)
            checks.Add(new(L.F("Permissão em {0}", locked.Device), L.T("A porta existe, mas este usuário não consegue abri-la. Outro programa (monitor serial, ModemManager) pode estar usando, ou uma regra do udev mudou o dono."), false));

        LxChecks.ItemsSource = checks;
        LxFixPanel.IsVisible = fix.Count > 0;
        LxFix.Text = string.Join("\n", fix);
    }

    private void ScanUsb()
    {
        _loaded = true;
        try
        {
            _usb = UsbCleaner.List();
        }
        catch (Exception ex) { UsbResult.Text = L.F("Não foi possível listar os dispositivos: {0}", ex.Message); return; }

        static bool Relevant(UsbDevice d) => d.Port != null || d.Maker != null;
        var connected = _usb.Where(d => d.Present && Relevant(d)).ToList();
        UsbConnected.Text = connected.Count == 0 ? L.T("Nenhuma placa ou porta serial conectada.")
                          : string.Join("\n", connected.Select(d => $"{d.Port ?? "—"} · {d.Name}"));

        var shown = _usb.Where(d => !d.Present && (UsbShowAll.IsChecked == true || Relevant(d))).ToList();
        UsbList.ItemsSource = shown;
        int ghosts = _usb.Count(d => !d.Present);
        UsbSummary.Text = shown.Count == 0
            ? L.T("Nenhum registro antigo encontrado.")
            : L.F("{0} registros antigos na lista ({1} dispositivos ausentes no total).", shown.Count, ghosts);

        try
        {
            var (reserved, inUse) = UsbCleaner.ComStatus();
            string R(IEnumerable<int> l) => l.Any() ? string.Join(", ", l.Select(n => $"COM{n}")) : L.T("nenhum");
            UsbComDb.Text = L.F("{0} reservados: {1}\nEm uso agora: {2}", reserved.Count, R(reserved), R(inUse));
        }
        catch (Exception ex) { UsbComDb.Text = ex.Message; }
        BtnComDbRestore.IsEnabled = Hub.Settings.ComDbBackup != null;
    }

    private void BtnUsbScan_Click(object? sender, RoutedEventArgs e) => ScanUsb();
    private void UsbShowAll_Changed(object? sender, RoutedEventArgs e) { if (_loaded) ScanUsb(); }

    private static async Task<bool> RequireAdmin()
    {
        if (SensorMonitor.IsElevated) return true;
        await Dialogs.Warn(L.T("Esta ação precisa do PhantomOverlay aberto como administrador."));
        return false;
    }

    private async void BtnUsbRemove_Click(object? sender, RoutedEventArgs e)
    {
        var sel = _usb.Where(d => d.Selected && !d.Present).ToList();
        if (sel.Count == 0) { UsbResult.Text = L.T("Nenhum registro selecionado."); return; }
        if (!await RequireAdmin()) return;
        string names = string.Join("\n", sel.Take(12).Select(d => $"  • {d.Name}{(d.Port != null ? "" : $" ({d.Class})")}"))
                       + (sel.Count > 12 ? "\n  " + L.F("… e mais {0}", sel.Count - 12) : "");
        if (!await Dialogs.Confirm(L.F("Remover {0} registros de dispositivos que não estão conectados?\n\n{1}\n\nSe plugar algum deles de novo, o Windows reinstala automaticamente.", sel.Count, names), L.T("MAKER"))) return;

        BtnUsbRemove.IsEnabled = false;
        UsbResult.Text = L.T("Removendo…");
        var (removed, failed) = await Task.Run(() => UsbCleaner.Remove(sel.Select(d => d.InstanceId)));
        BtnUsbRemove.IsEnabled = true;
        UsbResult.Text = L.F("{0} registros removidos.", removed) +
                         (failed.Count > 0 ? " " + L.F("Não removidos: {0}", string.Join("; ", failed.Take(5))) : "") +
                         " " + L.T("Para liberar os números COM que eles prendiam, use \"Liberar números COM presos\".");
        ScanUsb();
    }

    private async void BtnComDb_Click(object? sender, RoutedEventArgs e)
    {
        if (!await RequireAdmin()) return;
        var (reserved, inUse) = UsbCleaner.ComStatus();
        var freed = reserved.Except(inUse).ToList();
        if (freed.Count == 0) { UsbResult.Text = L.T("Nenhum número COM preso: todos os reservados estão em uso."); return; }
        if (!await Dialogs.Confirm(L.F("Liberar {0} números COM presos por dispositivos que não estão conectados?\n\nLiberados: {1}\nMantidos (em uso): {2}\n\nA próxima placa plugada vai receber um número baixo (COM3, COM4…). O valor atual fica guardado para \"Desfazer liberação\".",
                                       freed.Count, string.Join(", ", freed.Select(n => $"COM{n}")),
                                       inUse.Count > 0 ? string.Join(", ", inUse.Select(n => $"COM{n}")) : L.T("nenhum")), L.T("MAKER"))) return;
        try
        {
            var old = UsbCleaner.RebuildComDb();
            Hub.Settings.ComDbBackup ??= old; // guarda o original da primeira vez
            Hub.Settings.Save();
            UsbResult.Text = L.F("Liberados: {0}. Plugue a placa de novo para ela pegar um número baixo.", string.Join(", ", freed.Select(n => $"COM{n}")));
        }
        catch (Exception ex) { UsbResult.Text = L.F("Falhou: {0}", ex.Message); }
        ScanUsb();
    }

    private async void BtnComDbRestore_Click(object? sender, RoutedEventArgs e)
    {
        if (Hub.Settings.ComDbBackup == null || !await RequireAdmin()) return;
        try
        {
            UsbCleaner.RestoreComDb(Hub.Settings.ComDbBackup);
            Hub.Settings.ComDbBackup = null;
            Hub.Settings.Save();
            UsbResult.Text = L.T("Reservas de números COM restauradas para como estavam.");
        }
        catch (Exception ex) { UsbResult.Text = L.F("Falhou: {0}", ex.Message); }
        ScanUsb();
    }
}
