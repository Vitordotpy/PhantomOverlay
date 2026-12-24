using Material.Icons;

namespace PhantomOverlay.Views;

/// <summary>Item do menu: Page = nome da tela (classe Views.Pages.{Page}Page).</summary>
public sealed record NavItem(string Page, string Label, MaterialIconKind Icon, bool WindowsOnly = false);

/// <summary>Categoria recolhível do menu. Title null = itens soltos no topo.</summary>
public sealed record NavGroup(string? Title, NavItem[] Items);

public static class Nav
{
    public static readonly NavGroup[] Groups =
    {
        new(null, new NavItem[]
        {
            new("Dash", "Visão geral", MaterialIconKind.ViewDashboardOutline),
        }),
        new("HARDWARE", new NavItem[]
        {
            new("System", "Sistema", MaterialIconKind.Monitor),
            new("Sensors", "Sensores", MaterialIconKind.Thermometer),
            new("Gpu", "Placa de vídeo", MaterialIconKind.ExpansionCard),
            new("Disks", "Discos", MaterialIconKind.Harddisk),
            new("DiskInfo", "Disk Info (S.M.A.R.T.)", MaterialIconKind.HeartPulse),
            new("DiskMark", "Disk Mark", MaterialIconKind.SpeedometerMedium),
            new("Space", "Uso do espaço", MaterialIconKind.ViewQuilt),
            new("Energy", "Energia", MaterialIconKind.BatteryCharging),
            new("Net", "Rede", MaterialIconKind.Wifi),
        }),
        new("JOGOS", new NavItem[]
        {
            new("Launcher", "Biblioteca", MaterialIconKind.GamepadVariantOutline),
            new("Games", "FPS estimado", MaterialIconKind.ChartBar),
            new("Bottleneck", "Gargalo", MaterialIconKind.ScaleBalance),
            new("Overlay", "Overlay", MaterialIconKind.Layers),
            new("Upscale", "Upscaling", MaterialIconKind.ArrowExpandAll),
            new("Soundpad", "Soundpad", MaterialIconKind.MusicBoxMultipleOutline),
        }),
        new("DESEMPENHO", new NavItem[]
        {
            new("Bench", "Benchmark", MaterialIconKind.Speedometer),
            new("Stress", "Stress test", MaterialIconKind.Fire),
            new("Oc", "Overclock", MaterialIconKind.FlashOutline),
        }),
        new("FERRAMENTAS", new NavItem[]
        {
            new("Optimize", "Otimização", MaterialIconKind.RocketLaunchOutline),
            new("Startup", "Inicialização", MaterialIconKind.PowerSettings),
            new("Apps", "Instalar apps", MaterialIconKind.PackageDown),
            new("Driver", "Drivers", MaterialIconKind.Chip, WindowsOnly: true),
            new("Integ", "Integração", MaterialIconKind.LightbulbOnOutline),
            new("Share", "Compartilhar tela", MaterialIconKind.MonitorShare),
            new("Wallpaper", "Papel de parede", MaterialIconKind.Wallpaper),
        }),
        new("MAKER", new NavItem[]
        {
            new("MakerPorts", "Portas COM", MaterialIconKind.SerialPort),
            new("MakerDrv", "Drivers seriais", MaterialIconKind.Usb, WindowsOnly: true),
        }),
        new(null, new NavItem[]
        {
            new("Settings", "Configurações", MaterialIconKind.CogOutline),
            new("Logs", "Logs", MaterialIconKind.TextBoxSearchOutline),
        }),
    };

    public static IEnumerable<NavItem> AllItems => Groups.SelectMany(g => g.Items);
}
