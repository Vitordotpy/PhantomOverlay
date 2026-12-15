using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PhantomOverlay;

/// <summary>
/// Aplica o perfil de um jogo e o inicia. Tudo é reversível: o plano de energia volta ao anterior, os programas auxiliares fecham e
/// as preferências por jogo (GPU, tela cheia) ficam no registro do usuário só para aquele .exe.
/// </summary>
public static class GameLauncher
{
    private const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    // ---------------- Argumentos de gráficos ----------------

    /// <summary>Monta a linha de argumentos do perfil (modo de janela, resolução, taxa e extras) no estilo da engine escolhida.</summary>
    public static string BuildArgs(GameProfile p)
    {
        var a = new List<string>();
        int w = 0, h = 0;
        var m = Regex.Match(p.Res ?? "", @"^(\d+)x(\d+)$");
        if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); }

        switch (p.Style)
        {
            case "unity":
                if (p.WinMode == "full") a.Add("-screen-fullscreen 1");
                else if (p.WinMode == "window") a.Add("-screen-fullscreen 0");
                else if (p.WinMode == "borderless") a.Add("-popupwindow");
                if (w > 0) a.Add($"-screen-width {w} -screen-height {h}");
                break;
            case "unreal":
                if (p.WinMode == "full") a.Add("-fullscreen");
                else if (p.WinMode is "window" or "borderless") a.Add("-windowed");
                if (w > 0) a.Add($"-ResX={w} -ResY={h}");
                break;
            default: // source / CS2
                if (p.WinMode == "full") a.Add("-fullscreen");
                else if (p.WinMode == "window") a.Add("-windowed");
                else if (p.WinMode == "borderless") a.Add("-windowed -noborder");
                if (w > 0) a.Add($"-w {w} -h {h}");
                if (p.Hz > 0) a.Add($"-freq {p.Hz}");
                break;
        }
        if (!string.IsNullOrWhiteSpace(p.Extra)) a.Add(p.Extra.Trim());
        return string.Join(" ", a);
    }

    // ---------------- Executável do jogo ----------------

    private static readonly string[] IgnoredExe =
        { "unins", "crash", "redist", "vc_", "vcredist", "dxsetup", "dotnet", "easyanticheat", "beservice", "cef", "setup", "uninstall", "launcher_helper", "notification" };

    /// <summary>
    /// Procura o executável principal na pasta do jogo (nome parecido com o do jogo; senão, o maior arquivo). Pode errar: o usuário
    /// pode escolher outro. Windows: .exe. Linux: .exe (Proton/Wine) e também binários nativos (ELF com permissão de execução).
    /// </summary>
    public static string? FindMainExe(string dir, string gameName)
    {
        try
        {
            if (!Directory.Exists(dir)) return null;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            var di = new DirectoryInfo(dir);
            IEnumerable<FileInfo> files = di.EnumerateFiles("*.exe", opts);
            if (OperatingSystem.IsLinux()) files = files.Concat(di.EnumerateFiles("*", opts).Where(IsElfProgram));
            var exes = files.Where(f => !IgnoredExe.Any(i => f.Name.Contains(i, StringComparison.OrdinalIgnoreCase))).ToList();
            if (exes.Count == 0) return null;
            string norm = Regex.Replace(gameName.ToLowerInvariant(), "[^a-z0-9]", "");
            var match = exes.Where(f => { string n = Regex.Replace(Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant(), "[^a-z0-9]", ""); return n.Length >= 3 && (norm.Contains(n) || n.Contains(norm)); })
                            .OrderByDescending(f => f.Length).FirstOrDefault();
            return (match ?? exes.OrderByDescending(f => f.Length).First()).FullName;
        }
        catch { return null; }
    }

    // Extensões de executáveis nativos do Linux (Unity/Godot: .x86_64; Source/Unreal: sem extensão).
    private static readonly string[] ElfExtensions = { "", ".x86_64", ".x86", ".amd64", ".bin", ".elf" };

    /// <summary>Linux: binário ELF executável (cabeçalho 7F 45 4C 46 e permissão de execução), sem contar bibliotecas .so.</summary>
    private static bool IsElfProgram(FileInfo f)
    {
        try
        {
            if (f.Name.Contains(".so", StringComparison.OrdinalIgnoreCase) || !ElfExtensions.Contains(f.Extension.ToLowerInvariant())) return false;
            if ((f.UnixFileMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) return false;
            if (f.Length < 64) return false;
            Span<byte> head = stackalloc byte[4];
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            return fs.Read(head) == 4 && head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F';
        }
        catch { return false; }
    }

    // ---------------- Preferências por jogo no Windows ----------------

    /// <summary>"Configurações gráficas" do Windows: alto desempenho (GPU dedicada) para este .exe. Remove a preferência quando desligado.</summary>
    public static void SetGpuPreference(string exe, bool high)
    {
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
        if (high) k.SetValue(exe, "GpuPreference=2;", RegistryValueKind.String);
        else if (k.GetValue(exe) is string v && v.StartsWith("GpuPreference=2", StringComparison.Ordinal)) k.DeleteValue(exe, false);
    }

    /// <summary>Desativa as "otimizações de tela cheia" do Windows para este .exe (aba Compatibilidade).</summary>
    public static void SetDisableFso(string exe, bool disable)
    {
        const string flag = "DISABLEDXMAXIMIZEDWINDOWEDMODE";
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers");
        var tokens = ((k.GetValue(exe) as string) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "~").ToList();
        if (disable && !tokens.Contains(flag)) tokens.Add(flag);
        if (!disable) tokens.Remove(flag);
        if (tokens.Count == 0) k.DeleteValue(exe, false);
        else k.SetValue(exe, "~ " + string.Join(" ", tokens), RegistryValueKind.String);
    }

    // ---------------- Plano de energia ----------------

    private static string PowerCfg(string args) => Run("powercfg.exe", args);

    private static string Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return o;
    }

    private static string? ActiveScheme()
    {
        var m = Regex.Match(PowerCfg("/getactivescheme"), @"[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}");
        return m.Success ? m.Value : null;
    }

    // ---------------- Iniciar ----------------

    private static Process? FindGameProcess(string dir, string? exe)
    {
        Process? found = null;
        foreach (var pr in Process.GetProcesses())
        {
            bool keep = false;
            try
            {
                string? path = pr.MainModule?.FileName;
                string inDir = Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar;
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                // Linux: jogo do Proton/Wine tem o executável do Wine; a pasta de trabalho é a do jogo.
                string? cwd = OperatingSystem.IsLinux() && path != null && !path.StartsWith(inDir, cmp) ? new FileInfo($"/proc/{pr.Id}/cwd").LinkTarget : null;
                if (found == null && path != null &&
                    ((exe != null && path.Equals(exe, cmp)) || path.StartsWith(inDir, cmp)
                     || (cwd != null && (cwd + "/").StartsWith(inDir, cmp) && LinuxGames.IsWineGameProcess(pr.Id))))
                { found = pr; keep = true; }
            }
            catch { }
            if (!keep) pr.Dispose();
        }
        return found;
    }

    /// <summary>
    /// Aplica o perfil, inicia o jogo e acompanha o processo até ele fechar. Ao terminar (ou cancelar) desfaz o que for temporário.
    /// <paramref name="learnedExe"/> é chamado quando o .exe real do jogo é descoberto. <paramref name="monitor"/>: resolução do
    /// monitor em pixels, para a saída do gamescope (Linux, jogos fora da Steam com o upscaling ligado).
    /// </summary>
    public static async Task RunAsync(LibGame g, GameProfile p, Action<string> status, Action<string> learnedExe, CancellationToken ct,
                                      (int W, int H)? monitor = null)
    {
        string? oldPlan = null;
        string note = ""; // aviso que acompanha o status "em execução" (ex.: gamescope ausente)
        var helpers = new List<(Process Proc, bool Close)>();
        try
        {
            status(L.T("Aplicando o perfil…"));
            if (p.HighPerfPlan && !OperatingSystem.IsWindows())
            {
                // Linux: perfil "performance" do power-profiles-daemon (se existir); o anterior volta ao fechar o jogo.
                try
                {
                    string cur = Run("powerprofilesctl", "get").Trim();
                    if (cur.Length > 0 && cur != "performance") { Run("powerprofilesctl", "set performance"); oldPlan = cur; }
                }
                catch { }
            }
            else if (p.HighPerfPlan)
            {
                oldPlan = ActiveScheme();
                if (!string.Equals(oldPlan, HighPerformance, StringComparison.OrdinalIgnoreCase))
                {
                    if (!PowerCfg("/list").Contains(HighPerformance, StringComparison.OrdinalIgnoreCase))
                        PowerCfg($"-duplicatescheme {HighPerformance} {HighPerformance}");
                    PowerCfg($"/setactive {HighPerformance}");
                }
                else oldPlan = null; // já estava em Alto desempenho: nada a restaurar
            }

            string? exe = p.ExePath ?? g.ExePath ?? FindMainExe(g.InstallDir, g.Name);
            if (exe != null && File.Exists(exe))
            {
                try { SetGpuPreference(exe, p.GpuHigh); } catch { }
                try { SetDisableFso(exe, p.DisableFso); } catch { }
            }

            foreach (var h in p.Helpers.Where(h => File.Exists(h.Path)))
            {
                status(L.F("Abrindo {0}…", Path.GetFileName(h.Path)));
                try
                {
                    var proc = Process.Start(new ProcessStartInfo(h.Path, h.Args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(h.Path) ?? "" });
                    if (proc != null) helpers.Add((proc, h.CloseWithGame));
                }
                catch { }
            }
            if (helpers.Count > 0) await Task.Delay(1500, ct);

            status(L.F("Iniciando {0}…", g.Name));
            string args = (g.Args + " " + BuildArgs(p)).Trim();
            if (g.IsSteam) Process.Start(new ProcessStartInfo($"steam://rungameid/{g.Id}") { UseShellExecute = true });
            else if (g.LaunchUri != null) Process.Start(new ProcessStartInfo(g.LaunchUri) { UseShellExecute = true });
            else if (exe != null)
            {
                if (args.Length == 0 && OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"\"{exe}\""); // abre sem privilégio de administrador
                else if (!OperatingSystem.IsWindows())
                {
                    var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" };
                    if (OperatingSystem.IsLinux() && p.Gamescope.Enabled)
                    {
                        var gs = await Task.Run(() => Gamescope.Detect(), ct);
                        if (gs.NativePath == null) note = " " + L.T("(gamescope não encontrado: o jogo abriu sem upscaling.)");
                        else
                        {
                            var (mw, mh) = monitor ?? (1920, 1080);
                            psi = Gamescope.WrapLaunch(gs.NativePath, Gamescope.BuildArgs(p.Gamescope, mw, mh, gs.ModernFlags), exe, args);
                        }
                    }
                    Process.Start(psi)?.Dispose();
                    if (note.Length > 0) status(L.F("Iniciando {0}…", g.Name) + note);
                }
                else Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" });
            }
            else throw new InvalidOperationException(L.T("Não achei o executável deste jogo. Escolha o .exe na seção Desempenho."));

            // Espera o processo do jogo aparecer (até 3 min) e acompanha até fechar
            Process? game = null;
            for (int i = 0; i < 120 && game == null; i++)
            {
                await Task.Delay(1500, ct);
                game = FindGameProcess(g.InstallDir, p.ExePath ?? g.ExePath);
            }
            if (game == null) { status(L.T("Não detectei o processo do jogo (ele pode ter demorado a abrir). Os ajustes continuam aplicados.") + note); return; }

            while (game != null)
            {
                try
                {
                    string? real = game.MainModule?.FileName;
                    if (real != null) { learnedExe(real); }
                    game.PriorityClass = p.Priority switch { "high" => ProcessPriorityClass.High, "above" => ProcessPriorityClass.AboveNormal, _ => ProcessPriorityClass.Normal };
                }
                catch { }
                status(p.Priority switch
                {
                    "normal" => L.F("{0} em execução.", g.Name),
                    "high" => L.F("{0} em execução · prioridade alta.", g.Name),
                    _ => L.F("{0} em execução · prioridade acima do normal.", g.Name),
                } + note);
                try { await game.WaitForExitAsync(ct); } catch (OperationCanceledException) { throw; } catch { }
                game.Dispose();
                game = null;
                // alguns jogos fecham um launcher e abrem o jogo de verdade: espera mais um pouco
                for (int i = 0; i < 6 && game == null; i++)
                {
                    await Task.Delay(1000, ct);
                    game = FindGameProcess(g.InstallDir, p.ExePath ?? g.ExePath);
                }
            }
            status(L.F("{0} encerrado. Ajustes temporários desfeitos.", g.Name));
        }
        catch (OperationCanceledException) { status(L.T("Acompanhamento cancelado.") + note); }
        catch (Exception ex) { status(L.F("Falhou: {0}", ex.Message)); }
        finally
        {
            if (oldPlan != null)
            {
                try { if (OperatingSystem.IsWindows()) PowerCfg($"/setactive {oldPlan}"); else Run("powerprofilesctl", $"set {oldPlan}"); } catch { }
            }
            foreach (var (proc, close) in helpers)
            {
                if (!close) continue;
                try { if (!proc.HasExited) { proc.CloseMainWindow(); if (!proc.WaitForExit(1500)) proc.Kill(); } } catch { }
            }
        }
    }
}
