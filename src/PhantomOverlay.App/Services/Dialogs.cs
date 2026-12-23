using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PhantomOverlay.Services;

/// <summary>
/// Substitui o MessageBox do WPF. Tudo é assíncrono: <c>await Dialogs.Info(...)</c>, <c>if (await Dialogs.Confirm(...))</c>.
/// Os diálogos seguem o tema (cartão escuro/claro, botões primary/outline).
/// </summary>
public static class Dialogs
{
    public static Task Info(string text, string title = "PhantomOverlay") => Show(title, text, L.T("OK"), null).ContinueWith(_ => { });
    public static Task Warn(string text, string title = "PhantomOverlay") => Show(title, text, L.T("OK"), null).ContinueWith(_ => { });
    public static Task Error(string text, string title = "PhantomOverlay") => Show(title, text, L.T("OK"), null).ContinueWith(_ => { });

    /// <summary>Pergunta sim/não. Retorna true em "Sim". yes/no null = "Sim"/"Não" no idioma escolhido.</summary>
    public static async Task<bool> Confirm(string text, string title = "PhantomOverlay", string? yes = null, string? no = null)
        => await Show(title, text, yes ?? L.T("Sim"), no ?? L.T("Não")) == true;

    /// <summary>Caixa com texto e botões; retorna true (primário), false (secundário) ou null (fechada).</summary>
    public static async Task<bool?> Show(string title, string text, string primary, string? secondary)
    {
        var owner = Hub.MainWindow;
        bool? result = null;
        var win = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = owner == null,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        var ok = new Button { Content = primary, IsDefault = true };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => { result = true; win.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        if (secondary != null)
        {
            var cancel = new Button { Content = secondary, IsCancel = true };
            cancel.Classes.Add("outline");
            cancel.Click += (_, _) => { result = false; win.Close(); };
            buttons.Children.Add(cancel);
        }
        buttons.Children.Add(ok);

        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        win.Content = new Border
        {
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Children =
                {
                    heading,
                    new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 22) },
                    buttons,
                }
            }
        };

        if (owner != null && owner.IsVisible) await win.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            win.Closed += (_, _) => tcs.TrySetResult();
            win.Show();
            await tcs.Task;
        }
        return result;
    }

    /// <summary>Pede um texto (ex.: nome de um perfil). Retorna null se cancelado ou vazio.</summary>
    public static async Task<string?> Prompt(string title, string text, string initial = "")
    {
        var owner = Hub.MainWindow;
        string? result = null;
        var win = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = owner == null,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        var box = new TextBox { Text = initial, MaxLength = 40, Margin = new Thickness(0, 0, 0, 22) };
        box.Classes.Add("nopersist");
        var ok = new Button { Content = L.T("OK"), IsDefault = true };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => { result = box.Text?.Trim(); win.Close(); };
        var cancel = new Button { Content = L.T("Cancelar"), IsCancel = true };
        cancel.Classes.Add("outline");
        cancel.Click += (_, _) => win.Close();
        win.Content = new Border
        {
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) },
                    box,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { cancel, ok } },
                }
            }
        };
        win.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        if (owner != null && owner.IsVisible) await win.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            win.Closed += (_, _) => tcs.TrySetResult();
            win.Show();
            await tcs.Task;
        }
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    // ---------------- Arquivos ----------------

    /// <summary>Escolher um arquivo para abrir. filters: ("Programas", new[] {"*.exe"}).</summary>
    public static async Task<string?> OpenFile(string title, params (string Name, string[] Patterns)[] filters)
    {
        var sp = Hub.MainWindow?.StorageProvider;
        if (sp == null) return null;
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>Escolher vários arquivos para abrir. Vazio se cancelado.</summary>
    public static async Task<List<string>> OpenFiles(string title, params (string Name, string[] Patterns)[] filters)
    {
        var sp = Hub.MainWindow?.StorageProvider;
        if (sp == null) return new();
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    /// <summary>Escolher onde salvar.</summary>
    public static async Task<string?> SaveFile(string title, string suggestedName, params (string Name, string[] Patterns)[] filters)
    {
        var sp = Hub.MainWindow?.StorageProvider;
        if (sp == null) return null;
        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            FileTypeChoices = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>Escolher uma pasta.</summary>
    public static async Task<string?> PickFolder(string title)
    {
        var sp = Hub.MainWindow?.StorageProvider;
        if (sp == null) return null;
        var list = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return list.Count > 0 ? list[0].TryGetLocalPath() : null;
    }

    /// <summary>Abre um endereço ou arquivo com o programa padrão do sistema.</summary>
    public static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            else
                System.Diagnostics.Process.Start("xdg-open", url);
        }
        catch { }
    }
}
