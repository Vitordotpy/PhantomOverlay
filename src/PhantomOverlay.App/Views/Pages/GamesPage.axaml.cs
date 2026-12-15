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
        GamesSub.Text = L.F("FPS esperado no seu PC · {0} · {1}", GameCatalog.ShortGpuName(gpuName), GameCatalog.ShortCpuName(cpuName));

        string? key = null;
        try { key = Hub.Settings.HowManyFpsKey; } catch { } // Windows: cifrada com DPAPI; Linux: arquivo 600 na pasta de configurações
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
                Bottleneck.Cpu => L.T("gargalo: CPU"),
                Bottleneck.Gpu => L.T("gargalo: GPU"),
                Bottleneck.Engine => L.F("trava do jogo em {0:0} FPS", row.Game.EngineCap),
                _ => ""
            };
            row.Set(est.Avg, 0, L.T("ESTIMATIVA"), limiter);
        }

        _gameFetch?.Cancel();
        if (_fpsApi.Configured)
        {
            GameSourceTitle.Text = L.T("Fonte: HowManyFPS (dados reais)");
            GameSourceText.Text = L.T("FPS médio e 1% low medidos em sessões reais de jogo. Respostas ficam em cache por 7 dias. A API usa as configurações gráficas dela; \"Gráficos\" vale só para a estimativa.");
            BtnApiKey.Content = L.T("ATUALIZAR CHAVE");
            if (DevScreenshot) return;
            _gameFetch = new CancellationTokenSource();
            _ = FetchGamesAsync(res, up, _gameFetch.Token);
        }
        else
        {
            GameSourceTitle.Text = L.T("Fonte: estimativa local (aproximada)");
            GameSourceText.Text = L.T("Calculada a partir do desempenho relativo da sua GPU e CPU. Para FPS medido em jogo, peça uma chave da API em info@howmanyfps.com e cole ao lado.");
            BtnApiKey.Content = L.T("SALVAR CHAVE");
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
                row.Set(row.Fps, 0, L.T("ESTIMATIVA"), $"API: {ex.Message}");
                if (IsRefusal(ex))
                {
                    GameSourceText.Text = L.F("A API recusou a consulta ({0}). Mostrando a estimativa local.", ex.Message);
                    return; // não adianta insistir nos outros jogos
                }
            }
        }
        if (!ct.IsCancellationRequested)
            GameSourceText.Text = L.F("{0} de {1} jogos com dados da HowManyFPS; os demais usam a estimativa local.", ok, _gameRows.Count);
    }

    /// <summary>
    /// Chave recusada ou cota esgotada (HowManyFpsClient): não adianta consultar os outros jogos. Compara com o texto
    /// original e com a tradução, já que a mensagem pode vir traduzida.
    /// </summary>
    private static bool IsRefusal(Exception ex)
    {
        string m = ex.Message;
        if (m.Contains("chave") || m.Contains("cota")) return true;
        string[] refusals = { "chave recusada pela API", "cota de requisições esgotada", "Chave da API não configurada." };
        return refusals.Any(r => m == L.T(r));
    }
}
