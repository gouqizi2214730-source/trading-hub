using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using TradingHub.App.Services;
using TradingHub.App.Windows;

namespace TradingHub.App.Views;

/// <summary>Ajustes generales de la plataforma.</summary>
internal sealed class SettingsView : UserControl, IPage
{
    private readonly AppServices _svc;
    private readonly Action<string> _status;

    public SettingsView(AppServices svc, Action<string> status)
    {
        _svc = svc;
        _status = status;
        // el margen va en el contenido: con Padding en el ScrollViewer el final quedaba tapado y no se podía bajar
        var content = Build();
        content.Margin = new Thickness(28, 24, 28, 32);
        Content = new ScrollViewer { Content = content };
    }

    public void OnShown()
    {
    }

    private int _tick;

    public void OnTimer()
    {
        if (IsVisible && ++_tick % 8 == 0) RefreshSleep(); // ~2 s
    }

    private Control Build()
    {
        var s = _svc.Settings;

        // zona horaria: las habituales primero
        var tz = new ComboBox { MinWidth = 320 };
        var common = new[] { "America/Argentina/Buenos_Aires", "America/New_York", "America/Chicago", "Europe/London", "Europe/Madrid", "UTC" };
        tz.Items.Add(new ComboBoxItem { Content = $"Hora de esta {Os.Device} ({TimeZoneInfo.Local.Id})", Tag = "" });
        foreach (var id in common)
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z)) tz.Items.Add(new ComboBoxItem { Content = Label(z), Tag = z.Id });
        tz.Items.Add(new Separator());
        foreach (var z in TimeZoneInfo.GetSystemTimeZones().Where(z => !common.Contains(z.Id)).OrderBy(z => z.BaseUtcOffset).ThenBy(z => z.Id))
            tz.Items.Add(new ComboBoxItem { Content = Label(z), Tag = z.Id });
        tz.SelectedItem = tz.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == (s.TimeZoneId ?? "")) ?? tz.Items[0];
        tz.SelectionChanged += (_, _) =>
        {
            if (tz.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            s.TimeZoneId = id == "" ? null : id;
            s.Save();
            if (TopLevel.GetTopLevel(this) is MainWindow w)
            {
                foreach (var t in w.Trading.Tabs)
                {
                    if (t.Model == null) continue;
                    t.Model.Settings.TimeZoneId = s.TimeZoneId;
                    t.Model.Invalidate();
                }
            }

            _status("Zona horaria actualizada");
        };

        var confirm = Switch(s.ConfirmRealOrders, v => s.ConfirmRealOrders = v);
        var sounds = Switch(s.SoundAlerts, v => s.SoundAlerts = v);
        var record = Switch(s.RecordLiveData, v =>
        {
            s.RecordLiveData = v;
            _svc.Hub.RecordLive = v;
        });

        var appearance = new Ui.Segmented<string>(new[] { (AppTheme.Dark, "Oscuro", (string?)"Negro"), (AppTheme.Light, "Claro", "Blanco") });
        appearance.Select(AppTheme.IsLight ? AppTheme.Light : AppTheme.Dark);
        appearance.SelectionChanged += mode =>
        {
            s.ThemeMode = mode;
            s.Save();
            AppTheme.Apply(mode);
        };
        var language = new ComboBox { MinWidth = 200 };
        foreach (var (code, name) in Localization.Lang.Available) language.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        language.SelectedItem = language.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == Localization.Lang.Current);
        var restart = Ui.Button("Reiniciar ahora", MaterialIconKind.Restart, Localization.Lang.Restart);
        restart.IsVisible = false;
        var languageNote = new TextBlock { Text = "Se aplica al volver a abrir Trading Hub.", Classes = { "muted", "small" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is not ComboBoxItem { Tag: string code }) return;
            s.Language = code;
            s.Save();
            bool changed = code != Localization.Lang.Current;
            restart.IsVisible = languageNote.IsVisible = changed;
        };

        var general = Section("General", MaterialIconKind.TuneVariant,
            BuildProxy(),
            Setting("Idioma", "Español, inglés o chino. Claude también te contesta en ese idioma.", Ui.V(6, language, Ui.H(8, languageNote, restart))),
            Setting("Apariencia", "Negro o blanco en toda la plataforma (también con el botón de sol/luna arriba). Los colores propios de cada gráfico se mantienen.", appearance),
            Setting("Zona horaria de los gráficos", "Horas del eje de tiempo, la cinta y las sesiones.", tz),
            Setting("Sonidos de alerta", "Alertas de precio, Big Trades y avisos de indicadores.", sounds)
            );

        var trading = Section("Operar", MaterialIconKind.SwapVertical,
            Setting("Confirmar órdenes reales", "Pide confirmación antes de enviar órdenes a cuentas reales (además de lo configurado en cada conexión).", confirm),
            Setting("Cuenta simulada", $"Saldo inicial {_svc.Portfolio.BeginBalance:N2}. Las órdenes del simulador se llenan con la cola del libro y el tape real.", new TextBlock()));

        var tickHistory = new ComboBox { MinWidth = 200 };
        foreach (var (hours, label) in new[] { (2.0, "2 horas"), (6.0, "6 horas"), (24.0, "1 día"), (72.0, "3 días"), (168.0, "7 días"), (336.0, "14 días"), (720.0, "30 días"), (1440.0, "60 días"), (2160.0, "90 días"), (4320.0, "180 días"), (8760.0, "1 año"), (17520.0, "2 años") })
            tickHistory.Items.Add(new ComboBoxItem { Content = label, Tag = hours });
        tickHistory.SelectedItem = tickHistory.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((double)i.Tag! - s.TickHistoryHours)).First();
        tickHistory.SelectionChanged += (_, _) =>
        {
            if (tickHistory.SelectedItem is not ComboBoxItem { Tag: double h }) return;
            s.TickHistoryHours = h;
            s.Save();
            int n = _svc.Hub.ApplyTickWindow(TimeSpan.FromHours(h));
            _status(n > 0
                ? $"Footprint: trayendo las operaciones reales de {n} mercado(s) abierto(s); los gráficos se actualizan solos al terminar"
                : "Footprint: listo, se aplica a la historia que cargues desde ahora");
        };

        var compact = new ComboBox { MinWidth = 200 };
        foreach (var (minutes, label) in new[] { (1, "1 minuto"), (5, "5 minutos"), (15, "15 minutos"), (60, "1 hora") })
            compact.Items.Add(new ComboBoxItem { Content = label, Tag = minutes });
        compact.SelectedItem = compact.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag! == s.CompactMinutes) ?? compact.Items[0];
        compact.SelectionChanged += (_, _) =>
        {
            if (compact.SelectedItem is not ComboBoxItem { Tag: int m }) return;
            s.CompactMinutes = m;
            s.Save();
            _svc.Hub.CompactMinutes = m;
            _status("Resumen de la historia: se aplica a los mercados que abras desde ahora (los ya abiertos, al volver a abrir Trading Hub)");
        };
        long ram = 0;
        try
        {
            ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        }
        catch
        {
            // sin el dato
        }

        var liqHighRes = new ComboBox { MinWidth = 200 };
        foreach (var (mins, label) in new[] { (60, "1 hora (60 min)"), (180, "3 horas (180 min)"), (360, "6 horas (360 min)"), (720, "12 horas (720 min)"), (1440, "24 horas (1 día)"), (2880, "48 horas (2 días)"), (4320, "72 horas (3 días)") })
            liqHighRes.Items.Add(new ComboBoxItem { Content = label, Tag = mins });
        liqHighRes.SelectedItem = liqHighRes.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquidityHighResMinutes)).First();
        liqHighRes.SelectionChanged += (_, _) =>
        {
            if (liqHighRes.SelectedItem is not ComboBoxItem { Tag: int m }) return;
            s.LiquidityHighResMinutes = m;
            s.Save();
            TradingHub.Data.LiquidityHistory.HighResMinutes = m;
            _status("Mapa de calor: ventana de alta resolución actualizada");
        };

        var liqKeepHours = new ComboBox { MinWidth = 200 };
        foreach (var (hrs, label) in new[] { (6, "6 horas"), (12, "12 horas"), (24, "24 horas (1 día)"), (48, "48 horas (2 días)"), (72, "72 horas (3 días)"), (168, "168 horas (7 días)") })
            liqKeepHours.Items.Add(new ComboBoxItem { Content = label, Tag = hrs });
        liqKeepHours.SelectedItem = liqKeepHours.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquidityHours)).First();
        liqKeepHours.SelectionChanged += (_, _) =>
        {
            if (liqKeepHours.SelectedItem is not ComboBoxItem { Tag: int h }) return;
            s.LiquidityHours = h;
            s.Save();
            TradingHub.Data.LiquidityHistory.KeepHours = h;
            _status("Mapa de calor: horas totales en memoria actualizadas");
        };

        var liqSampleSec = new ComboBox { MinWidth = 200 };
        foreach (var (sec, label) in new[] { (1, "1 segundo"), (2, "2 segundos"), (3, "3 segundos"), (5, "5 segundos"), (10, "10 segundos") })
            liqSampleSec.Items.Add(new ComboBoxItem { Content = label, Tag = sec });
        liqSampleSec.SelectedItem = liqSampleSec.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquiditySampleSeconds)).First();
        liqSampleSec.SelectionChanged += (_, _) =>
        {
            if (liqSampleSec.SelectedItem is not ComboBoxItem { Tag: int sec }) return;
            s.LiquiditySampleSeconds = sec;
            s.Save();
            TradingHub.Data.LiquidityHistory.SampleSeconds = sec;
            _status("Mapa de calor: intervalo de muestreo actualizado");
        };

        var liqLevels = new ComboBox { MinWidth = 200 };
        foreach (var (lv, label) in new[] { (50, "50 niveles por lado"), (100, "100 niveles por lado"), (150, "150 niveles por lado"), (250, "250 niveles por lado"), (500, "500 niveles por lado") })
            liqLevels.Items.Add(new ComboBoxItem { Content = label, Tag = lv });
        liqLevels.SelectedItem = liqLevels.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquidityLevelsPerSide)).First();
        liqLevels.SelectionChanged += (_, _) =>
        {
            if (liqLevels.SelectedItem is not ComboBoxItem { Tag: int lv }) return;
            s.LiquidityLevelsPerSide = lv;
            s.Save();
            TradingHub.Data.LiquidityHistory.LevelsPerSide = lv;
            _status("Mapa de calor: niveles de profundidad por lado actualizados");
        };

        var liqOverviewSec = new ComboBox { MinWidth = 200 };
        foreach (var (sec, label) in new[] { (10, "10 segundos"), (15, "15 segundos"), (30, "30 segundos"), (60, "60 segundos (1 min)") })
            liqOverviewSec.Items.Add(new ComboBoxItem { Content = label, Tag = sec });
        liqOverviewSec.SelectedItem = liqOverviewSec.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquidityOverviewBucketSeconds)).First();
        liqOverviewSec.SelectionChanged += (_, _) =>
        {
            if (liqOverviewSec.SelectedItem is not ComboBoxItem { Tag: int sec }) return;
            s.LiquidityOverviewBucketSeconds = sec;
            s.Save();
            TradingHub.Data.LiquidityHistory.OverviewBucketSeconds = sec;
            _status("Mapa de calor: intervalo de compactación actualizado");
        };

        var liqMaxMem = new ComboBox { MinWidth = 200 };
        foreach (var (mb, label) in new[] { (64, "64 MB"), (128, "128 MB"), (256, "256 MB"), (512, "512 MB"), (1024, "1 GB (1024 MB)"), (2048, "2 GB (2048 MB)"), (4096, "4 GB (4096 MB)") })
            liqMaxMem.Items.Add(new ComboBoxItem { Content = label, Tag = mb });
        liqMaxMem.SelectedItem = liqMaxMem.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag! - s.LiquidityMaxMemoryMb)).First();
        liqMaxMem.SelectionChanged += (_, _) =>
        {
            if (liqMaxMem.SelectedItem is not ComboBoxItem { Tag: int mb }) return;
            s.LiquidityMaxMemoryMb = mb;
            s.Save();
            TradingHub.Data.LiquidityHistory.MaxMemoryBytes = (long)mb * 1024L * 1024L;
            _status("Mapa de calor: presupuesto de memoria por instrumento actualizado");
        };

        var data = Section("Datos", MaterialIconKind.DatabaseOutline,
            Setting("Grabar lo que llega en vivo", "Guarda cada operación recibida para reabrir gráficos al instante, hacer replay y backtests.", record),
            Setting("Resumen de la historia más vieja",
                $"Lo bajado que queda antes de la ventana de footprint se carga juntado en tramos de este largo: las velas de ese tramo o más largas quedan exactas (OHLC, volumen, delta y footprint); las más cortas, no. 1 minuto usa unas 4 veces más memoria que 1 hora. Esta computadora tiene {ram / (double)(1L << 30):0} GB: entran unos {TradingHub.Data.InstrumentData.MaxCompactTrades / 1_000_000:N0} millones de operaciones resumidas (BTC: ~100-200 mil por día con 1 minuto).",
                compact),
            Setting("Delta estimado en velas sin compras / ventas", "Cuando la historia viene en velas y el exchange no informa el volumen comprador (Bybit, acciones), el delta se estima por la forma de la vela: comprador = volumen × (cierre − mínimo) / (máximo − mínimo). Apagado: mitad y mitad (delta cero). Se aplica a la historia que cargues desde ahora.",
                Switch(s.EstimateDeltaFromShape, v => { s.EstimateDeltaFromShape = v; TradingHub.Data.KlineHistory.EstimateDeltaFromShape = v; })),
            Setting("Aceleración por GPU (CUDA / OpenCL)", "Los perfiles de volumen sobre millones de operaciones (perfil de rango fijo, composites) se agrupan en la placa de video si hay una compatible (NVIDIA con CUDA, o cualquiera con OpenCL); si no, en todos los núcleos de la CPU. El resultado es idéntico. " + GpuText(),
                Switch(s.GpuMode != "off", v => { s.GpuMode = v ? "auto" : "off"; TradingHub.Compute.GpuCompute.Mode = s.GpuMode; })),
            Setting("Libro de órdenes guardado (mapa de calor de liquidez)", "Mientras un gráfico está abierto se guarda una foto del libro periódicamente. Alimenta el mapa de calor de liquidez (menú del gráfico) y el indicador «Delta del libro de órdenes».",
                Switch(s.RecordLiquidity, v => { s.RecordLiquidity = v; TradingHub.Data.LiquidityHistory.Enabled = v; })),
            Setting("Ventana reciente de alta resolución del libro", "Cuánto tiempo reciente del libro de órdenes se mantiene sin compactar a máxima resolución (cada foto intacta). Lo más antiguo se compacta automáticamente conservando los picos de liquidez.", liqHighRes),
            Setting("Horas totales del libro en memoria", "Cuántas horas hacia atrás de historial del libro de órdenes se conservan en memoria RAM y se cargan del disco al abrir un gráfico.", liqKeepHours),
            Setting("Intervalo de muestreo del libro", "Cada cuántos segundos se toma una foto en vivo del libro de órdenes (menor intervalo = mayor resolución temporal en el mapa de calor).", liqSampleSec),
            Setting("Niveles del libro por lado (Bid / Ask)", "Cuántos niveles de precio se guardan para compras y para ventas en cada foto del libro (250 por lado = 500 niveles en total).", liqLevels),
            Setting("Tramo de compactación del libro antiguo", "Intervalo de tiempo en que se agrupan las fotos del libro más antiguas que la ventana reciente de alta resolución.", liqOverviewSec),
            Setting("Presupuesto de memoria del libro por mercado", "Máximo de memoria RAM dedicada al historial del libro de órdenes por cada mercado abierto antes de descartar las muestras más viejas.", liqMaxMem),
            Setting("Footprint en la historia", "Cuánto hacia atrás la historia trae cada operación. Lo más viejo que tengas bajado en Datos se carga resumido (ver «Resumen de la historia más vieja»), con footprint y perfil en filas de ~1 punto básico; la primera vez arma un resumen por día y después abre al instante. Sin ticks bajados, lo viejo llega en velas y se ve sin footprint. Del exchange se traen solos hasta 30 días; para más, bajalos en Datos. Lo que no entra en la memoria se carga resumido.", tickHistory),
            BuildMarketDataFolder(),
            FolderRow("Carpeta de datos", $"{AppPaths.Root} · ajustes, conexiones, espacio de trabajo, cuentas, backtests y estrategias en vivo",
                AppPaths.Root, TradingHub.Common.Product.DefaultAppData, FolderKind.App),
            FolderRow("Indicadores propios (C#)", AppPaths.UserIndicators, AppPaths.UserIndicators,
                Path.Combine(TradingHub.Common.Product.Documents, "Indicadores"), FolderKind.Indicators),
            FolderRow("Estrategias (C#)", AppPaths.Strategies, AppPaths.Strategies,
                Path.Combine(TradingHub.Common.Product.Documents, "Estrategias"), FolderKind.Strategies),
            _folderState);

        var sleep = BuildSleep();
        var liveStart = BuildLiveStart();
        var hotkeys = BuildHotkeys();
        var updates = BuildUpdates();
        var alerts = BuildAlerts();

        var logo = new Image { Source = AppIcon.Bitmap, Width = 56, Height = 56 };
        var about = Ui.Card(Ui.H(16, logo, Ui.V(4,
            new TextBlock { Text = TradingHub.Common.Product.Name, Classes = { "h1" } },
            Ui.Muted($"Versión {UpdateChecker.Current} · .NET {Environment.Version} · Avalonia + SkiaSharp"),
            Ui.Faint("Plataforma personal de order flow: footprint, DOM, cinta, indicadores en C#, estrategias y backtesting."),
            Creator())));

        return new StackPanel
        {
            Spacing = 18,
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { Ui.V(4, Ui.H1("Ajustes"), Ui.Muted("Preferencias generales de Trading Hub")), general, trading, alerts, liveStart, sleep, hotkeys, data, updates, about },
        };
    }

    // ===================================================================== alertas afuera

    private Control BuildAlerts()
    {
        var s = _svc.Settings;
        var state = new TextBlock { Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap };

        var webhook = Switch(s.AlertWebhookEnabled, v => s.AlertWebhookEnabled = v);
        var url = new TextBox { Text = s.AlertWebhookUrl ?? "", Watermark = "https://…/webhook", MinWidth = 320 };
        url.LostFocus += (_, _) =>
        {
            s.AlertWebhookUrl = url.Text?.Trim();
            s.Save();
        };
        var header = new TextBox { Text = s.AlertWebhookHeader ?? "", Watermark = "Authorization: Bearer … (opcional)", MinWidth = 320 };
        header.LostFocus += (_, _) =>
        {
            s.AlertWebhookHeader = header.Text?.Trim();
            s.Save();
        };

        var telegram = Switch(s.AlertTelegramEnabled, v => s.AlertTelegramEnabled = v);
        var token = new TextBox { Text = s.AlertTelegramToken ?? "", Watermark = "123456:ABC… (token del bot, va al llavero)", PasswordChar = '•', MinWidth = 320 };
        token.LostFocus += (_, _) => s.AlertTelegramToken = string.IsNullOrWhiteSpace(token.Text) ? null : token.Text.Trim();
        var chat = new TextBox { Text = s.AlertTelegramChatId ?? "", Watermark = "chat_id (número; negativo en grupos)", MinWidth = 320 };
        chat.LostFocus += (_, _) =>
        {
            s.AlertTelegramChatId = chat.Text?.Trim();
            s.Save();
        };

        var kinds = Ui.H(14,
            new CheckBox { Content = "Precio", IsChecked = s.AlertExternalPrice }.Also(c => c.IsCheckedChanged += (_, _) => { s.AlertExternalPrice = c.IsChecked == true; s.Save(); }),
            new CheckBox { Content = "Indicadores", IsChecked = s.AlertExternalIndicators }.Also(c => c.IsCheckedChanged += (_, _) => { s.AlertExternalIndicators = c.IsChecked == true; s.Save(); }),
            new CheckBox { Content = "Estrategias", IsChecked = s.AlertExternalStrategies }.Also(c => c.IsCheckedChanged += (_, _) => { s.AlertExternalStrategies = c.IsChecked == true; s.Save(); }),
            new CheckBox { Content = "Órdenes", IsChecked = s.AlertExternalOrders }.Also(c => c.IsCheckedChanged += (_, _) => { s.AlertExternalOrders = c.IsChecked == true; s.Save(); }));

        var test = Ui.Button("Mandar una alerta de prueba", MaterialIconKind.BellRingOutline, () => _ = TestAsync());
        async Task TestAsync()
        {
            // los campos pueden no haber perdido el foco todavía
            s.AlertWebhookUrl = url.Text?.Trim();
            s.AlertWebhookHeader = header.Text?.Trim();
            s.AlertTelegramChatId = chat.Text?.Trim();
            s.AlertTelegramToken = string.IsNullOrWhiteSpace(token.Text) ? null : token.Text.Trim();
            s.Save();
            state.Text = "Mandando…";
            var err = await _svc.Alerts.TestExternalAsync();
            state.Text = err == null ? "Llegó bien." : err;
            _svc.Alerts.Raise(AlertKind.System, "", "Prueba", "Alerta de prueba (también se ve acá, en la app)");
        }

        var log = Ui.Button("Ver el registro de alertas", MaterialIconKind.History, () => ShowAlertLog());

        return Section("Alertas", MaterialIconKind.BellOutline,
            Setting("Webhook (HTTP POST con JSON)", "Cada alerta (precio, indicadores, estrategias, órdenes) se manda como POST a esta URL con JSON: app, time, kind, instrument, source, message, text. Sirve para n8n, Discord / Slack (con un puente), bots propios…", Ui.V(6, webhook, url, header)),
            Setting("Telegram", "Un bot de Telegram (creado con @BotFather) manda cada alerta a este chat. El token se guarda en el llavero, no en los archivos.", Ui.V(6, telegram, token, chat)),
            Setting("Qué se manda afuera", "En la app se muestran todas; afuera, solo las marcadas.", kinds),
            Setting("Probar", "Manda una alerta de prueba por las salidas activadas y muestra el resultado.", Ui.V(6, Ui.H(8, test, log), state)));
    }

    private void ShowAlertLog()
    {
        var list = new StackPanel { Spacing = 4, Margin = new Thickness(14) };
        foreach (var ev in _svc.Alerts.RecentSnapshot().AsEnumerable().Reverse().Take(200))
            list.Children.Add(new TextBlock
            {
                Text = $"{ev.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  [{AlertCenter.KindName(ev.Kind)}]  {(ev.Instrument.Length > 0 ? ev.Instrument + " · " : "")}{ev.Source}: {ev.Message}",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            });
        if (list.Children.Count == 0) list.Children.Add(Ui.Muted("Todavía no hubo alertas."));
        var w = new Window
        {
            Title = "Registro de alertas",
            Width = 720,
            Height = 520,
            Background = Ui.Bg0,
            Content = new ScrollViewer { Content = list },
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (TopLevel.GetTopLevel(this) is Window owner) w.Show(owner);
        else w.Show();
    }

    // ===================================================================== estrategias en vivo al abrir

    private Control BuildLiveStart()
    {
        var s = _svc.Settings;
        var auto = Switch(s.AutoResumeLive, v => s.AutoResumeLive = v);
        var real = Switch(s.AutoResumeLiveReal, v => s.AutoResumeLiveReal = v);
        real.IsEnabled = s.AutoResumeLive;
        auto.IsCheckedChanged += (_, _) => real.IsEnabled = auto.IsChecked == true;
        var smart = Switch(s.SmartContracts, v => s.SmartContracts = v);
        var menuBar = Switch(s.KeepInMenuBar, v =>
        {
            s.KeepInMenuBar = v;
            Services.MenuBar.Current?.Refresh();
        });
        var stay = Os.IsWindows
            ? Setting("Seguir en la bandeja del sistema al cerrar la ventana", "Cerrar la ventana no cierra Trading Hub: queda abajo a la derecha, en la bandeja del sistema (junto al reloj; si no lo ves, tocá la flechita ^), con las estrategias en vivo trabajando. Tocando su ícono se abre un panel con las estrategias y las posiciones en tiempo real; con clic derecho, un menú. Para cerrarla del todo: Alt+F4 o «Salir de Trading Hub» en ese panel.", menuBar)
            : Setting("Seguir en la barra de menú al cerrar la ventana", "Cerrar la ventana no cierra Trading Hub: queda arriba a la derecha, en la barra de menú, con las estrategias en vivo trabajando. Tocando su ícono se abre un panel con las estrategias y las posiciones en tiempo real. Para cerrarla del todo: ⌘Q o «Salir de Trading Hub» en ese panel.", menuBar);
        return Section("Estrategias en vivo", MaterialIconKind.PlayCircleOutline,
            stay,
            Setting("Reanudarlas solas al abrir Trading Hub", $"Las que estaban corriendo cuando se cerró Trading Hub (o se apagó la {Os.Device}) vuelven a arrancar solas unos segundos después de abrir, con sus mismos parámetros, tamaño y límites; las pausadas vuelven pausadas. Apagado: esperan que las reanudes desde En vivo.", auto),
            Setting("También las de cuentas reales", "Apagado (recomendado): las que operan dinero real esperan que las reanudes vos. Encendido: arrancan solas como las demás.", real),
            Setting("Elegir el contrato solo (minis o micros)", "Si el tamaño de una estrategia de futuros pide una fracción del mini (por ejemplo 1 NQ × 0,5), las órdenes van al micro con la misma exposición (5 MNQ), mirando el mismo gráfico. Con minis enteros usa el mini. Con una posición abierta sigue en el mismo contrato y cambia cuando queda plana.", smart));
    }

    // ===================================================================== modo sin dormir

    private readonly TextBlock _sleepState = new() { Classes = { "faint", "small" }, TextWrapping = TextWrapping.Wrap };

    /// <summary>Quién lo hizo, con enlace a su perfil.</summary>
    private static Control Creator()
    {
        var handle = new TextBlock
        {
            Text = "@ralphtradesz",
            Foreground = Ui.Accent,
            FontWeight = FontWeight.SemiBold,
            TextDecorations = TextDecorations.Underline,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        handle.PointerPressed += (_, _) => Shell.OpenUrl("https://x.com/ralphtradesz");
        ToolTip.SetTip(handle, "x.com/ralphtradesz");
        return Ui.H(6, new TextBlock { Text = "Creado por", Classes = { "faint", "small" }, VerticalAlignment = VerticalAlignment.Center }, handle);
    }

    private Control BuildSleep()
    {
        var s = _svc.Settings;
        var awake = Switch(s.KeepAwake, v => s.KeepAwake = v);
        if (!SleepGuard.SupportsLidClosed)
        {
            // Windows: la tapa cerrada la maneja la configuración de energía (Trading Hub no la puede evitar): se explica cómo
            var powerOptions = Ui.Button("Opciones de energía", MaterialIconKind.Power, Shell.OpenWindowsPowerOptions);
            RefreshSleep();
            return Section("Modo sin dormir", MaterialIconKind.SleepOff,
                Setting("Mantener la PC despierta", "Mientras haya estrategias en vivo o agentes de Claude trabajando, la PC no se suspende por inactividad (la pantalla sí se puede apagar). Sin contraseña.", awake),
                Setting("Con la tapa cerrada", "Al cerrar la tapa de una notebook, Windows hace lo que diga su configuración de energía (casi siempre, suspenderse) y Trading Hub no lo puede evitar. Para que siga funcionando así: Opciones de energía → «Elegir el comportamiento del cierre de la tapa» → «No hacer nada», mejor solo con el cargador conectado. Con la tapa cerrada la notebook no ventila igual: no la guardes en un bolso así.", powerOptions),
                _sleepState);
        }

        var power = Switch(s.LidClosedOnlyOnPower, v => s.LidClosedOnlyOnPower = v);
        var lid = Switch(s.KeepAwakeLidClosed, v =>
        {
            s.KeepAwakeLidClosed = v;
            _status(v ? "Tapa cerrada: cuando haya algo corriendo, macOS te pide la contraseña una vez (se deshace solo al cerrar Trading Hub)" : "Tapa cerrada desactivado: al cerrarla, la Mac se duerme como siempre");
        });
        power.IsEnabled = s.KeepAwakeLidClosed;
        lid.IsCheckedChanged += (_, _) => power.IsEnabled = lid.IsChecked == true;
        RefreshSleep();
        return Section("Modo sin dormir", MaterialIconKind.SleepOff,
            Setting("Mantener la Mac despierta", "Mientras haya estrategias en vivo o agentes de Claude trabajando, la Mac no se duerme por inactividad (la pantalla sí se puede apagar). Sin contraseña.", awake),
            Setting("Seguir con la tapa cerrada", "Al cerrar la tapa macOS duerme todo. Con esto activado, cuando haya algo corriendo Trading Hub te pide la contraseña de administrador una vez y la Mac sigue funcionando con la tapa cerrada mientras Trading Hub esté abierto. Se deshace solo al cerrar Trading Hub (aunque se cierre de golpe). Con la tapa cerrada la Mac no ventila igual: no la guardes en un bolso así.", lid),
            Setting("Solo con el cargador conectado", "Con la batería, la Mac se duerme al cerrar la tapa aunque esté activado (recomendado).", power),
            _sleepState);
    }

    private void RefreshSleep()
    {
        var g = _svc.Sleep;
        string reason = _svc.AwakeReason() ?? "no hay nada corriendo";
        _sleepState.Text = (g.Awake ? $"Ahora: despierta ({g.Reason})." : $"Ahora: puede dormir ({reason}).") +
                           (!SleepGuard.SupportsLidClosed ? "" : g.LidHelperRunning ? " Tapa cerrada: activo." : _svc.Settings.KeepAwakeLidClosed ? " Tapa cerrada: se activa cuando haya algo corriendo." : "") +
                           (g.LidError != null ? " " + g.LidError : "");
    }

    // ===================================================================== proxy de red

    private Control BuildProxy()
    {
        var s = _svc.Settings;
        var mode = new ComboBox { MinWidth = 220 };
        foreach (var (value, label) in new[]
                 {
                     (NetworkProxy.System, "El del sistema (Windows)"),
                     (NetworkProxy.Manual, "Uno propio para Trading Hub"),
                     (NetworkProxy.None, "Sin proxy (conexión directa)"),
                 })
            mode.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == s.ProxyMode) ?? mode.Items[0];
        var address = new TextBox { Text = s.ProxyAddress, Watermark = "127.0.0.1:7890 o socks5://127.0.0.1:7891", MinWidth = 260 };
        var state = new TextBlock { Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap };
        var restart = Ui.Button("Reiniciar ahora", MaterialIconKind.Restart, Localization.Lang.Restart);
        restart.IsVisible = false;
        string Mode() => mode.SelectedItem is ComboBoxItem { Tag: string m } ? m : NetworkProxy.System;
        void Sync() => address.IsVisible = Mode() == NetworkProxy.Manual;
        Sync();
        void Save()
        {
            s.ProxyMode = Mode();
            s.ProxyAddress = (address.Text ?? "").Trim();
            s.Save();
            restart.IsVisible = true;
            state.Text = "Guardado: se aplica al reiniciar Trading Hub.";
        }

        mode.SelectionChanged += (_, _) =>
        {
            Sync();
            Save();
        };
        address.LostFocus += (_, _) => Save();
        Button? test = null;
        test = Ui.Button("Probar", MaterialIconKind.LanConnect, () => _ = Test());
        async Task Test()
        {
            state.Text = "Probando…";
            test!.IsEnabled = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                state.Text = await NetworkProxy.TestAsync(Mode(), address.Text, cts.Token);
            }
            catch (Exception ex)
            {
                state.Text = NetworkProxy.Explain(ex);
            }
            finally
            {
                test.IsEnabled = true;
            }
        }

        return Setting("Proxy de red",
            "Por dónde se conecta Trading Hub a los exchanges (datos, descargas, órdenes). Si el navegador llega a Bybit o Binance pero Trading Hub no, elegí «Uno propio» y poné el puerto HTTP o SOCKS de tu programa de proxy (Clash suele usar 127.0.0.1:7890).",
            Ui.V(6, Ui.H(8, mode, test), address, Ui.H(8, state, restart)));
    }

    // ===================================================================== carpetas de la app, indicadores y estrategias

    private enum FolderKind
    {
        App,
        Indicators,
        Strategies,
    }

    private readonly TextBlock _folderState = new() { Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private Control FolderRow(string title, string description, string current, string defaultPath, FolderKind kind)
    {
        var buttons = Ui.H(8,
            Ui.Button("Cambiar…", MaterialIconKind.FolderMoveOutline, () => _ = ChangeFolder(kind, current, null)),
            Ui.Button("Abrir", MaterialIconKind.FolderOpenOutline, () => Shell.OpenFolder(current)));
        if (!AppLocation.Same(current, defaultPath))
            buttons.Children.Add(Ui.Button("Volver a la predeterminada", MaterialIconKind.Restore, () => _ = ChangeFolder(kind, current, defaultPath), "ghost"));
        if (kind == FolderKind.App && AppLocation.MoveError is { } err)
        {
            _folderState.Text = $"No se pudo mover la carpeta de datos ({err}); sigue completa en {AppPaths.Root}.";
            _folderState.IsVisible = true;
        }

        return Setting(title, description, buttons);
    }

    private async Task ChangeFolder(FolderKind kind, string current, string? target)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (target == null)
        {
            var picked = await owner.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = kind switch
                {
                    FolderKind.App => "Elegí dónde guardar los datos de Trading Hub",
                    FolderKind.Indicators => "Elegí dónde guardar tus indicadores",
                    _ => "Elegí dónde guardar tus estrategias",
                },
                AllowMultiple = false,
            });
            target = picked.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]) : null;
            if (string.IsNullOrWhiteSpace(target)) return;
            // la carpeta de la app va en su propia subcarpeta (D:\ → D:\Trading Hub)
            if (kind == FolderKind.App && !Path.GetFileName(target.TrimEnd('\\', '/')).Equals(TradingHub.Common.Product.Name, StringComparison.OrdinalIgnoreCase))
                target = TradingHub.Common.Product.Folder(target);
        }

        if (AppLocation.Problem(current, target) is { } problem)
        {
            _folderState.Text = problem;
            _folderState.IsVisible = true;
            return;
        }

        string what = kind switch
        {
            FolderKind.App => "Se mueven los ajustes, las conexiones, el espacio de trabajo, las cuentas, los backtests y las estrategias en vivo. Los datos de mercado se quedan donde están (se mueven aparte, arriba). Trading Hub se reinicia y hace la mudanza al abrir; si algo falla, todo queda en la carpeta de siempre.",
            FolderKind.Indicators => "Se mueven tus indicadores (.cs). Trading Hub se reinicia para usarlos desde ahí.",
            _ => "Se mueven tus estrategias (.cs) y sus reportes. Trading Hub se reinicia para usarlas desde ahí.",
        };
        bool ok = await ConfirmDialog.ShowAsync(owner, "Cambiar carpeta", $"{Localization.Lang.T(what)}\n\nNueva carpeta:\n{target}", "Mover y reiniciar");
        if (!ok) return;
        try
        {
            switch (kind)
            {
                case FolderKind.App:
                    AppLocation.RequestRootMove(target);
                    break;
                case FolderKind.Indicators:
                    AppLocation.MoveScripts(indicators: true, target);
                    break;
                default:
                    AppLocation.MoveScripts(indicators: false, target);
                    break;
            }

            _status("Carpeta cambiada: Trading Hub se reinicia");
            await Task.Delay(500);
            Localization.Lang.Restart();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            _folderState.Text = $"No se pudo mover: {ex.Message}. Todo sigue en la carpeta de siempre.";
            _folderState.IsVisible = true;
        }
    }

    // ===================================================================== carpeta de los datos de mercado

    private readonly TextBlock _dataFolderState = new() { Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar _dataFolderProgress = new() { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false };
    private bool _movingData;

    private static string GpuText()
    {
        if (TradingHub.Compute.GpuCompute.Mode == "off") return "Apagada.";
        return TradingHub.Compute.GpuCompute.IsAvailable
            ? $"Placa detectada: {TradingHub.Compute.GpuCompute.DeviceName} · usada {TradingHub.Compute.GpuCompute.GpuRuns} veces en esta sesión."
            : "Estado: " + TradingHub.Compute.GpuCompute.Status;
    }

    private Control BuildMarketDataFolder()
    {
        var change = Ui.Button("Cambiar…", MaterialIconKind.FolderMoveOutline, () => _ = ChangeDataFolder(null));
        var open = Ui.Button("Abrir", MaterialIconKind.FolderOpenOutline, () => Shell.OpenFolder(DataLocation.Root));
        var reset = Ui.Button("Volver a la predeterminada", MaterialIconKind.Restore, () => _ = ChangeDataFolder(AppPaths.Root), "ghost");
        reset.IsVisible = DataLocation.Custom != null;
        if (_svc.DataMoveError is { } err)
        {
            _dataFolderState.Text = $"La mudanza anterior no se pudo terminar ({err}). Los datos siguen completos en la carpeta vieja; se reintenta al volver a abrir.";
            _dataFolderState.IsVisible = true;
        }

        return Ui.V(6,
            Setting("Carpeta de los datos de mercado", $"{DataLocation.Root} · ticks grabados y bajados, y velas en caché (lo que más ocupa). Podés llevarla a otro disco.",
                Ui.H(8, change, open)),
            Ui.H(8, reset),
            _dataFolderProgress,
            _dataFolderState);
    }

    private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    private async Task ChangeDataFolder(string? target)
    {
        if (_movingData || TopLevel.GetTopLevel(this) is not { } top) return;
        if (target == null)
        {
            var picked = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = "Elegí dónde guardar los datos de mercado",
                AllowMultiple = false,
            });
            target = picked.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]) : null;
            if (string.IsNullOrWhiteSpace(target)) return;
        }

        void Show(string text)
        {
            _dataFolderState.Text = text;
            _dataFolderState.IsVisible = true;
        }

        if (DataLocation.Problem(target) is { } problem)
        {
            Show(problem);
            return;
        }

        long size = await Task.Run(DataLocation.CurrentSize);
        long free = DataLocation.FreeSpace(target);
        if (free < size + (256L << 20))
        {
            Show($"No hay lugar en ese disco: los datos ocupan {Size(size)} y quedan {Size(free)} libres.");
            return;
        }

        if (top is not Window owner) return;
        bool ok = await ConfirmDialog.ShowAsync(owner, "Mover los datos de mercado",
            $"Se copian {Size(size)} a:\n{target}\n\nTrading Hub sigue funcionando mientras copia. Al terminar se reinicia, completa lo que se grabó mientras tanto y recién ahí borra la carpeta vieja.",
            "Mover y reiniciar");
        if (!ok) return;

        _movingData = true;
        _dataFolderProgress.Value = 0;
        _dataFolderProgress.IsVisible = true;
        Show("Copiando…");
        try
        {
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                _dataFolderProgress.Value = p.Total > 0 ? (double)p.Done / p.Total : 1;
                _dataFolderState.Text = $"Copiando… {Size(p.Done)} de {Size(p.Total)}";
            });
            await DataLocation.MoveAsync(target, progress, CancellationToken.None);
            Show("Listo: reiniciando para terminar la mudanza…");
            _status("Datos de mercado copiados: Trading Hub se reinicia para terminar");
            await Task.Delay(800);
            Localization.Lang.Restart();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            Show($"No se pudo copiar: {ex.Message}. Los datos siguen en la carpeta de siempre.");
        }
        finally
        {
            _movingData = false;
            _dataFolderProgress.IsVisible = false;
        }
    }

    // ===================================================================== actualizaciones

    private readonly TextBlock _updateState = new() { Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap };
    private Button? _updateInstall, _updateCheck;

    private Control BuildUpdates()
    {
        var s = _svc.Settings;
        var auto = Switch(s.CheckUpdates, v => s.CheckUpdates = v);
        _updateCheck = Ui.Button("Buscar ahora", MaterialIconKind.Refresh, () => _ = CheckUpdatesNow());
        _updateInstall = Ui.Button("Bajar e instalar", MaterialIconKind.Download, () => _ = InstallUpdate(), "primary");
        _updateInstall.IsVisible = false;
        var page = Ui.Button("Versiones en GitHub", MaterialIconKind.OpenInNew, () => Shell.OpenUrl(UpdateChecker.ReleasesUrl), "ghost");
        UpdateUi.Checked += r => ShowUpdate(r);
        if (UpdateUi.Last is { } last) ShowUpdate(last);
        else _updateState.Text = s.LastUpdateCheck is { } t
            ? $"Tenés la versión {UpdateChecker.Current}. Última búsqueda: {t.ToLocalTime():yyyy-MM-dd HH:mm}."
            : $"Tenés la versión {UpdateChecker.Current}.";

        return Section("Actualizaciones", MaterialIconKind.Update,
            Setting("Buscar versiones nuevas al abrir", $"Mira en GitHub ({UpdateChecker.Repo}) si hay un instalador nuevo y avisa también cuando el proyecto original ({UpdateChecker.Upstream}) publica una versión. Nunca instala sin preguntarte.", auto),
            Setting("Versión", "Tus datos, conexiones y estrategias quedan como están al actualizar.", Ui.H(8, _updateCheck, _updateInstall, page)),
            _updateState);
    }

    private async Task CheckUpdatesNow()
    {
        if (_updateCheck != null) _updateCheck.IsEnabled = false;
        _updateState.Text = "Buscando…";
        try
        {
            var r = await UpdateUi.CheckAsync(_svc.Settings);
            if (r != null) ShowUpdate(r);
        }
        finally
        {
            if (_updateCheck != null) _updateCheck.IsEnabled = true;
        }
    }

    private void ShowUpdate(UpdateChecker.Result r)
    {
        var lines = new List<string>();
        if (r.Update is { } u)
        {
            lines.Add($"Versión nueva: {u.Version} (tenés la {UpdateChecker.Current}).");
            if (!string.IsNullOrWhiteSpace(u.Notes)) lines.Add(u.Notes.Trim().Split('\n').FirstOrDefault()?.Trim() ?? "");
        }
        else if (r.Error != null) lines.Add($"Tenés la versión {UpdateChecker.Current}. {r.Error}");
        else lines.Add($"Tenés la última versión ({UpdateChecker.Current}).");

        if (r.UpstreamNewer is { } up)
            lines.Add($"El proyecto original ya publicó la {up.Version}: tu repositorio la junta y arma el instalador solo (cada 6 h), o al momento desde Actions → «Sincronizar con el original».");
        _updateState.Text = string.Join("\n", lines.Where(l => l.Length > 0));
        if (_updateInstall != null) _updateInstall.IsVisible = r.Update != null;
    }

    private async Task InstallUpdate()
    {
        if (UpdateUi.Last?.Update is not { } u || _updateInstall == null) return;
        _updateInstall.IsEnabled = false;
        try
        {
            if (!OperatingSystem.IsWindows() || u.InstallerUrl == null)
            {
                Shell.OpenUrl(u.PageUrl);
                return;
            }

            await UpdateUi.InstallAsync(u, t =>
            {
                _updateState.Text = t;
                _status(t);
            });
        }
        finally
        {
            _updateInstall.IsEnabled = true;
        }
    }

    // ===================================================================== atajos de teclado

    private readonly Dictionary<string, Button> _hotkeyButtons = new();

    private Control BuildHotkeys()
    {
        var s = _svc.Settings;
        var list = new StackPanel { Spacing = 6 };
        foreach (var group in Hotkeys.All.GroupBy(h => h.Group))
        {
            list.Children.Add(new TextBlock { Text = group.Key.ToUpperInvariant(), Classes = { "h3" }, Margin = new Thickness(0, list.Children.Count > 0 ? 12 : 0, 0, 2) });
            foreach (var h in group)
            {
                var def = h;
                var key = new Button { MinWidth = 150, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(10, 4) };
                ToolTip.SetTip(key, Os.IsWindows ? "Hacé clic y presioná la combinación. Esc cancela · Retroceso lo deja sin asignar." : "Hacé clic y presioná la combinación. Esc cancela · ⌫ lo deja sin asignar.");
                _hotkeyButtons[def.Id] = key;
                bool capturing = false;
                key.Click += (_, _) =>
                {
                    capturing = true;
                    key.Content = "Presioná una tecla…";
                    key.Classes.Add("primary");
                    key.Focus();
                };
                key.LostFocus += (_, _) =>
                {
                    if (!capturing) return;
                    capturing = false;
                    key.Classes.Remove("primary");
                    RefreshHotkey(def.Id);
                };
                key.AddHandler(KeyDownEvent, (_, e) =>
                {
                    if (!capturing) return;
                    e.Handled = true;
                    if (e.Key == Avalonia.Input.Key.Escape)
                    {
                        capturing = false;
                        key.Classes.Remove("primary");
                        RefreshHotkey(def.Id);
                        return;
                    }

                    if (e.Key is Avalonia.Input.Key.Back or Avalonia.Input.Key.Delete)
                    {
                        s.Hotkeys[def.Id] = "";
                    }
                    else
                    {
                        var gesture = Hotkeys.FromKey(e.Key, e.KeyModifiers);
                        if (gesture == null) return; // solo un modificador: sigue esperando
                        // si otra acción ya usaba ese atajo, se le saca
                        foreach (var other in Hotkeys.All.Where(o => o.Id != def.Id && Hotkeys.GestureOf(s, o.Id) == gesture))
                        {
                            s.Hotkeys[other.Id] = "";
                            RefreshHotkey(other.Id);
                            _status($"{Hotkeys.Pretty(gesture)} estaba en «{other.Name}»: se pasó a «{def.Name}»");
                        }

                        s.Hotkeys[def.Id] = gesture;
                    }

                    capturing = false;
                    key.Classes.Remove("primary");
                    s.Save();
                    RefreshHotkey(def.Id);
                }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
                RefreshHotkey(def.Id);

                var row = new DockPanel();
                DockPanel.SetDock(key, Dock.Right);
                row.Children.Add(key);
                row.Children.Add(new TextBlock { Text = def.Name, VerticalAlignment = VerticalAlignment.Center });
                list.Children.Add(row);
            }
        }

        var reset = Ui.Button("Restablecer los de fábrica", MaterialIconKind.Restore, () =>
        {
            s.Hotkeys.Clear();
            s.Save();
            foreach (var h in Hotkeys.All) RefreshHotkey(h.Id);
            _status("Atajos restablecidos");
        });
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        var note = new TextBlock
        {
            Text = "Funcionan en Trading y en las ventanas de gráfico aparte, sobre el gráfico activo. Los de operar vienen sin asignar; en cuentas reales siguen pidiendo confirmación si está activada.",
            Classes = { "muted", "small" },
            TextWrapping = TextWrapping.Wrap,
        };
        return Ui.Card(Ui.V(16, Ui.H(10, Ui.Icon(MaterialIconKind.KeyboardOutline, 18, Ui.Accent), Ui.H2("Atajos de teclado")), note, list, reset), 20);
    }

    private void RefreshHotkey(string id)
    {
        if (_hotkeyButtons.TryGetValue(id, out var b)) b.Content = Hotkeys.Pretty(Hotkeys.GestureOf(_svc.Settings, id));
    }

    private static string Label(TimeZoneInfo z)
    {
        var off = z.BaseUtcOffset;
        return $"(UTC{(off < TimeSpan.Zero ? "-" : "+")}{off:hh\\:mm}) {z.Id.Replace('_', ' ')}";
    }

    private ToggleSwitch Switch(bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        t.IsCheckedChanged += (_, _) =>
        {
            set(t.IsChecked == true);
            _svc.Settings.Save();
        };
        return t;
    }

    private static Control Section(string title, MaterialIconKind icon, params Control[] rows)
    {
        var list = new StackPanel { Spacing = 0 };
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) list.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 14) }.Classes("divider"));
            list.Children.Add(rows[i]);
        }

        return Ui.Card(Ui.V(16, Ui.H(10, Ui.Icon(icon, 18, Ui.Accent), Ui.H2(title)), list), 20);
    }

    private static Control Setting(string title, string description, Control control)
    {
        var text = Ui.V(3, new TextBlock { Text = title, FontWeight = FontWeight.Medium }, new TextBlock { Text = description, Classes = { "muted", "small" }, TextWrapping = TextWrapping.Wrap });
        var row = new DockPanel();
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(24, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        row.Children.Add(text);
        return row;
    }
}
