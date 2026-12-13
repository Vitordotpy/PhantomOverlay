# Migração WPF → Avalonia (PhantomOverlay)

Esta pasta guarda a interface WPF antiga **só como referência** (não é compilada). A interface nova está em
`src/PhantomOverlay.App` (Avalonia 12.2.1, .NET 10). A lógica (sensores, benchmarks, discos...) está em
`src/PhantomOverlay.Core` e já compila: **não reescreva lógica, só a tela**.

Referência pronta, copie o estilo dela: `src/PhantomOverlay.App/Views/Pages/SystemPage.axaml(.cs)`.

## Estrutura

- Cada tela do menu = `Views/Pages/{Nome}Page.axaml` + `.axaml.cs`, classe `PhantomOverlay.Views.Pages.{Nome}Page : PageBase`.
  O nome vem de `Views/Nav.cs` (`Dash`, `Sensors`, `Gpu`, `Disks`, ...). A MainWindow acha a classe sozinha por reflexão
  e cria **todas** as telas na abertura (como no WPF). Não é preciso registrar nada.
- `PageBase` (UserControl): `OnShown()` é chamado sempre que a tela é aberta pelo menu (o `switch (page)` do antigo
  `Nav_Checked` vira `OnShown`). `OnAppClosing()` ao sair do app (parar testes/timers; o antigo `Closed` da MainWindow).
- Raiz do XAML: `<pages:PageBase xmlns:pages="clr-namespace:PhantomOverlay.Views.Pages" x:Class="PhantomOverlay.Views.Pages.XPage">`.
  Tipos da lógica: `xmlns:core="clr-namespace:PhantomOverlay;assembly=PhantomOverlay.Core"`.
- Construtor: `InitializeComponent();` (os campos `x:Name` são gerados automaticamente, como no WPF).

## Estado compartilhado: `Services/Hub.cs` (o que antes era campo da MainWindow)

| WPF (MainWindow)                         | Avalonia                                                    |
|------------------------------------------|-------------------------------------------------------------|
| `_settings`                              | `Hub.Settings` (salvar: `Hub.Settings.Save()`)              |
| `_monitor`, `_monitor.Rows`              | `Hub.Monitor`, `Hub.Monitor.Rows`                           |
| `_gpus`, `_cpuName`, `_gpuName`          | `Hub.Gpus`, `Hub.CpuName`, `Hub.GpuName`                    |
| `_frames` (FrameMonitor)                 | `Hub.Frames`                                                |
| `_timer.Tick` (1 s)                      | `Hub.Tick += ...` no construtor (confira `IsVisible`)       |
| fim de `LoadSensors()`                   | `Hub.SensorsLoaded` / `Hub.SensorsReady`                    |
| fim de `LoadGpu()` (InitGames, InitOc...)| `Hub.GpusLoaded` / `Hub.GpusReady` (CpuName já preenchido)  |
| `_gpuBenchActive` (pausa sensores)       | `Hub.PauseSensors = true/false`                             |
| `SideStress.Text = ...`                  | `Hub.TestStatus = "rodando"/"parado"`                       |
| `MainGpuTemp()/MainGpuPower()/MainGpuPerfCap()` | `Hub.MainGpuTemp()/MainGpuPower()/MainGpuPerfCap()/MainGpuLoad()` |
| `AddEvent(icon, title, detail, value)`   | `Hub.AddEvent(icon, title, detail, value)`; lista `Hub.Events`, evento `Hub.EventsChanged` |
| `Toast(title, text, icon)`               | `Hub.Toast(title, text, icon)`                              |
| `_lastNet` (Rede → relatório)            | `Hub.LastNet`                                               |
| ir para outra tela (`NavBench.IsChecked = true`) | `Hub.Navigate?.Invoke("Bench")`                     |
| `HwndSource.AddHook` (WM_HOTKEY etc.)    | `Hub.WndProc += (IntPtr hwnd, uint msg, IntPtr w, IntPtr l, ref bool handled) => ...` |
| handle da janela principal               | `Hub.MainWindow!.TryGetPlatformHandle()?.Handle`            |
| unidades / USB (WM_DEVICECHANGE)         | `Services/DeviceWatcher`: `Drives`, `DrivesChanged`, `UsbChanged` |

Ícones: o `icon` de `AddEvent`/`Toast` agora é o **nome de um `MaterialIconKind`** (ex.: `"Usb"`, `"Fire"`, `"Speedometer"`),
não mais um glifo Segoe.

## Diálogos e arquivos: `Services/Dialogs.cs`

- `MessageBox.Show(texto)` → `await Dialogs.Info(texto)` / `Dialogs.Warn` / `Dialogs.Error` (o handler vira `async void`).
- Sim/Não → `if (await Dialogs.Confirm(texto)) ...` (`Confirm(texto, titulo, "Sim", "Não")`).
- `SaveFileDialog` → `await Dialogs.SaveFile(titulo, nomeSugerido, ("HTML", new[]{"*.html"}))` (retorna caminho ou null).
- `OpenFileDialog` → `await Dialogs.OpenFile(titulo, ("Programas", new[]{"*.exe"}))`. Pasta → `Dialogs.PickFolder`.
- `Process.Start(url) { UseShellExecute }` para abrir link/arquivo → `Dialogs.OpenUrl(url)`.

## Tema e estilos (`Styles/Theme.axaml`) — por classe

| WPF                                         | Avalonia                                   |
|---------------------------------------------|--------------------------------------------|
| `Style="{StaticResource H1}"`               | `Classes="h1"` (também `sub`, `label`, `big`, `hero`) |
| `Style="{StaticResource CardBorder}"`       | `<Border Classes="card">`                  |
| `PrimaryButton` / `OutlineButton`           | `<Button Classes="primary">` / `Classes="outline"` |
| `Chip` (RadioButton)                        | `<RadioButton Classes="chip" GroupName="...">` (também `ToggleButton Classes="chip"`) |
| `NavItem`, `NavGroup`, `CaptionButton`      | (só a MainWindow usa)                      |
| `ListNavItem` / `PlainItem` (ItemContainerStyle) | `<ListBox Classes="navlist">` / `Classes="plain"` |
| `MonoCell`, `MutedCell`, `MutedMonoCell`, `FontFamily="{StaticResource Mono}"` | `Classes="mono"`, `"muted"`, `"mono muted"` (ou `FontFamily="{DynamicResource Mono}"`) |
| CheckBox (já era interruptor)               | `<CheckBox>` normal (o tema já desenha como interruptor) |
| `TextBox Tag="placeholder"`                 | `<TextBox PlaceholderText="...">`          |
| `PasswordBox`                               | `<TextBox PasswordChar="●">` (`Password` → `Text`) |
| Paleta `{DynamicResource Fg}` etc.          | igual: `Bg, Panel, Card, Hover, Line, LineStrong, Fg, Muted, Faint, Ink` |
| `(Brush)FindResource("Fg")` em código       | `ThemeService.Brush("Fg")`, cor: `ThemeService.GetColor("Fg")` |
| `ThemeManager.IsLight`                      | `ThemeService.IsLight`                     |
| `CardTemplate` (Energia/Rede/Discos)        | copie o template para os `DataTemplates` da tela (ver "DataTriggers" abaixo) |

Ícones Segoe (`FontFamily="{StaticResource Icons}" Text="&#xE...;"`) → `xmlns:mi="clr-namespace:Material.Icons.Avalonia;assembly=Material.Icons.Avalonia"`
e `<mi:MaterialIcon Kind="Thermometer" Width="16" Height="16"/>` (escolha o equivalente; em código `MaterialIconKind.X`).

## Diferenças de API WPF → Avalonia (as que mais aparecem)

- `Visibility="Collapsed"` / `.Visibility = Visibility.Visible` → `IsVisible="False"` / `.IsVisible = true`.
- `Visibility="Hidden"` (ocupa espaço) → `Opacity="0"`.
- `Grid.RowDefinitions` → atalho `RowDefinitions="Auto,*"`, `ColumnDefinitions="220,24,*"`.
- `ToolTip="..."` → `ToolTip.Tip="..."`.
- `DataTrigger`/`Trigger` não existem: use binding direto (`IsVisible="{Binding IsAlert}"`, `IsVisible="{Binding !IsAlert}"`),
  classes condicionais (`Classes.alert="{Binding IsAlert}"` + estilo `Border.alert` em `<pages:PageBase.Styles>`) ou converter.
- `DataTemplate DataType="{x:Type local:X}"` → `DataType="core:X"`; templates implícitos vão em `<pages:PageBase.DataTemplates>`.
- `ItemsControl.ItemsPanel` + `UniformGrid` igual (`<UniformGrid Columns="3"/>`). `WrapPanel` igual.
- `ICollectionView` / `ListCollectionView` / `CollectionViewSource` (filtro, ordenação, grupos) **não existem**:
  filtre/ordene com LINQ e reatribua `ItemsSource`, ou use `DataGridCollectionView` (`Avalonia.Collections`) no DataGrid
  (suporta `Filter`, `SortDescriptions`, `GroupDescriptions` com `DataGridPathGroupDescription`).
- `DataGrid`: igual em geral; `DataGridTextColumn Binding="{Binding X}"`, `Width="*"`; `ElementStyle` → use `DataGridTemplateColumn`
  com `CellTemplate`. `IsReadOnly="True"` já é padrão no tema.
- `TextBlock.Inlines`/`Run` existem. `TextTrimming="CharacterEllipsis"` igual.
- `Canvas`, `Polyline`, `Path`, `Line`, `Rectangle`, `Ellipse` existem (namespace padrão). `Polyline.Points` = `IList<Point>`
  (`new Points()` ou `List<Point>`), `Point` = `Avalonia.Point`. `PathGeometry`/`StreamGeometry` existem; `Geometry.Empty` não:
  use `null`. Não há `Freeze()`.
- Anel/arco de progresso pronto: `xmlns:c="clr-namespace:PhantomOverlay.Controls"` e `<c:RingArc Fraction="0.42" Thickness="8"/>`.
- `ScaleTransform`, `RotateTransform`, `RenderTransformOrigin="0,0.5"` existem (origem relativa: `"0%,50%"` também funciona).
- `SizeChanged` existe (`e.NewSize`). `ActualWidth/ActualHeight` → `Bounds.Width/Bounds.Height`.
- `Dispatcher.Invoke/BeginInvoke` → `Dispatcher.UIThread.Post(...)` / `await Dispatcher.UIThread.InvokeAsync(...)`.
  `DispatcherTimer` igual (`Avalonia.Threading.DispatcherTimer`, `Interval`, `Tick`, `Start/Stop`).
- `RoutedEventArgs` → `Avalonia.Interactivity.RoutedEventArgs`; handlers com `object? sender`.
- `Checked`/`Unchecked` de CheckBox/RadioButton/ToggleButton → `IsCheckedChanged` (confira `IsChecked == true`).
  `Click` igual. `TextChanged` igual. `SelectionChanged` igual. `ValueChanged` (Slider) → `ValueChanged` (`RangeBaseValueChangedEventArgs`).
- `PasswordBox.Password` → `TextBox.Text`. `ComboBoxItem Content` igual; `SelectedValuePath` não existe: use `Tag` ou `SelectedItem`.
- `WriteableBitmap` → `Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(w,h), new Vector(96,96), PixelFormat.Bgra8888, AlphaFormat.Premul)`;
  escrever: `using var fb = bmp.Lock(); Marshal.Copy(pixels, 0, fb.Address, ...)`; depois `image.InvalidateVisual()`.
- `BitmapImage(new Uri(...))` → `new Bitmap(AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/x.png")))` ou `new Bitmap(caminho)`.
- `Cursor="Hand"` igual. `Cursors.Hand` → `new Cursor(StandardCursorType.Hand)`.
- `FindName("X")` → `this.FindControl<Control>("X")` (ou use o campo gerado).
- `Window.Owner`/`ShowDialog()` → `await win.ShowDialog(Hub.MainWindow!)`.
- `SystemParameters.WorkArea` → `Screens.Primary.WorkingArea` (pixels; divida por `Scaling`).
- `Brushes.X`, `SolidColorBrush`, `Color.FromRgb` existem em `Avalonia.Media`.

## Windows × Linux

O app também vai rodar no Linux. Código que só existe no Windows (WMI, registro, ETW, Direct3D, `user32`/`kernel32`,
`winget`, PawnIO) deve ficar atrás de `if (OperatingSystem.IsWindows())` quando for chamado de uma tela que também aparece
no Linux. Telas inteiras só de Windows estão marcadas `WindowsOnly` em `Nav.cs` (Otimização, Inicialização, Instalar apps,
Drivers, Portas COM, Drivers seriais): nelas não precisa proteger cada chamada.

## Regras

- Não mude a lógica nem textos (português, tom e conteúdo iguais ao WPF), só a tecnologia da tela.
- Não edite arquivos compartilhados (`Hub.cs`, `Theme.axaml`, `MainWindow.*`, `Nav.cs`, `Dialogs.cs`, Core). Se faltar algo
  neles, implemente dentro da sua tela e diga no relatório o que deveria ir para o compartilhado.
- Controles novos reutilizáveis: `Controls/{Tela}{Nome}.cs` (prefixo da tela, para não colidir com outras telas).
- Compile com `dotnet build src/PhantomOverlay.App/PhantomOverlay.App.csproj -nologo -v q` até 0 erros.
- Para ver a tela: `src/PhantomOverlay.App/bin/Debug/net10.0/PhantomOverlay.exe --screenshot C:\caminho\x.png Sensors`
  (abre, navega para a tela, espera ~5 s, salva a janela em PNG e fecha). Abra o PNG para conferir o visual.
