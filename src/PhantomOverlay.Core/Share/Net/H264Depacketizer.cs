namespace PhantomOverlay.Share.Net;

/// <summary>
/// Remonta os quadros H.264 (Annex B) a partir dos pacotes RTP (RFC 6184: NAL única, STAP-A e FU-A) e diz se cada quadro
/// chegou inteiro. Feito aqui, e não pelo SIPSorcery, para saber exatamente quando falta um pedaço: um quadro com buraco
/// nunca vai para o decodificador (sairia lixo na tela), e quem assiste pede um quadro-chave.
/// Quadro termina no bit de marcador ou quando o timestamp muda (o pacote com o marcador se perdeu).
/// </summary>
internal sealed class H264Depacketizer
{
    private static readonly byte[] StartCode = { 0, 0, 0, 1 };

    private byte[] _buf = new byte[256 << 10];
    private int _len;
    private uint _ts;
    private bool _active, _broken, _inFu;
    private int _lastSeq = -1;
    private bool _lastHadMarker = true;

    /// <summary>Pacotes que faltaram (buracos no número de sequência).</summary>
    public long Lost { get; private set; }

    public readonly record struct Frame(byte[] Data, uint Timestamp, bool Complete);

    /// <summary>Um pacote; devolve os quadros que ele fechou (0, 1 ou 2: o anterior sem marcador e este).</summary>
    public void Push(ushort seq, uint ts, bool marker, ReadOnlySpan<byte> payload, List<Frame> output)
    {
        bool gap = false;
        if (_lastSeq >= 0)
        {
            int diff = (seq - ((_lastSeq + 1) & 0xFFFF)) & 0xFFFF;
            if (diff >= 0x8000) return; // atrasado ou repetido: o quadro dele já foi
            if (diff > 0) { Lost += diff; gap = true; }
        }
        _lastSeq = seq;

        if (_active && ts != _ts)
        {
            // O quadro anterior acabou sem o pacote do marcador.
            output.Add(new Frame(_buf.AsSpan(0, _len).ToArray(), _ts, false));
            _active = false;
            _lastHadMarker = false;
        }
        if (!_active)
        {
            _active = true;
            _ts = ts;
            _len = 0;
            _inFu = false;
            // Começo certo: o pacote anterior fechou um quadro e nada se perdeu entre eles, ou o quadro abre com SPS/AUD
            // (quadro-chave: dá para recomeçar mesmo depois de um buraco).
            int first = payload.Length > 0 ? payload[0] & 0x1F : 0;
            if (first == 24 && payload.Length > 3) first = payload[3] & 0x1F; // STAP-A: a primeira NAL dentro
            _broken = (gap || !_lastHadMarker) && first is not (7 or 9);
        }
        else if (gap) _broken = true;

        Append(payload);

        if (marker)
        {
            output.Add(new Frame(_buf.AsSpan(0, _len).ToArray(), _ts, !_broken && !_inFu));
            _active = false;
            _lastHadMarker = true;
        }
    }

    private void Append(ReadOnlySpan<byte> p)
    {
        if (p.Length == 0) return;
        int type = p[0] & 0x1F;
        if (type is >= 1 and <= 23)
        {
            if (_inFu) _broken = true; // FU-A sem o fim
            _inFu = false;
            Write(StartCode);
            Write(p);
        }
        else if (type == 24) // STAP-A
        {
            if (_inFu) _broken = true;
            _inFu = false;
            int i = 1;
            while (i + 2 <= p.Length)
            {
                int size = (p[i] << 8) | p[i + 1];
                i += 2;
                if (size == 0 || i + size > p.Length) { _broken = true; break; }
                Write(StartCode);
                Write(p.Slice(i, size));
                i += size;
            }
        }
        else if (type == 28 && p.Length > 2) // FU-A
        {
            bool start = (p[1] & 0x80) != 0, end = (p[1] & 0x40) != 0;
            if (start)
            {
                if (_inFu) _broken = true;
                Write(StartCode);
                Span<byte> head = stackalloc byte[1];
                head[0] = (byte)((p[0] & 0xE0) | (p[1] & 0x1F));
                Write(head);
                _inFu = true;
            }
            else if (!_inFu) _broken = true; // meio de uma NAL cujo começo se perdeu
            Write(p[2..]);
            if (end) _inFu = false;
        }
        else _broken = true; // tipo que o nosso envio não usa
    }

    private void Write(ReadOnlySpan<byte> s)
    {
        if (_len + s.Length > _buf.Length)
        {
            int size = _buf.Length;
            while (size < _len + s.Length) size *= 2;
            Array.Resize(ref _buf, size);
        }
        s.CopyTo(_buf.AsSpan(_len));
        _len += s.Length;
    }
}

/// <summary>
/// Fila curta antes da remontagem: põe os pacotes RTP em ordem e, quando falta um, pede de novo ao host por NACK
/// (RFC 4585; o SIPSorcery do host guarda os pacotes enviados e reenvia sozinho). Espera o reenvio por pouco tempo
/// (algumas idas e voltas na rede, de 30 a 150 ms) e repete o NACK até 3 vezes; passado isso, desiste do pacote e a
/// remontagem vê o buraco (aí entra o PLI). Sem perda, cada pacote passa direto, sem espera nenhuma.
/// </summary>
internal sealed class RtpNackBuffer : IDisposable
{
    private sealed class Missing
    {
        public double Since, LastNack;
        public int Count;
    }

    private readonly object _lock = new();
    private readonly Dictionary<ushort, (uint Ts, bool Marker, byte[] Payload)> _pending = new();
    private readonly Dictionary<ushort, Missing> _missing = new();
    private readonly Action<ushort, uint, bool, byte[]> _deliver;
    private readonly Action<IReadOnlyList<ushort>> _sendNack;
    private readonly Func<double> _rttMs;
    private readonly bool _enabled;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Timer _timer;
    private bool _timerOn;
    private int _next = -1;

    public long NacksSent, Recovered, GivenUp;

    /// <param name="enabled">Sem NACK (só para comparar em teste), o pacote que falta é dado como perdido na hora.</param>
    public RtpNackBuffer(bool enabled, Func<double> rttMs, Action<ushort, uint, bool, byte[]> deliver, Action<IReadOnlyList<ushort>> sendNack)
    {
        _enabled = enabled;
        _rttMs = rttMs;
        _deliver = deliver;
        _sendNack = sendNack;
        _timer = new Timer(_ => { lock (_lock) Drain(); });
    }

    private double Rtt => _rttMs() is var r && double.IsFinite(r) && r > 0 ? r : 20;
    private double GiveUpMs => _enabled ? Math.Clamp(Rtt * 2.5 + 25, 30, 150) : 0;
    private double RenackMs => Math.Max(Rtt * 1.5, 8);

    public void Push(ushort seq, uint ts, bool marker, byte[] payload)
    {
        lock (_lock)
        {
            if (_next < 0) _next = seq;
            int diff = (seq - _next) & 0xFFFF;
            if (diff >= 0x8000) return; // anterior ao que já foi entregue (ou já dado como perdido)
            if (_missing.Remove(seq)) Recovered++;
            _pending.TryAdd(seq, (ts, marker, payload));
            if (diff > 0)
            {
                double now = _clock.Elapsed.TotalMilliseconds;
                var asked = new List<ushort>();
                for (int i = 0; i < Math.Min(diff, 2000); i++)
                {
                    ushort q = (ushort)(_next + i);
                    if (_pending.ContainsKey(q) || _missing.ContainsKey(q)) continue;
                    _missing[q] = new Missing { Since = now, LastNack = now, Count = 1 };
                    asked.Add(q);
                }
                if (_enabled && asked.Count > 0) { NacksSent++; _sendNack(asked); }
            }
            Drain();
        }
    }

    // Sob _lock.
    private void Drain()
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        while (_next >= 0)
        {
            ushort n = (ushort)_next;
            if (_pending.Remove(n, out var p))
            {
                _missing.Remove(n);
                _next = (n + 1) & 0xFFFF;
                _deliver(n, p.Ts, p.Marker, p.Payload);
                continue;
            }
            if (_pending.Count == 0) break; // em dia
            if (!_missing.TryGetValue(n, out var m)) { _missing[n] = m = new Missing { Since = now, LastNack = now, Count = 1 }; }
            if (now - m.Since < GiveUpMs) break;
            _missing.Remove(n);
            GivenUp++;
            _next = (n + 1) & 0xFFFF;
        }
        if (_enabled)
        {
            List<ushort>? again = null;
            foreach (var (q, m) in _missing)
                if (m.Count < 3 && now - m.LastNack >= RenackMs)
                {
                    m.LastNack = now;
                    m.Count++;
                    (again ??= new()).Add(q);
                }
            if (again != null) { NacksSent++; _sendNack(again); }
        }
        bool want = _missing.Count > 0;
        if (want != _timerOn)
        {
            _timerOn = want;
            _timer.Change(want ? 5 : Timeout.Infinite, want ? 5 : Timeout.Infinite);
        }
    }

    public void Dispose() => _timer.Dispose();
}
