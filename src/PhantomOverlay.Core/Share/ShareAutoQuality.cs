namespace PhantomOverlay.Share;

/// <summary>
/// Qualidade automática (#31). A codificação é uma só para a sala, então quem manda é quem assiste pior (o espectador
/// direto com mais perda ou mais atraso). Cada espectador conta, a cada segundo, os pacotes de vídeo que faltaram na
/// chegada (antes do reenvio por NACK) e o atraso do vídeo; o host junta aqui.
/// - Rede ruim (perda de 3% ou mais em 2 segundos seguidos, ou atraso 150 ms acima do menor dos últimos 20 s): a taxa cai
///   para 70%, no máximo uma vez a cada 2 s.
/// - Rede limpa por 6 s depois de uma queda: a taxa sobe 25%; continuando limpa, sobe de novo a cada 3 s, até o que quem
///   hospeda escolheu (de 400 kbit/s a 8 Mbit/s em uns 40 s).
/// - Abaixo de 45% da taxa escolhida a imagem vai para 720p (se estava acima) e abaixo de 25% para 540p; abaixo de 2
///   Mbit/s, 30 FPS. Volta quando a taxa passa de 60%, 35% e 2,5 Mbit/s (folga para não ficar indo e voltando).
/// Lógica sem relógio próprio: quem chama passa os segundos.
/// </summary>
public sealed class ShareAutoQuality
{
    public const int MinKbps = 400;
    private readonly Dictionary<string, Sample> _viewers = new();
    private int _ceilingKbps, _ceilingHeight, _ceilingFps;
    private double _lastChange = double.NegativeInfinity;
    private bool _lastUp;

    private sealed class Sample
    {
        public string Name = "";
        public double LossPct, PrevLossPct, LatencyMs = double.NaN, At;
        public readonly Queue<(double At, double Lat)> Lats = new();
    }

    public int TargetKbps { get; private set; }
    public int TargetHeight { get; private set; }
    public int TargetFps { get; private set; }
    /// <summary>Motivo da última mudança, para o log.</summary>
    public string? Reason { get; private set; }
    /// <summary>Para a tela: "loss", "latency" ou "clean", o espectador e o número (perda em % ou atraso em ms).</summary>
    public string? ReasonKind { get; private set; }
    public string? ReasonViewer { get; private set; }
    public double ReasonValue { get; private set; }

    public ShareAutoQuality(ShareQuality q) => Reset(q);

    /// <summary>Quem hospeda mudou a qualidade: começa do que foi escolhido.</summary>
    public void Reset(ShareQuality q)
    {
        _ceilingKbps = Math.Max(MinKbps, q.BitrateKbps);
        _ceilingHeight = q.MaxHeight;
        _ceilingFps = q.Fps;
        TargetKbps = _ceilingKbps;
        TargetHeight = _ceilingHeight;
        TargetFps = _ceilingFps;
        Reason = null;
    }

    /// <summary>Relatório de um espectador: perda na chegada (%) e atraso do vídeo (ms, NaN = sem medida).</summary>
    public void Report(string viewer, string name, double lossPct, double latencyMs, double now)
    {
        if (!_viewers.TryGetValue(viewer, out var s)) _viewers[viewer] = s = new Sample();
        s.Name = name;
        s.PrevLossPct = s.LossPct;
        s.LossPct = lossPct;
        s.LatencyMs = latencyMs;
        s.At = now;
        if (double.IsFinite(latencyMs))
        {
            s.Lats.Enqueue((now, latencyMs));
            while (s.Lats.Count > 0 && now - s.Lats.Peek().At > 20) s.Lats.Dequeue();
        }
    }

    public void Forget(string viewer) => _viewers.Remove(viewer);

    /// <summary>Reavalia; true = o alvo mudou (quem chama reabre o codificador).</summary>
    public bool Evaluate(double now)
    {
        string? bad = null, kind = null, who = null;
        double val = 0;
        foreach (var s in _viewers.Values)
        {
            string name = s.Name;
            if (now - s.At > 5) continue; // relatório velho (espectador antigo ou parado)
            if (s.LossPct >= 3 && s.PrevLossPct >= 3) { bad = $"perda de {s.LossPct:0.#}% em \"{name}\""; (kind, who, val) = ("loss", name, s.LossPct); break; }
            if (s.Lats.Count >= 3 && double.IsFinite(s.LatencyMs))
            {
                double min = s.Lats.Min(x => x.Lat);
                if (s.LatencyMs > min + 150) { bad = $"atraso de {s.LatencyMs:0} ms em \"{name}\" (o normal é {min:0})"; (kind, who, val) = ("latency", name, s.LatencyMs - min); break; }
            }
        }
        int kbps = TargetKbps;
        if (bad != null)
        {
            if (now - _lastChange < 2) return false;
            kbps = Math.Max(MinKbps, (int)(TargetKbps * 0.7));
            if (kbps == TargetKbps) return false;
            Reason = bad;
            (ReasonKind, ReasonViewer, ReasonValue) = (kind, who, val);
        }
        else
        {
            if (TargetKbps >= _ceilingKbps || now - _lastChange < (_lastUp ? 3 : 6)) return false;
            kbps = Math.Min(_ceilingKbps, (int)(TargetKbps * 1.25));
            Reason = "rede limpa";
            (ReasonKind, ReasonViewer, ReasonValue) = ("clean", null, 0);
        }
        if (kbps == TargetKbps) return false;
        _lastUp = kbps > TargetKbps;
        TargetKbps = kbps;
        double frac = kbps / (double)_ceilingKbps;
        int maxH = _ceilingHeight <= 0 ? 1440 : _ceilingHeight;
        int h = TargetHeight <= 0 ? 1440 : TargetHeight;
        if (frac < 0.25) h = Math.Min(h, 540);
        else if (frac < 0.45) h = frac >= 0.35 ? 720 : Math.Min(h, 720);
        else if (frac < 0.6) h = Math.Max(h, 720);
        else h = maxH;
        h = Math.Min(h, maxH);
        TargetHeight = h >= maxH ? _ceilingHeight : h;
        if (kbps < 2000) TargetFps = Math.Min(_ceilingFps, 30);
        else if (kbps >= 2500) TargetFps = _ceilingFps;
        _lastChange = now;
        return true;
    }

    /// <summary>A qualidade a usar agora: a escolhida, com a taxa, a altura e o FPS do alvo.</summary>
    public ShareQuality Apply(ShareQuality chosen)
    {
        var q = chosen.Clone();
        q.BitrateKbps = TargetKbps;
        q.MaxHeight = TargetHeight;
        q.Fps = TargetFps;
        return q;
    }
}
