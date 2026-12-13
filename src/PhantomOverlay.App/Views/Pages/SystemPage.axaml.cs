using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Sistema: categorias (SO, placa-mãe, CPU, RAM, GPU, armazenamento...), unidades com anel e relatório exportável.</summary>
public partial class SystemPage : PageBase
{
    public SystemPage()
    {
        InitializeComponent();
        Hub.SystemInfoLoaded += OnInfoLoaded;
        DeviceWatcher.DrivesChanged += OnDrivesChanged;
        if (Hub.SystemInfo.Count > 0) OnInfoLoaded();
    }

    private void OnInfoLoaded()
    {
        if (Hub.SystemInfoError != null)
        {
            SystemSub.Text = $"Não foi possível ler as informações do sistema: {Hub.SystemInfoError}";
            return;
        }
        InfoCategories.ItemsSource = Hub.SystemInfo;
        InfoCategories.SelectedIndex = 0;
        SystemSub.Text = $"{Environment.MachineName} · {Hub.SystemInfo.Count} categorias";
    }

    private void InfoCategories_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (InfoCategories.SelectedItem is not InfoNode node) return;
        InfoTitle.Text = node.Header;
        InfoDetails.ItemsSource = node.Children;
        bool storage = node.Header == "Armazenamento";
        DrivesPanel.IsVisible = storage;
        if (storage) _ = DeviceWatcher.RefreshDrivesAsync();
    }

    private void OnDrivesChanged()
    {
        var drives = DeviceWatcher.Drives;
        DriveCards.ItemsSource = drives;
        long total = drives.Sum(d => d.Total), free = drives.Sum(d => d.Free);
        DrivesSummary.Text = $"{drives.Count} unidades · {DriveCard.Fmt(free)} livres de {DriveCard.Fmt(total)}";

        // Discos físicos podem ter mudado (pendrive/HD externo): redesenha a lista se Armazenamento está aberto.
        if (InfoCategories.SelectedItem is InfoNode { Header: "Armazenamento" } storage)
        {
            InfoDetails.ItemsSource = null;
            InfoDetails.ItemsSource = storage.Children;
        }
    }

    // ================= Relatório exportável =================

    private async void BtnReport_Click(object? sender, RoutedEventArgs e)
    {
        string? path = await Dialogs.SaveFile("Exportar relatório", $"PhantomOverlay-relatorio-{DateTime.Now:yyyyMMdd-HHmm}.html",
            ("Relatório HTML", new[] { "*.html" }), ("Dados JSON", new[] { "*.json" }));
        if (path == null) return;
        bool json = string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);

        BtnReport.IsEnabled = false;
        BtnReport.Content = "GERANDO…";
        try
        {
            // Dados que vivem na interface são copiados aqui (thread da tela); a leitura dos discos roda em segundo plano.
            var sensorsSnapshot = Hub.Monitor.Rows.ToList();
            var data = new ReportData
            {
                Date = DateTime.Now,
                Machine = Environment.MachineName,
                AppVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "",
                LogoBase64 = LoadLogoBase64(),
                System = Hub.SystemInfo.Select(ReportBuilder.ToNode).Where(n => n != null).Cast<ReportNode>().ToList(),
                Gpus = Hub.Gpus.Select(g => new ReportGpu(g.Name, g.Subtitle,
                         g.Sections.Select(ReportBuilder.ToNode).Where(n => n != null).Cast<ReportNode>().ToList())).ToList(),
                Sensors = sensorsSnapshot.Select(s => new ReportSensor(s.Hardware, s.Category, s.Name, s.Value, s.Min, s.Max)).ToList(),
                Benchmarks = BuildBenchList(),
            };
            var disks = await Task.Run(() => DiskHealth.Read(sensorsSnapshot));
            data.Disks.AddRange(disks.Select(d => new ReportDisk(d.Title, d.Meta, d.VerdictText, d.Reasons, d.Metrics)));
            var power = await Task.Run(() => BatteryInfo.Read(sensorsSnapshot));
            data.Power.AddRange(power.Select(d => new ReportDisk(d.Title, d.Meta, d.VerdictText, d.Reasons, d.Metrics)));
            if (Hub.LastNet != null)
                data.Network.AddRange(Hub.LastNet.Select(d => new ReportDisk(d.Title, d.Meta, d.VerdictText, d.Reasons, d.Metrics)));

            string text = json ? ReportBuilder.Json(data) : ReportBuilder.Html(data);
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(true));

            SystemSub.Text = $"Relatório salvo em {path}";
            Dialogs.OpenUrl(path);
        }
        catch (Exception ex)
        {
            await Dialogs.Warn("Não foi possível gerar o relatório:\n" + ex.Message);
        }
        finally
        {
            BtnReport.Content = "EXPORTAR RELATÓRIO";
            BtnReport.IsEnabled = true;
        }
    }

    private static List<ReportBench> BuildBenchList()
    {
        string TestName(string t) => t switch
        {
            "gpu" => "Cena de jogo (GPU)", "sim" => "Simulação de jogo (CPU)", "mem" => "Memória e carregamento",
            "disk" => "Disco", "oc" => "OVERCLOCK (estabilidade)", "rt" => "Ray tracing (GPU)", "diskmark" => "Disk Mark", _ => t
        };
        var list = Hub.Settings.BenchRecords.Select(r => new ReportBench(r.Date, TestName(r.Test), r.Summary)).ToList();
        foreach (var r in Hub.Settings.BenchRuns)
        {
            var parts = new List<string>();
            if (r.Multi is double mt) parts.Add($"multi-core {mt:N0} pts");
            if (r.Single is double st) parts.Add($"single-core {st:N0} pts");
            if (r.Sustained) parts.Add("sustentado");
            list.Add(new ReportBench(r.Date, "Render (CPU)", string.Join(" · ", parts) + (string.IsNullOrEmpty(r.Cpu) ? "" : $" · {r.Cpu}")));
        }
        return list.OrderByDescending(b => b.Date).ToList();
    }

    private static string? LoadLogoBase64()
    {
        try
        {
            using var s = AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/logo-badge.png"));
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return Convert.ToBase64String(ms.ToArray());
        }
        catch { return null; }
    }
}
