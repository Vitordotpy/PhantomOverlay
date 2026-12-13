using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Jogos (FPS estimado): estimativa local por GPU/CPU ou dados reais da HowManyFPS com chave configurada.</summary>
public partial class GamesPage : PageBase
{
    private readonly HowManyFpsClient _fpsApi = new();
    private List<GameRow> _gameRows = new();
    private CancellationTokenSource? _gameFetch;
    private double _cpuIdx = 80, _gpuIdx = 50;
    private bool _refreshQueued;
    private bool _ready; // os chips disparam IsCheckedChanged durante InitializeComponent

    /// <summary>Captura de desenvolvimento (--screenshot): não consulta a API externa.</summary>
    private static readonly bool DevScreenshot = Environment.GetCommandLineArgs().Contains("--screenshot");

    public GamesPage()
    {
        InitializeComponent();
        Hub.GpusLoaded += InitGames;
        if (Hub.GpusReady) InitGames();
    }

    public override void OnAppClosing() => _gameFetch?.Cancel();

    private void InitGames()
    {
        string cpuName = Hub.CpuName, gpuName = Hub.GpuName;
        _gpuIdx = GameCatalog.GpuPerf(gpuName) ?? 50;
        _cpuIdx = GameCatalog.CpuPerf(cpuName) ?? 80;
        GamesSub.Text = $"FPS esperado no seu PC · {GameCatalog.ShortGpuName(gpuName)} · {GameCatalog.ShortCpuName(cpuName)}";

        string? key = null;
        try { key = Hub.Settings.HowManyFpsKey; } catch { } // cifrada com DPAPI (só Windows)
        _fpsApi.ApiKey = key;
        if (_fpsApi.Configured) ApiKeyBox.Text = key;

        _gameRows = GameCatalog.Games.Select(g => new GameRow(g)).ToList();
        _ready = true;
        ApplyGameFilter();
        RefreshGames();
    }

    private void GameOption_Changed(object? sender, RoutedEventArgs e)
    {
        // Ao trocar de chip, o novo é marcado antes do antigo ser desmarcado: recalcula depois que o grupo assentar.
        if (!_ready || _refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() => { _refreshQueued = false; RefreshGames(); });
    }

    private void GameSearch_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        ApplyGameFilter();
    }

    /// <summary>Filtro por nome (o antigo ListCollectionView.Filter).</summary>
    private void ApplyGameFilter()
    {
        string q = GameSearch.Text?.Trim() ?? "";
        GameList.ItemsSource = q.Length == 0
            ? _gameRows
            : _gameRows.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void BtnApiKey_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Hub.Settings.HowManyFpsKey = ApiKeyBox.Text ?? "";
            Hub.Settings.Save();
            _fpsApi.ApiKey = Hub.Settings.HowManyFpsKey;
        }
        catch { _fpsApi.ApiKey = ApiKeyBox.Text; }
        if (_ready) RefreshGames();
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    /// <summary>Recalcula a estimativa local de todos os jogos e, com chave configurada, busca os dados reais na API.</summary>
    private void RefreshGames()
    {
        string res = CheckedTag(GameResPanel) ?? "1920x1080";
        string preset = CheckedTag(GamePresetPanel) ?? "Alto";
        string up = CheckedTag(GameUpscalePanel) ?? "Native";

        foreach (var row in _gameRows)
        {
            var est = GameCatalog.Estimate(row.Game, _gpuIdx, _cpuIdx, res, preset, up);
            string limiter = est.Limiter switch
            {
                Bottleneck.Cpu => "gargalo: CPU",
                Bottleneck.Gpu => "gargalo: GPU",
                Bottleneck.Engine => $"trava do jogo em {row.Game.EngineCap:0} FPS",
                _ => ""
            };
            row.Set(est.Avg, 0, "ESTIMATIVA", limiter);
        }

        _gameFetch?.Cancel();
        if (_fpsApi.Configured)
        {
            GameSourceTitle.Text = "Fonte: HowManyFPS (dados reais)";
            GameSourceText.Text = "FPS médio e 1% low medidos em sessões reais de jogo. Respostas ficam em cache por 7 dias. " +
                                  "A API usa as configurações gráficas dela; \"Gráficos\" vale só para a estimativa.";
            BtnApiKey.Content = "ATUALIZAR CHAVE";
            if (DevScreenshot) return;
            _gameFetch = new CancellationTokenSource();
            _ = FetchGamesAsync(res, up, _gameFetch.Token);
        }
        else
        {
            GameSourceTitle.Text = "Fonte: estimativa local (aproximada)";
            GameSourceText.Text = "Calculada a partir do desempenho relativo da sua GPU e CPU. Para FPS medido em jogo, " +
                                  "peça uma chave da API em info@howmanyfps.com e cole ao lado.";
            BtnApiKey.Content = "SALVAR CHAVE";
        }
    }

    private async Task FetchGamesAsync(string res, string up, CancellationToken ct)
    {
        string cpu = GameCatalog.ShortCpuName(Hub.CpuName), gpu = GameCatalog.ShortGpuName(Hub.GpuName);
        int ok = 0;
        foreach (var row in _gameRows)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var r = await _fpsApi.GetAsync(cpu, gpu, row.Name, res, up, ct);
                row.Set(r.AvgFps, r.Min1Fps, "HOWMANYFPS", "");
                ok++;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                row.Set(row.Fps, 0, "ESTIMATIVA", $"API: {ex.Message}");
                if (ex.Message.Contains("chave") || ex.Message.Contains("cota"))
                {
                    GameSourceText.Text = $"A API recusou a consulta ({ex.Message}). Mostrando a estimativa local.";
                    return; // não adianta insistir nos outros jogos
                }
            }
        }
        if (!ct.IsCancellationRequested)
            GameSourceText.Text = $"{ok} de {_gameRows.Count} jogos com dados da HowManyFPS; os demais usam a estimativa local.";
    }
}
