using System.Text;

namespace PhantomOverlay.Installer;

/// <summary>Integração com o Linux (só na pasta do usuário, sem root): link em ~/.local/bin, .desktop, ícone e atalho na área de trabalho.</summary>
public static class LinuxIntegration
{
    private const UnixFileMode Exec755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return;
        File.SetUnixFileMode(path, Exec755);
    }

    /// <summary>Pasta "Área de trabalho" do usuário (xdg-user-dir), ou null se não houver.</summary>
    public static string? DesktopDir()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var r = Platform.Run("xdg-user-dir", "DESKTOP", 5000);
        string dir = r.Code == 0 ? r.Output.Trim() : "";
        if (dir.Length == 0 || Platform.SamePath(dir, home))
            dir = Path.Combine(home, "Desktop");
        return Directory.Exists(dir) ? dir : null;
    }

    public static string? DesktopShortcut => DesktopDir() is string d ? Path.Combine(d, "phantomoverlay.desktop") : null;

    public static bool DesktopShortcutExists => DesktopShortcut is string p && File.Exists(p);

    /// <summary>Valor de Exec= com aspas (especificação Desktop Entry).</summary>
    private static string Quote(string path)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in path)
        {
            if (c is '"' or '`' or '$') sb.Append("\\\\").Append(c);       // escapado para o Exec e para o .desktop
            else if (c == '\\') sb.Append("\\\\\\\\");
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static string DesktopEntry(string dir)
    {
        string exe = Path.Combine(dir, Platform.AppExeName);
        string setup = Path.Combine(dir, Platform.SetupCopyName);
        return "[Desktop Entry]\n" +
               "Type=Application\n" +
               "Version=1.0\n" +
               "Name=PhantomOverlay\n" +
               $"GenericName={L.T("Monitor de hardware")}\n" +
               $"Comment={L.T("Monitor de hardware, overlay de FPS e benchmarks")}\n" +
               $"Exec={Quote(exe)}\n" +
               $"Path={dir}\n" +
               "Icon=phantomoverlay\n" +
               "Terminal=false\n" +
               "Categories=System;Monitor;\n" +
               $"Keywords={L.T("hardware;sensores;temperatura;fps;overlay;benchmark;")}\n" +
               "StartupWMClass=PhantomOverlay\n" +
               "Actions=Desinstalar;\n" +
               "\n" +
               "[Desktop Action Desinstalar]\n" +
               $"Name={L.T("Desinstalar o PhantomOverlay")}\n" +
               $"Exec={Quote(setup)} --uninstall\n";
    }

    public static void Install(string dir, bool desktop, Action<string> log)
    {
        string exe = Path.Combine(dir, Platform.AppExeName);

        // ~/.local/bin/phantomoverlay -> app
        Directory.CreateDirectory(Path.GetDirectoryName(Platform.LinuxBinLink)!);
        var link = new FileInfo(Platform.LinuxBinLink);
        if (link.Exists || link.LinkTarget != null) link.Delete();
        File.CreateSymbolicLink(Platform.LinuxBinLink, exe);
        log(L.F("Link criado: {0} -> {1}", Platform.LinuxBinLink, exe));

        // Ícone (hicolor 256x256)
        Directory.CreateDirectory(Path.GetDirectoryName(Platform.LinuxIcon)!);
        using (var src = typeof(LinuxIntegration).Assembly.GetManifestResourceStream("logo.png"))
        {
            if (src != null)
            {
                using var dst = File.Create(Platform.LinuxIcon);
                src.CopyTo(dst);
                log(L.F("Ícone: {0}", Platform.LinuxIcon));
            }
        }

        // Menu de aplicativos
        string entry = DesktopEntry(dir);
        Directory.CreateDirectory(Path.GetDirectoryName(Platform.LinuxDesktopFile)!);
        File.WriteAllText(Platform.LinuxDesktopFile, entry);
        log($"Menu: {Platform.LinuxDesktopFile}");

        // Área de trabalho (opcional)
        if (DesktopShortcut is string shortcut)
        {
            if (desktop)
            {
                File.WriteAllText(shortcut, entry);
                MakeExecutable(shortcut);
                Platform.Run("gio", new[] { "set", shortcut, "metadata::trusted", "true" }, 5000); // GNOME: "permitir executar"
                log(L.F("Atalho: {0}", shortcut));
            }
            else if (File.Exists(shortcut)) File.Delete(shortcut);
        }

        // O link em ~/.local/bin e o .desktop que o app pode ter criado em ~/.config/autostart apontam para o mesmo caminho.
        RepointAutostart(exe, log);
        RefreshDesktopDatabase();
    }

    /// <summary>Se o "Iniciar com o sistema" do app existir e apontar para outro caminho, atualiza o Exec.</summary>
    private static void RepointAutostart(string exe, Action<string> log)
    {
        try
        {
            string f = Platform.LinuxAutostartFile;
            if (!File.Exists(f)) return;
            var lines = File.ReadAllLines(f);
            bool changed = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].StartsWith("Exec=", StringComparison.Ordinal)) continue;
                bool minimized = lines[i].Contains("--minimized", StringComparison.Ordinal);
                string want = $"Exec=\"{exe}\"{(minimized ? " --minimized" : "")}";
                if (lines[i] != want) { lines[i] = want; changed = true; }
            }
            if (changed) { File.WriteAllLines(f, lines); log(L.F("Início automático atualizado: {0}", f)); }
        }
        catch (Exception ex) { log(L.F("Aviso: início automático: {0}", ex.Message)); }
    }

    public static void Uninstall(Action<string> log)
    {
        foreach (var f in new[] { Platform.LinuxBinLink, Platform.LinuxDesktopFile, Platform.LinuxLinkDesktopFile, Platform.LinuxIcon,
                                  Platform.LinuxAutostartFile, DesktopShortcut ?? "" })
        {
            if (f.Length == 0) continue;
            try
            {
                var fi = new FileInfo(f);
                if (fi.Exists || fi.LinkTarget != null) { fi.Delete(); log(L.F("Removido: {0}", f)); }
            }
            catch (Exception ex) { log(L.F("Aviso: não consegui remover {0}: {1}", f, ex.Message)); }
        }
        RefreshDesktopDatabase();
    }

    private static void RefreshDesktopDatabase()
    {
        // Opcionais: nem toda distribuição tem; falha é ignorada.
        Platform.Run("update-desktop-database", new[] { Path.GetDirectoryName(Platform.LinuxDesktopFile)! }, 10000);
        Platform.Run("gtk-update-icon-cache", new[] { "-q", "-t", Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Platform.LinuxIcon)!, "..", "..")) }, 10000);
    }
}
