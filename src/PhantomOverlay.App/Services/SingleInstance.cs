using System.IO.Pipes;

namespace PhantomOverlay.Services;

/// <summary>
/// Garante uma instância só (Windows e Linux): um Mutex nomeado marca a instância aberta e um pipe nomeado
/// recebe o pedido "mostrar" da segunda instância, que então sai.
/// </summary>
public static class SingleInstance
{
    private const string Name = "PhantomOverlay.SingleInstance";
    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;

    /// <summary>Chamado (na thread do pipe) quando outra instância pede para mostrar a janela.</summary>
    public static event Action? ShowRequested;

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
                    ShowRequested?.Invoke();
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(500, CancellationToken.None); }
            }
        }, ct);
    }

    public static void SignalExisting()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out);
            client.Connect(2000);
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
