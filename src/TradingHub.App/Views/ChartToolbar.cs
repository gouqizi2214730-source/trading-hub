using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Material.Icons;
using TradingHub.App.Controls;
using TradingHub.Charting;
using TradingHub.Charting.Drawings;
using TradingHub.Data;

namespace TradingHub.App.Views;

/// <summary>
/// Barra de un gráfico: instrumento, historia, período, estilo, columnas del footprint y ticks por fila.
/// La usan la ventana principal (sobre el gráfico activo) y cada ventana de gráfico separada.
/// </summary>
internal sealed class ChartToolbar : UserControl
{
    private readonly TradingView _host;
    private readonly bool _floating;
    // períodos: los favoritos en fila y un selector con todos (cada uno con su estrella)
    private readonly Border _periodsHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private Ui.Segmented<string>? _periods;
    private string _favSig = "";
    private readonly Button _periodMenu = new() { Padding = new Thickness(7, 4) };
    private readonly TextBlock _periodMenuText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Flyout _periodFlyout = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };

    // tipo de gráfico: un selector al lado de Indicadores
    private readonly ChoiceButton<ChartStyle> _styleBox;
    private readonly ComboBox _layoutBox = new() { MinWidth = 150, MaxWidth = 170 };
    private readonly ChoiceButton<int> _stepBox;
    private readonly ChoiceButton<double> _historyBox;
    private ChartTab? _chart;
    private bool _syncing;
    private readonly LinkButton _link;

    /// <summary>Todos los períodos del selector, por grupo.</summary>
    internal static readonly (string Title, string[] Codes)[] PeriodGroups =
    {
        ("Segundos", new[] { "S5", "S10", "S15", "S30" }),
        ("Minutos", new[] { "M1", "M2", "M3", "M5", "M10", "M15", "M30" }),
        ("Horas", new[] { "H1", "H2", "H4", "H6", "H12" }),
        ("Días", new[] { "Daily", "Weekly", "Monthly" }),
        ("Ticks", new[] { "Tick100", "Tick250", "Tick500", "Tick1000" }),
        ("Volumen", new[] { "Volume100", "Volume500", "Volume1000" }),
        ("Rango y otros", new[] { "Range10", "Range20", "Delta50", "Delta100", "Renko10" }),
    };

    private static string PeriodLabel(string code) => ChartPeriod.TryParse(code, out var p) ? p.DisplayName : code;

    /// <summary>Opciones especiales del botón de historia.</summary>
    internal const double AllHistory = -1, CustomHistory = -2;

    internal static readonly (double Hours, string Label)[] HistoryOptions =
    {
        (0.5, "30 min"), (1, "1 h"), (1.5, "1,5 h"), (3, "3 h"), (6, "6 h"), (12, "12 h"), (24, "1 día"), (72, "3 días"), (168, "7 días"),
        (720, "30 días"), (2160, "90 días"), (4380, "6 meses"), (8760, "1 año"), (17520, "2 años"), (43800, "5 años"),
        (AllHistory, "Todo el historial"), (CustomHistory, "Desde una fecha…"),
    };

    public ChartToolbar(TradingView host, bool floating, params Control[] rightControls)
    {
        _host = host;
        _floating = floating;
        _link = new LinkButton(host, () => _chart);
        Picker = new InstrumentPicker(host.Services);
        Picker.Picked += async (profileId, inst, newTab) =>
        {
            var c = _chart;
            if (newTab || c == null) await _host.NewTabAsync(profileId, inst.Symbol, c?.Model?.Period ?? ChartPeriod.M5, c?.Model?.Settings.Clone());
            else await _host.OpenInTabAsync(c, profileId, inst.Symbol, c.Model?.Period ?? ChartPeriod.M5, c.Model?.Settings.Clone());
        };
        _periodMenu.Content = Ui.H(6, _periodMenuText, Ui.Icon(MaterialIconKind.ChevronDown, 14, Ui.Text2));
        _periodMenu.Flyout = _periodFlyout;
        ToolTip.SetTip(_periodMenu, "Todos los períodos (segundos, minutos, horas, días, ticks, volumen, rango…). Clic derecho sobre uno: lo pone o lo saca de la barra.");
        _periodFlyout.Opening += (_, _) => _periodFlyout.Content = BuildPeriodMenu();
        RebuildFavorites();
        _styleBox = new ChoiceButton<ChartStyle>(MaterialIconKind.ChartBoxOutline, new[]
        {
            (ChartStyle.Candles, "Velas"),
            (ChartStyle.Bars, "Barras"),
            (ChartStyle.Line, "Línea"),
            (ChartStyle.HeikinAshi, "Heikin Ashi"),
            (ChartStyle.Footprint, "Footprint"),
        }, "Tipo de gráfico: velas, barras, línea, Heikin Ashi o footprint");
        _styleBox.Changed += SetStyle;
        _stepBox = new ChoiceButton<int>(MaterialIconKind.FormatLineSpacing,
            new[] { 0, 1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000 }.Select(n => (n, n == 0 ? "Auto" : $"{n} tick{(n > 1 ? "s" : "")}")),
            "Ticks por fila del footprint (Auto = se adapta al zoom)");
        _historyBox = new ChoiceButton<double>(MaterialIconKind.History,
            HistoryOptions.Select(h => (h.Hours, h.Label)),
            "Cuánta historia cargar (hasta todo el historial). Se trae sola del exchange: lo reciente con ticks (footprint) y lo más viejo en velas de 1 minuto, en segundos. Lo bajado en Datos se usa con ticks.",
            h => h == AllHistory ? "Todo" : HistoryOptions.First(x => x.Hours == h).Label);
        Content = Build(rightControls);
        Hook();
        RefreshLayoutBox();
    }

    public InstrumentPicker Picker { get; }

    /// <summary>Gráfico sobre el que actúa la barra.</summary>
    public ChartTab? Chart
    {
        get => _chart;
        set
        {
            _chart = value;
            Sync();
        }
    }

    // indicadores: el botón con cuántos hay en el gráfico (como OpenMarket) y la estrella de favoritos (como TradingView)
    private readonly TextBlock _indicatorCount = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _indicatorBadge = new() { Padding = new Thickness(6, 0), CornerRadius = new CornerRadius(8), MinWidth = 18, VerticalAlignment = VerticalAlignment.Center };
    private Button? _directOrderBtn;
    private Button? _riskLongBtn;
    private Button? _riskShortBtn;

    /// <summary>La rayita entre grupos (visible, como en TradingView; la de Ui ocupa demasiado en la fila).</summary>
    private static Control Sep() => new Border { Width = 1, Height = 22, Margin = new Thickness(2, 0), Background = Ui.Line, VerticalAlignment = VerticalAlignment.Center };

    private static Control Group(params Control[] items)
    {
        var g = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in items)
        {
            c.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(c);
        }

        return g;
    }

    private Control Build(Control[] rightControls)
    {
        ToolTip.SetTip(_layoutBox, "Cómo se arma cada vela del footprint");

        // indicadores · favoritos · alerta · replay (lo de análisis, al lado del tipo de gráfico, como en TradingView)
        _indicatorBadge.Child = _indicatorCount;
        _indicatorBadge.Background = Ui.Bg3;
        var indicatorsText = new TextBlock { Text = "Indicadores", VerticalAlignment = VerticalAlignment.Center };
        var indicators = new Button { Content = Ui.H(6, Ui.Icon(MaterialIconKind.FunctionVariant, 17), indicatorsText, _indicatorBadge) };
        // en ventanas angostas el botón queda con el ícono y el número (la barra sigue en una fila)
        SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 1700;
            indicatorsText.IsVisible = wide;
            _layoutBox.MinWidth = wide ? 150 : 120;
            _layoutBox.MaxWidth = wide ? 170 : 130;
        };
        ToolTip.SetTip(indicators, "Indicadores del gráfico y la biblioteca (el número: cuántos hay en este gráfico)");
        indicators.Click += (_, _) => _host.OpenIndicators(_chart);
        Button? favorites = null;
        favorites = Ui.IconButton(MaterialIconKind.StarOutline, "Indicadores favoritos y plantillas de gráfico (en Indicadores, clic derecho → «Agregar a favoritos»)", () => _host.ShowFavoritesMenu(_chart, favorites!));
        var alert = Ui.IconButton(MaterialIconKind.BellPlusOutline, "Crear una alerta (arranca con el último precio)", () => _host.CreatePriceAlert(_chart));
        Button? replay = null;
        replay = Ui.IconButton(MaterialIconKind.Rewind, "Replay: practicar con un día al azar o a ciegas", () => _host.ShowReplayMenu(_chart, replay!));

        // trading directo en el gráfico: clic directo (o Alt+clic) y cajas rápidas de largo/corto por riesgo
        _directOrderBtn = Ui.IconButton(MaterialIconKind.CursorDefaultClickOutline,
            "Orden directa en el gráfico: clic para colocar límite (Shift+clic: stop). También funciona en cualquier momento manteniendo Alt",
            () => _host.SetChartOrderMode(_chart, TradingHub.Charting.Rendering.ChartOrderMode.DirectOrder));
        _riskLongBtn = Ui.IconButton(MaterialIconKind.TrendingUp,
            "Largo por riesgo (以损定仓): clic en el gráfico para ubicar la entrada, ajustar SL/TP y ejecutar",
            () => _host.SetChartOrderMode(_chart, TradingHub.Charting.Rendering.ChartOrderMode.RiskLong));
        _riskLongBtn.Foreground = Ui.Up;
        _riskShortBtn = Ui.IconButton(MaterialIconKind.TrendingDown,
            "Corto por riesgo (以损定仓): clic en el gráfico para ubicar la entrada, ajustar SL/TP y ejecutar",
            () => _host.SetChartOrderMode(_chart, TradingHub.Charting.Rendering.ChartOrderMode.RiskShort));
        _riskShortBtn.Foreground = Ui.Down;

        // botones más justos que los de siempre: la barra entra en una fila (como TradingView y OpenMarket)
        foreach (var b in new Button[] { _styleBox, _stepBox, _historyBox, indicators }) b.Padding = new Thickness(8, 4);
        _layoutBox.Padding = new Thickness(8, 4, 4, 4);

        // se acomoda en dos líneas si la ventana es angosta (nunca corta botones)
        var left = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in new Control[]
                 {
                     Group(_link, Picker), Sep(),
                     Group(_periodsHost, _periodMenu, _historyBox), Sep(),
                     Group(_styleBox, _layoutBox, _stepBox), Sep(),
                     Group(indicators, favorites, alert, replay), Sep(),
                     Group(_directOrderBtn, _riskLongBtn, _riskShortBtn),
                 })
        {
            c.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(c);
        }

        // a la derecha: lo del gráfico (estrategias, columnas, ajustes, captura, pantalla completa) y después las ventanas
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        Button? strategies = null;
        strategies = Ui.IconButton(MaterialIconKind.RobotOutline, "Estrategias en el gráfico: marcan dónde entran y salen (historia y en vivo), solo visuales o ejecutando en una cuenta", () => _host.ShowStrategyMenu(_chart, strategies!));
        right.Children.Add(strategies);
        right.Children.Add(Ui.IconButton(MaterialIconKind.CogOutline, "Configuración del gráfico: colores del fondo, las velas, los ejes…", () => _host.OpenChartSettings(_chart)));
        right.Children.Add(Ui.IconButton(MaterialIconKind.CameraOutline, "Captura del gráfico (PNG en Imágenes)", () => _host.SaveChartImage(_chart)));
        right.Children.Add(Ui.IconButton(MaterialIconKind.Fullscreen, "Pantalla completa", () => _host.ToggleFullScreen(_chart)));
        foreach (var c in rightControls) right.Children.Add(c);

        var bar = new DockPanel { Margin = new Thickness(10, 6), LastChildFill = true };
        DockPanel.SetDock(right, Dock.Right);
        bar.Children.Add(right);
        bar.Children.Add(left);
        return new Border { Child = bar }.Classes("toolbar");
    }

    /// <summary>Cuántos indicadores hay en el gráfico (en el botón).</summary>
    private void UpdateIndicatorCount()
    {
        int n = _chart?.Model?.Indicators.Count ?? 0;
        _indicatorCount.Text = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _indicatorCount.Foreground = n > 0 ? Ui.Accent : Ui.Text2;
    }

    private void Hook()
    {
        _layoutBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _layoutBox.SelectedItem is not ComboBoxItem item) return;
            if (item.Tag is string s && s == "edit")
            {
                _host.OpenFootprintEditor(_chart);
                Sync();
                return;
            }

            if (_chart?.Model == null || item.Tag is not FootprintLayout layout) return;
            _chart.Model.Settings.Layout = layout.Clone();
            if (_chart.Model.Settings.Style != ChartStyle.Footprint) SetStyle(ChartStyle.Footprint);
            _chart.Model.Invalidate();
        };

        _stepBox.Changed += n =>
        {
            if (_syncing || _chart?.Model == null) return;
            if (n != _chart.Model.Settings.PriceStep) _chart.Model.SetPriceStep(n);
        };

        _historyBox.Changed += hours =>
        {
            if (_syncing || _chart?.Model == null) return;
            if (hours == CustomHistory)
            {
                ShowCustomHistory();
                return;
            }

            _ = _host.LoadHistoryAsync(_chart, hours);
        };
    }

    /// <summary>Elegir desde qué fecha cargar.</summary>
    private void ShowCustomHistory()
    {
        var chart = _chart;
        if (chart?.Model == null) return;
        var picker = new CalendarDatePicker
        {
            SelectedDate = DateTime.Today.AddMonths(-3),
            DisplayDateEnd = DateTime.Today,
            Width = 200,
        };
        var load = Ui.Button("Cargar", MaterialIconKind.Download, () => { }, "primary");
        var panel = Ui.V(10, Ui.H3("Cargar historia desde"), picker, Ui.Faint("Se trae sola del exchange (velas de 1 minuto para lo viejo)."), load);
        panel.Margin = new Thickness(14);
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        load.Click += (_, _) =>
        {
            if (picker.SelectedDate is not { } d) return;
            flyout.Hide();
            double hours = Math.Max(1, (DateTime.UtcNow - DateTime.SpecifyKind(d.Date, DateTimeKind.Utc)).TotalHours);
            _ = _host.LoadHistoryAsync(chart, hours);
        };
        flyout.ShowAt(_historyBox);
        Sync();
    }

    /// <summary>Texto corto para un rango de horas (24 → «1 día», 2000 → «83 días»).</summary>
    internal static string SpanText(double hours) =>
        hours == AllHistory ? "todo el historial"
        : HistoryOptions.FirstOrDefault(h => Math.Abs(h.Hours - hours) < 0.01).Label is { } l ? l
        : hours < 48 ? $"{hours:0.#} h" : $"{hours / 24:0} días";

    /// <summary>Los favoritos en fila (se rehace solo si cambiaron).</summary>
    private void RebuildFavorites()
    {
        var favorites = _host.Services.Settings.FavoritePeriods.Where(c => ChartPeriod.TryParse(c, out _)).ToList();
        string sig = string.Join(",", favorites);
        if (sig == _favSig && _periods != null) return;
        _favSig = sig;
        // en el orden de duración (segundos, minutos, horas, días; después ticks, volumen…)
        var ordered = PeriodGroups.SelectMany(g => g.Codes).Where(favorites.Contains).Concat(favorites.Where(c => !PeriodGroups.Any(g => g.Codes.Contains(c)))).ToList();
        _periods = new Ui.Segmented<string>(ordered.Select(c => (c, PeriodLabel(c), (string?)null)));
        _periods.SelectionChanged += code => SetPeriod(ChartPeriod.Parse(code));
        _periodsHost.Child = ordered.Count > 0 ? _periods : null;
    }

    private void ToggleFavorite(string code)
    {
        var s = _host.Services.Settings;
        if (!s.FavoritePeriods.Remove(code)) s.FavoritePeriods.Add(code);
        s.Save();
        Sync();
    }

    /// <summary>El selector de períodos: todos por grupo, con su estrella para la barra, y uno a medida.</summary>
    private Control BuildPeriodMenu()
    {
        var favorites = _host.Services.Settings.FavoritePeriods;
        var current = _chart?.Model?.Period;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("100,*"), RowSpacing = 10 };
        int row = 0;
        foreach (var (title, codes) in PeriodGroups)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = title, Classes = { "muted", "small" }, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, row);
            grid.Children.Add(label);
            var wrap = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
            foreach (var code in codes)
            {
                bool fav = favorites.Contains(code);
                bool isCurrent = current != null && ChartPeriod.TryParse(code, out var cp) && cp == current;
                var pick = new Button { Content = PeriodLabel(code), Padding = new Thickness(8, 3), MinHeight = 26, MinWidth = 46, FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center };
                if (isCurrent) pick.Classes.Add("primary");
                else if (fav)
                {
                    // los que están en la barra, con el color del acento
                    pick.Foreground = Ui.Accent;
                    pick.FontWeight = Avalonia.Media.FontWeight.SemiBold;
                }

                ToolTip.SetTip(pick, fav ? "En la barra · clic derecho para sacarlo" : "Clic derecho para ponerlo en la barra");
                var c = code;
                pick.Click += (_, _) =>
                {
                    _periodFlyout.Hide();
                    SetPeriod(ChartPeriod.Parse(c));
                };
                // clic derecho: lo pone o lo saca de la barra
                pick.AddHandler(PointerReleasedEvent, (_, e) =>
                {
                    if (e.InitialPressMouseButton != MouseButton.Right) return;
                    e.Handled = true;
                    ToggleFavorite(c);
                    _periodFlyout.Content = BuildPeriodMenu();
                }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
                wrap.Children.Add(pick);
            }

            Grid.SetRow(wrap, row);
            Grid.SetColumn(wrap, 1);
            grid.Children.Add(wrap);
            row++;
        }

        var custom = new TextBox { Watermark = "A medida: M3, H2, Tick500, Range20…", Width = 240 };
        custom.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (ChartPeriod.TryParse(custom.Text, out var p))
            {
                _periodFlyout.Hide();
                SetPeriod(p);
            }
            else _host.SetStatus("Período inválido. Ejemplos: M3, H2, Tick500, Volume100, Range20");
        };

        var body = Ui.V(12, Ui.H3("Período"), grid, new Border { Height = 1, Background = Ui.Line }, Ui.H(10, custom, Ui.Faint("Enter para usarlo")),
            new TextBlock { Text = "Clic derecho sobre un período: lo pone en la barra del gráfico (o lo saca). Los de la barra se ven en color.", Classes = { "faint", "small" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        body.Margin = new Thickness(16, 14, 16, 14);
        body.Width = 470;
        return body;
    }

    public void RefreshLayoutBox()
    {
        _syncing = true;
        _layoutBox.Items.Clear();
        foreach (var p in FootprintLayout.Presets) _layoutBox.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p });
        foreach (var p in FootprintLayout.LoadUserTemplates()) _layoutBox.Items.Add(new ComboBoxItem { Content = "★ " + p.Name, Tag = p });
        _layoutBox.Items.Add(new ComboBoxItem { Content = "Editar columnas…", Tag = "edit" });
        _syncing = false;
        Sync();
    }

    internal void SetStyle(ChartStyle s)
    {
        if (_chart?.Model == null) return;
        var m = _chart.Model;
        m.Settings.Style = s;
        if (s == ChartStyle.Footprint && m.Viewport.BarWidth < 40) m.Viewport.BarWidth = 110;
        if (s != ChartStyle.Footprint && m.Viewport.BarWidth > 30) m.Viewport.BarWidth = 8;
        m.Rebuild();
        Sync();
    }

    internal void SetPeriod(ChartPeriod p)
    {
        if (_chart?.Model == null) return;
        _chart.Model.SetPeriod(p);
        Sync();
        _host.OnPeriodChanged(_chart);
    }

    internal void RefreshLink() => _link.Refresh();

    internal void SyncOrderMode()
    {
        var mode = _chart?.View.Controller?.OrderMode ?? TradingHub.Charting.Rendering.ChartOrderMode.Off;
        _directOrderBtn?.Classes.Set("primary", mode == TradingHub.Charting.Rendering.ChartOrderMode.DirectOrder);
        _riskLongBtn?.Classes.Set("buy", mode == TradingHub.Charting.Rendering.ChartOrderMode.RiskLong);
        _riskShortBtn?.Classes.Set("sell", mode == TradingHub.Charting.Rendering.ChartOrderMode.RiskShort);
    }

    public void Sync()
    {
        var c = _chart;
        if (c?.Model == null) return;
        _syncing = true;
        var m = c.Model;
        Picker.SetCurrent(c.FeedId, m.Instrument);
        RebuildFavorites();
        var favorites = _host.Services.Settings.FavoritePeriods;
        string? favCode = favorites.FirstOrDefault(code => ChartPeriod.TryParse(code, out var fp) && fp == m.Period);
        _periods?.Select(favCode);
        // como en TradingView: el selector es solo la flechita, salvo que el período no esté en la barra (entonces lo muestra marcado)
        _periodMenuText.Text = m.Period.DisplayName;
        _periodMenuText.Foreground = Ui.Accent;
        _periodMenuText.IsVisible = favCode == null;
        _styleBox.Select(m.Settings.Style);
        _layoutBox.IsVisible = m.Settings.Style == ChartStyle.Footprint;
        _stepBox.IsVisible = m.Settings.Style == ChartStyle.Footprint;
        _layoutBox.SelectedItem = _layoutBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is FootprintLayout l && l.Name == m.Settings.Layout.Name);
        _stepBox.Select(m.Settings.PriceStep);
        double hours = c.HistoryHours != 0 ? c.HistoryHours : _host.Services.HistoryFor(c.FeedId).TotalHours;
        if (hours == AllHistory) _historyBox.Select(AllHistory);
        else
        {
            var near = HistoryOptions.Where(h => h.Hours > 0).OrderBy(h => Math.Abs(h.Hours - hours)).First();
            _historyBox.Select(near.Hours);
            // rango a medida (desde una fecha): muestra los días
            if (Math.Abs(near.Hours - hours) > hours * 0.05) _historyBox.ShowText(SpanText(hours));
        }
        _syncing = false;
        _link.Refresh();
        SyncOrderMode();
        UpdateIndicatorCount();
        _host.UpdateTitles(c);
    }

    /// <summary>Precio y variación desde el inicio de la sesión en el selector de instrumento.</summary>
    public void UpdateQuote()
    {
        var model = _chart?.Model;
        if (model == null) return;
        var data = model.Data;
        decimal change = 0;
        if (model.Series.Count > 0)
        {
            int i = model.Series.Count - 1;
            while (i > 0 && !model.Series.Session.IsNewSession(model.Series[i - 1].Time, model.Series[i].Time)) i--;
            decimal open = model.Series.TicksToPrice(model.Series[i].OpenTicks);
            if (open > 0) change = (data.LastPrice - open) / open * 100m;
        }

        Picker.SetQuote(data.LastPrice, change, data.Instrument);
        UpdateIndicatorCount();
    }
}
