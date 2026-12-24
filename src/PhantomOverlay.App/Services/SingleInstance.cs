using System.IO.Pipes;

namespace PhantomOverlay.Services;

/// <summary>
/// Garante uma instância só (Windows e Linux): um Mutex nomeado marca a instância aberta e um pipe nomeado
/// recebe o pedido "mostrar" da segunda instância, que então sai. A segunda instância pode mandar um link
/// phantomoverlay:// numa linha (convite do Compartilhar tela): a instância aberta entra na sala. Versões antigas só leem
/// a conexão e mostram a janela.
/// </summary>
public static class SingleInstance
{
    // PHANTOM_INSTANCE_SUFFIX: só para testes ao lado do app instalado aberto (trava e canal próprios).
    private static readonly string Name = "PhantomOverlay.SingleInstance" + Environment.GetEnvironmentVariable("PHANTOM_INSTANCE_SUFFIX");
    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;

    /// <summary>Chamado (na thread do pipe) quando outra instância pede para mostrar a janela.</summary>
    public static event Action? ShowRequested;
    /// <summary>Outra instância foi aberta por um link phantomoverlay:// (thread do pipe).</summary>
    public static event Action<string>? LinkRequested;

    public static bool TryAcquire()
    {
        try
        {
            _mutex = new Mutex(true, OperatingSystem.IsWindows() ? @"Local\" + Name : Name, out bool first);
            if (!first) { _mutex.Dispose(); _mutex = null; }
            return first;
        }
        catch (UnauthorizedAccessException) { return false; } // criado por outra instância com outro nível de permissão
        catch { return true; } // sem suporte a mutex nomeado: segue sem a trava
    }

    public static void StartListening()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(Name, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    string? link = null;
                    try
                    {
                        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        read.CancelAfter(1000);
                        var buf = new byte[4096];
                        int n = 0, r;
                        while (n < buf.Length && (r = await server.ReadAsync(buf.AsMemory(n), read.Token)) > 0) n += r;
                        string text = System.Text.Encoding.UTF8.GetString(buf, 0, n).Trim();
                        if (text.StartsWith(LinkProtocol.Scheme + "://", StringComparison.OrdinalIgnoreCase)) link = text;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    if (link != null) LinkRequested?.Invoke(link);
                    else ShowRequested?.Invoke();
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(500, CancellationToken.None); }
            }
        }, ct);
    }

    public static void SignalExisting(string? link = null)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out);
            client.Connect(2000);
            if (link != null)
            {
                client.Write(System.Text.Encoding.UTF8.GetBytes(link));
                client.Flush();
            }
        }
        catch { }
    }

    public static void Release()
    {
        _cts?.Cancel();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
    }
}
