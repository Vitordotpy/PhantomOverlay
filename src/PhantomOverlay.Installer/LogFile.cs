using System.Text;

namespace PhantomOverlay.Installer;

/// <summary>Registro do instalador: %TEMP%\PhantomOverlay-Setup.log (Windows) ou /tmp/PhantomOverlay-Setup.log (Linux).</summary>
public static class LogFile
{
    private static readonly object Gate = new();

    public static string DefaultPath => Path.Combine(Path.GetTempPath(), "PhantomOverlay-Setup.log");

    /// <summary>Também escreve no console (modo --silent/--help chamado de um terminal).</summary>
    public static bool EchoToConsole { get; set; }

    public static void Write(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {message}";
        lock (Gate)
        {
            try { File.AppendAllText(DefaultPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
            if (EchoToConsole) try { Console.WriteLine(message); } catch { }
        }
    }

    public static void Start(string[] args)
    {
        try
        {
            // Não deixa o arquivo crescer sem limite entre várias atualizações.
            var fi = new FileInfo(DefaultPath);
            if (fi.Exists && fi.Length > 2 * 1024 * 1024) fi.Delete();
        }
        catch { }
        Write($"==== PhantomOverlay-Setup {Platform.SetupVersion} ({Platform.Rid}) {string.Join(' ', args)}");
    }
}
