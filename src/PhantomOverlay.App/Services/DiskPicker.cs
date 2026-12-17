using Avalonia.Controls;
using Avalonia.Threading;

namespace PhantomOverlay.Services;

/// <summary>
/// Caixa para escolher o disco dos itens de disco: "Todos (o mais ocupado)" ou um disco ("D:  Samsung SSD 980").
/// O nome do modelo chega depois (a leitura das unidades é lenta). Disco escolhido que não está ligado continua na lista.
/// </summary>
public static class DiskPicker
{
    private static Dictionary<string, string>? _models; // letra ("C:") → modelo
    private static Task? _loading;

    public static ComboBox Create(string? current, Action<string?> changed)
    {
        var combo = new ComboBox { MinWidth = 260 };
        combo.Classes.Add("nopersist");
        var keys = DiskActivity.Disks().ToList();
        if (!string.IsNullOrEmpty(current) && !keys.Contains(current)) keys.Add(current);

        var items = new List<ComboBoxItem> { new() { Content = L.T("Todos (o mais ocupado)"), Tag = null } };
        items.AddRange(keys.Select(k => new ComboBoxItem { Content = Text(k), Tag = k }));
        combo.ItemsSource = items;
        combo.SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == (string.IsNullOrEmpty(current) ? null : current)) ?? items[0];
        bool quiet = false;
        combo.SelectionChanged += (_, _) =>
        {
            if (!quiet && combo.SelectedItem is ComboBoxItem it) changed((string?)it.Tag);
        };

        // Nome do modelo ao lado da letra, quando a leitura das unidades terminar.
        if (_models == null && OperatingSystem.IsWindows())
        {
            _loading ??= Task.Run(() =>
            {
                try { _models = DriveMap.Read().Where(c => c.Disk.Length > 0).ToDictionary(c => c.Letter, c => c.Disk, StringComparer.OrdinalIgnoreCase); }
                catch { _models = new(); }
            });
            _loading.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                foreach (var it in items) if (it.Tag is string k) it.Content = Text(k);
                // A caixa fechada guarda o texto do item escolhido: escolhe de novo para mostrar o nome novo.
                var sel = combo.SelectedItem;
                quiet = true;
                combo.SelectedItem = null;
                combo.SelectedItem = sel;
                quiet = false;
            }));
        }
        return combo;
    }

    private static string Text(string key)
    {
        string name = DiskActivity.DisplayName(key);
        if (!DiskActivity.Disks().Contains(key)) return L.F("{0} (não encontrado)", name);
        string first = key.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return _models != null && _models.TryGetValue(first, out var model) ? $"{name}  ·  {model}" : name;
    }
}
