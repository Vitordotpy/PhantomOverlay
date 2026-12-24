using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PhantomOverlay.Installer;

/// <summary>Integração com o Windows: atalhos, "Aplicativos instalados" (HKLM), tarefa agendada e remoção atrasada.</summary>
public static class WinIntegration
{
    private const string LinkName = "PhantomOverlay.lnk";

    // Instalação para todos os usuários (Arquivos de Programas + HKLM): atalhos no Menu Iniciar/Área de Trabalho públicos.
    public static string StartMenuLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), LinkName);
    public static string DesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), LinkName);
    // Os do usuário atual também são removidos (se alguém criou um à mão ou por uma versão antiga).
    private static string UserStartMenuLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), LinkName);
    private static string UserDesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), LinkName);

    public static bool DesktopShortcutExists => File.Exists(DesktopLink) || File.Exists(UserDesktopLink);

    public static void CreateShortcuts(string exe, bool desktop, Action<string> log)
    {
        string dir = Path.GetDirectoryName(exe)!;
        const string desc = "Monitor de hardware, overlay de FPS e benchmarks";
        ShellLink.Create(StartMenuLink, exe, dir, desc);
        log($"Atalho criado: {StartMenuLink}");
        if (!Platform.SamePath(UserStartMenuLink, StartMenuLink)) TryDelete(UserStartMenuLink);
        if (desktop)
        {
            ShellLink.Create(DesktopLink, exe, dir, desc);
            log($"Atalho criado: {DesktopLink}");
            if (!Platform.SamePath(UserDesktopLink, DesktopLink)) TryDelete(UserDesktopLink);
        }
        else
        {
            TryDelete(DesktopLink);
            TryDelete(UserDesktopLink);
        }
    }

    public static void RemoveShortcuts(Action<string> log)
    {
        foreach (var l in new[] { StartMenuLink, DesktopLink, UserStartMenuLink, UserDesktopLink })
            if (TryDelete(l)) log($"Atalho removido: {l}");
    }

    private static bool TryDelete(string path)
    {
        try { if (!File.Exists(path)) return false; File.Delete(path); return true; } catch { return false; }
    }

    // ---- Aplicativos instalados ----

    public static void Register(string dir, string version, Action<string> log)
    {
        string exe = Path.Combine(dir, Platform.AppExeName);
        string setup = Path.Combine(dir, Platform.SetupCopyName);
        long kb = Platform.DirSizeBytes(dir) / 1024;
        using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var k = hk.CreateSubKey(Platform.UninstallKey, writable: true);
        k.SetValue("DisplayName", Platform.AppName);
        k.SetValue("DisplayVersion", version);
        k.SetValue("Publisher", Platform.Publisher);
        k.SetValue("DisplayIcon", $"\"{exe}\",0");
        k.SetValue("InstallLocation", dir);
        k.SetValue("UninstallString", $"\"{setup}\" --uninstall");
        k.SetValue("QuietUninstallString", $"\"{setup}\" --uninstall --silent");
        k.SetValue("URLInfoAbout", Platform.RepoUrl);
        k.SetValue("HelpLink", Platform.RepoUrl);
        k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        k.SetValue("EstimatedSize", (int)Math.Min(kb, int.MaxValue), RegistryValueKind.DWord);
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        log($@"Registrado em HKLM\{Platform.UninstallKey} ({kb / 1024} MB).");
    }

    public static void Unregister(Action<string> log)
    {
        try
        {
            using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            hk.DeleteSubKeyTree(Platform.UninstallKey, throwOnMissingSubKey: false);
            log("Entrada de Aplicativos instalados removida.");
        }
        catch (Exception ex) { log($"Aviso: não consegui remover a entrada do registro: {ex.Message}"); }
        // Link phantomoverlay:// que o app registra para o usuário (Compartilhar tela).
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\phantomoverlay", throwOnMissingSubKey: false); }
        catch (Exception ex) { log($"Aviso: não consegui remover o link phantomoverlay:// do registro: {ex.Message}"); }
    }

    // ---- Tarefa agendada "PhantomOverlay" (Iniciar com o Windows, criada pelo app em AutoStart.cs) ----

    /// <summary>XML da tarefa pelo Agendador (COM), sem passar pela página de código do console. null = não existe.</summary>
    private static string? TaskXml()
    {
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t == null) return null;
            dynamic svc = Activator.CreateInstance(t)!;
            svc.Connect();
            dynamic folder = svc.GetFolder("\\");
            dynamic task = folder.GetTask(Platform.TaskName);
            return (string)task.Xml;
        }
        catch { return null; }
    }

    public static bool TaskExists() =>
        Platform.Run("schtasks.exe", $"/Query /TN \"{Platform.TaskName}\"").Code == 0;

    /// <summary>Se a tarefa existir e apontar para outro caminho, regrava apontando para o exe novo (mesmo /Create /XML do app).</summary>
    public static void RepointTask(string exe, Action<string> log)
    {
        string? xml = TaskXml();
        if (xml == null)
        {
            if (TaskExists()) log("Aviso: a tarefa agendada existe, mas não consegui lê-la; ficou como estava.");
            return;
        }
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var doc = XDocument.Parse(xml);
        var execEl = doc.Descendants(ns + "Exec").FirstOrDefault();
        var cmd = execEl?.Element(ns + "Command");
        if (execEl == null || cmd == null) return;
        string current = Environment.ExpandEnvironmentVariables(cmd.Value.Trim().Trim('"'));
        if (current.Length > 0 && Platform.SamePath(current, exe))
        {
            log("Tarefa agendada já aponta para a pasta instalada.");
            return;
        }
        cmd.Value = exe;
        var wd = execEl.Element(ns + "WorkingDirectory");
        if (wd == null) execEl.Add(wd = new XElement(ns + "WorkingDirectory"));
        wd.Value = Path.GetDirectoryName(exe) ?? "";

        string tmp = Path.Combine(Path.GetTempPath(), $"phantomoverlay-task-{Guid.NewGuid():N}.xml");
        try
        {
            using (var w = new StreamWriter(tmp, false, Encoding.Unicode)) doc.Save(w);
            var r = Platform.Run("schtasks.exe", $"/Create /TN \"{Platform.TaskName}\" /XML \"{tmp}\" /F");
            log(r.Code == 0 ? $"Tarefa agendada atualizada para {exe}." : $"Aviso: não consegui atualizar a tarefa agendada: {r.Output.Trim()}");
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static void DeleteTask(Action<string> log)
    {
        var r = Platform.Run("schtasks.exe", $"/Delete /TN \"{Platform.TaskName}\" /F");
        log(r.Code == 0 ? "Tarefa agendada removida." : "Sem tarefa agendada para remover.");
    }

    // ---- Remoção da pasta onde este próprio .exe está ----

    /// <summary>
    /// Apaga a pasta depois que este processo sair (o .exe em uso não pode ser apagado antes). Chamado no fim do Main;
    /// o cmd tenta a cada ~1 s por até 30 s.
    /// </summary>
    public static void DeleteDirAfterExit(string dir)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"/d /q /c for /l %i in (1,1,30) do @(ping -n 2 127.0.0.1 >nul & rd /s /q \"{dir}\" 2>nul & if not exist \"{dir}\" exit /b 0)")
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        System.Diagnostics.Process.Start(psi);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, int dwFlags);

    /// <summary>Marca um arquivo para ser apagado no próximo reinício (cópia temporária do instalador).</summary>
    public static void DeleteOnReboot(string path)
    {
        try { MoveFileEx(path, null, 4 /* MOVEFILE_DELAY_UNTIL_REBOOT */); } catch { }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    /// <summary>Instalador é WinExe: para --help/--silent num terminal, escreve no console de quem chamou.</summary>
    public static bool AttachParentConsole()
    {
        try { return AttachConsole(-1); } catch { return false; }
    }
}

/// <summary>Atalho .lnk pelo IShellLinkW do próprio Windows (COM), sem PowerShell nem WScript.</summary>
internal static class ShellLink
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    public static void Create(string linkPath, string target, string workDir, string description, string args = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        var link = (IShellLinkW)new CShellLink();
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(workDir);
            link.SetArguments(args);
            link.SetDescription(description);
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(linkPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>Destino de um atalho (para testes).</summary>
    public static string GetTarget(string linkPath)
    {
        var link = (IShellLinkW)new CShellLink();
        try
        {
            ((IPersistFile)link).Load(linkPath, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            return sb.ToString();
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
}
