namespace PhantomOverlay.Soundpad;

/// <summary>Dispositivo de áudio. Group = nome do aparelho/driver, igual na entrada e na saída do mesmo cabo virtual.</summary>
public sealed record AudioDevice(string Id, string Name, string Group);

/// <summary>Cabo de áudio virtual: o que entra em Output sai no microfone MicName, que os outros programas escolhem.</summary>
public sealed record VirtualCable(AudioDevice Output, string MicName);

/// <summary>Fluxo de áudio aberto. Error fica preenchido quando ele para sozinho (ex.: dispositivo desconectado).</summary>
public interface IAudioStream : IDisposable
{
    Exception? Error { get; }
}

/// <summary>Preenche (saída) ou entrega (entrada) quadros estéreo intercalados de 48 kHz.</summary>
public delegate void AudioCallback(float[] buffer, int frames);

public interface IAudioBackend
{
    IReadOnlyList<AudioDevice> Outputs();
    IReadOnlyList<AudioDevice> Inputs();
    string? DefaultOutput();
    string? DefaultInput();
    IReadOnlyList<VirtualCable> Cables();
    /// <summary>Deixa o cabo pronto para uso (no Linux, cria o microfone virtual).</summary>
    void PrepareCable();
    void ReleaseCable();
    /// <summary>Consultar os dispositivos é leve o bastante para repetir a cada poucos segundos.</summary>
    bool CheapQueries { get; }
    IAudioStream OpenOutput(string id, AudioCallback fill);
    IAudioStream OpenInput(string id, AudioCallback data);
}
