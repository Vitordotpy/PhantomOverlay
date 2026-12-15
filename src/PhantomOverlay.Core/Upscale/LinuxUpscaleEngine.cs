namespace PhantomOverlay.Upscale;

/// <summary>Motor de upscaling do Linux (X11 + OpenGL). Esqueleto: a implementação vem na issue #20/#21.</summary>
public sealed class LinuxUpscaleEngine : IUpscaleEngine
{
    public string Name => "X11 + OpenGL";
    public bool Running => false;
    public UpscaleStats? Stats => null;
    public event Action<string>? Failed { add { } remove { } }

    public bool IsSupported(out string? reason)
    {
        reason = L.T("O motor de upscaling ainda não está disponível nesta versão.");
        return false;
    }

    public void Start(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output = null)
        => throw new NotSupportedException(L.T("O motor de upscaling ainda não está disponível nesta versão."));

    public void Update(UpscaleSettings settings) { }
    public void Stop() { }
    public void Dispose() { }
}
