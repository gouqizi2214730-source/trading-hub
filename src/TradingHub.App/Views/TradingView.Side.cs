using System.Globalization;
using TradingHub.Common.Logging;
using TradingHub.Indicators;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using TradingHub.App.Controls;
using TradingHub.App.Services;
using TradingHub.App.Windows;
using TradingHub.Charting;
using TradingHub.Charting.Dom;
using TradingHub.Charting.Drawings;
using TradingHub.Charting.Rendering;
using TradingHub.Data;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.App.Views;

/// <summary>Panel derecho (ticket, DOM y cinta) y todo lo que opera: órdenes, stop/objetivos y parciales.</summary>
public sealed partial class TradingView
{
    private readonly DomView _dom = new();
    private readonly TapeView _tape = new();
    private int _lastTradeCount;
    private DepthSnapshot? _lastDepth;

    // el panel de trading de la derecha es el mismo Chart Trader, atado al gráfico activo (así nunca queda atrás)
    private readonly Border _dockedTraderHost = new();
    private ChartTraderPanel? _dockedTrader;
    private decimal _activeQty = 1m;
    private decimal[] _qtyPresetValues = { 1m, 2m, 3m, 5m, 10m };
    private ChoiceButton<int>? _domStep;

    // secciones del panel: Chart Trader, DOM y cinta, una debajo de la otra. Se reparten el alto (con divisores para
    // cambiarlo) y cada una se desplaza adentro; cualquiera se puede sacar a una ventana aparte
    private readonly Grid _side = new() { Background = Ui.Bg1 };
    private Control? _ticketSection, _domSection, _tapeSection;
    private string _sideSig = "";
    private bool _sideVisible;
    private readonly Dictionary<string, MenuItem> _panelItems = new();
    private readonly HashSet<BracketManager> _hookedBrackets = new(ReferenceEqualityComparer.Instance);

    // ===================================================================== panel derecho

    private Control BuildRightPanel()
    {
        _ticketSection = BuildTicket();
        _domSection = BuildDomSection();
        _tapeSection = BuildTapeSection();

        _sideSplitter.DragCompleted += (_, _) =>
        {
            double w = _body.ColumnDefinitions[2].ActualWidth;
            if (w > 0)
            {
                _svc.Settings.SidePanelWidth = w;
                _svc.Settings.Save();
            }
        };
        return new Border { Child = _side, BorderBrush = Ui.Line, BorderThickness = new Thickness(1, 0, 0, 0) };
    }

    /// <summary>Encabezado de sección: título, controles propios y botón para cerrarla.</summary>
    private Control SectionHeader(string title, Action close, params Control[] extra)
    {
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in extra) right.Children.Add(c);
        right.Children.Add(Ui.IconButton(MaterialIconKind.Close, "Ocultar (se vuelve a mostrar desde el botón de paneles de la barra)", close, 15));
        var header = new DockPanel { Margin = new Thickness(14, 8, 8, 6) };
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        var t = Ui.H3(title);
        t.VerticalAlignment = VerticalAlignment.Center;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(t);
        return header;
    }

    private Control BuildDomSection()
    {
        var ds = _svc.Settings.Dom;
        // paso de las filas: automático (como el tick automático de Trading Hub) o a mano
        _domStep = new ChoiceButton<int>(MaterialIconKind.FormatLineSpacing,
            new[] { (0, "Automático") }.Concat(new[] { 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000 }.Select(n => (n, $"{n} tick{(n > 1 ? "s" : "")}"))),
            "Agrupar precios del DOM (automático: el DOM abarca ± el rango elegido en Configurar DOM)", n => n == 0 ? "Auto" : $"×{n}");
        _domStep.MinHeight = 26;
        _domStep.Padding = new Thickness(8, 2);
        _domStep.Select(ds.AutoStep ? 0 : Math.Max(1, ds.ManualStep));
        _domStep.Changed += n =>
        {
            var st = _svc.Settings.Dom;
            st.AutoStep = n == 0;
            if (n > 0) st.ManualStep = n;
            _svc.Settings.Save();
            if (_dom.Dom != null && n > 0) _dom.Dom.Step = n;
            _dom.Recenter();
        };

        // unidad: cantidad o USD
        var unit = new ChoiceButton<DomUnit>(MaterialIconKind.CurrencyUsd,
            new[] { (DomUnit.Quantity, "Cantidad (monedas / contratos)"), (DomUnit.Usd, "USD (cantidad × precio)") },
            "Unidad del libro y de lo operado", u => u == DomUnit.Usd ? "USD" : "Cant.");
        unit.MinHeight = 26;
        unit.Padding = new Thickness(8, 2);
        unit.Select(ds.Unit);
        unit.Changed += u =>
        {
            _svc.Settings.Dom.Unit = u;
            _svc.Settings.Save();
            if (_tape.Tape != null) _tape.Tape.Unit = u;
            _dom.InvalidateVisual();
            _tape.InvalidateVisual();
        };

        // ventana de los cambios del libro y de lo operado reciente
        var window = new ChoiceButton<int>(MaterialIconKind.TimerOutline,
            new[] { (15, "15 segundos"), (60, "1 minuto"), (300, "5 minutos"), (900, "15 minutos") },
            "Ventana de «Cambios» (+ agregado / − retirado) y de «Operado»", w => w < 60 ? $"{w}s" : $"{w / 60}m");
        window.MinHeight = 26;
        window.Padding = new Thickness(8, 2);
        window.Select(ds.ChangeWindowSeconds);
        window.Changed += w =>
        {
            _svc.Settings.Dom.ChangeWindowSeconds = w;
            _svc.Settings.Save();
            _dom.InvalidateVisual();
        };

        var help = new Button { Content = Ui.Icon(MaterialIconKind.HelpCircleOutline, 15) }.Classes("icon");
        ToolTip.SetTip(help, "Cómo leer el DOM");
        help.Flyout = new Flyout
        {
            Content = Ui.V(6,
                Ui.H3("Leer el DOM"),
                Ui.Text("Cantidad: lo que espera en cada precio (ask arriba, bid abajo); las marcas 0,5 / 1 / 2,5 / 5 % son la distancia al precio."),
                Ui.Text("Total: lo acumulado desde el mejor precio hasta esa fila."),
                Ui.Text("Cambios: cuánto se agregó (+) o se retiró (−) del libro en la ventana elegida."),
                Ui.Text("Operado: lo que se operó a mercado en esa fila en la ventana; Volumen: en la sesión."),
                Ui.Text("Arriba: spread y la liquidez de cada lado a 0,5 / 2 / 10 %. Mouse sobre una fila: lo que hay hasta ahí contra el otro lado (Mirror)."),
                Ui.Text("Rueda: desplazar · doble clic o el botón de centrar: volver al precio."),
                Ui.Faint("El DOM no opera: las órdenes van desde el Chart Trader o el gráfico.")).Also(v => v.Margin = new Thickness(12)),
        };

        var header = SectionHeader("DOM", () => SetPanel("dom", false),
            _domStep,
            unit,
            window,
            Ui.IconButton(MaterialIconKind.ImageFilterCenterFocus, "Centrar en el precio", () => _dom.Recenter(), 15),
            Ui.IconButton(MaterialIconKind.Tune, "Configurar DOM (columnas, tamaños, colores)", () => OpenDomSettings(), 15),
            BuildDetachButton("dom"),
            help);
        _dom.MinHeight = 80;
        var box = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        box.Children.Add(header);
        box.Children.Add(_dom);
        return new Border { Child = box, BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    private Control BuildTapeSection()
    {
        // tamaño mínimo en USD, como el filtro de trdr
        var min = new ChoiceButton<int>(MaterialIconKind.FilterOutline,
            new[] { (0, "Todas"), (10_000, "≥ $10K"), (50_000, "≥ $50K"), (100_000, "≥ $100K"), (500_000, "≥ $500K"), (1_000_000, "≥ $1M") },
            "Mostrar solo operaciones de al menos este tamaño (USD)", v => v == 0 ? TradingHub.Rendering.UiText.Tr("Todas") : v >= 1_000_000 ? $"≥{v / 1_000_000}M" : $"≥{v / 1000}K");
        min.MinHeight = 26;
        min.Padding = new Thickness(8, 2);
        min.Select((int)_svc.Settings.TapeMinUsd);
        min.Changed += v =>
        {
            _svc.Settings.TapeMinUsd = v;
            _svc.Settings.Save();
            if (_tape.Tape != null) _tape.Tape.MinUsd = v;
            _tape.InvalidateVisual();
        };
        var header = SectionHeader("Cinta de operaciones", () => SetPanel("tape", false), min, BuildDetachButton("tape"));
        _tape.MinHeight = 50;
        var box = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        box.Children.Add(header);
        box.Children.Add(_tape);
        return new Border { Child = box, BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    /// <summary>Botón de la barra para mostrar u ocultar el panel derecho y sus secciones.</summary>
    private Control BuildPanelsButton()
    {
        var menu = new MenuFlyout();
        MenuItem Toggle(string key, string text)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => SetPanel(key, !PanelOn(key));
            _panelItems[key] = mi;
            menu.Items.Add(mi);
            return mi;
        }

        Toggle("side", "Panel derecho");
        menu.Items.Add(new Separator());
        Toggle("ticket", "Chart Trader");
        Toggle("dom", "DOM");
        Toggle("tape", "Cinta de operaciones");
        menu.Items.Add(new Separator());
        var cfg = new MenuItem { Header = "Configurar DOM…", Icon = Ui.Icon(MaterialIconKind.Tune, 15) };
        cfg.Click += (_, _) => OpenDomSettings();
        menu.Items.Add(cfg);

        var b = new Button { Content = Ui.Icon(MaterialIconKind.PageLayoutSidebarRight, 18), Flyout = menu }.Classes("icon");
        ToolTip.SetTip(b, "Paneles: ticket, DOM y cinta");
        return b;
    }

    internal void TogglePanel(string key) => SetPanel(key, !PanelOn(key));

    internal Window? ShowDomSettings() => OpenDomSettings();

    private bool PanelOn(string key)
    {
        var s = _svc.Settings;
        return key switch
        {
            "side" => s.ShowSidePanel,
            "ticket" => s.ShowTicket,
            "dom" => s.ShowDom,
            "tape" => s.ShowTape,
            _ => false,
        };
    }

    /// <summary>Muestra u oculta una sección (o el panel entero) y lo recuerda.</summary>
    internal void SetPanel(string key, bool on)
    {
        var s = _svc.Settings;
        switch (key)
        {
            case "side": s.ShowSidePanel = on; break;
            case "ticket": s.ShowTicket = on; break;
            case "dom": s.ShowDom = on; break;
            case "tape": s.ShowTape = on; break;
        }

        // mostrar una sección también muestra el panel
        if (on && key != "side") s.ShowSidePanel = true;
        s.Save();
        ApplyPanelVisibility();
    }

    private void ApplyPanelVisibility()
    {
        var s = _svc.Settings;
        if (_ticketSection == null || _domSection == null || _tapeSection == null) return;
        // la ocultaron desde su ventana: la ventana se cierra (y vuelve a pasar por acá)
        foreach (var key in _panelWindows.Keys.ToList())
            if (!PanelOn(key))
            {
                DockSection(key);
                return;
            }

        var parts = new List<(string Key, Control Section)>();
        if (s.ShowTicket && !_panelWindows.ContainsKey("ticket")) parts.Add(("ticket", _ticketSection));
        if (s.ShowDom && !_panelWindows.ContainsKey("dom")) parts.Add(("dom", _domSection));
        if (s.ShowTape && !_panelWindows.ContainsKey("tape")) parts.Add(("tape", _tapeSection));
        LayoutSide(parts);

        bool any = s.ShowSidePanel && parts.Count > 0;
        var col = _body.ColumnDefinitions[2];
        col.MinWidth = any ? 240 : 0;
        col.MaxWidth = any ? 760 : 0;
        col.Width = any ? new GridLength(Math.Clamp(s.SidePanelWidth, 240, 760)) : new GridLength(0);
        _sideSplitter.IsVisible = any;
        if (_side.Parent is Control sideBorder) sideBorder.IsVisible = any;
        if (_sideVisible != any)
        {
            _sideVisible = any;
            foreach (var page in _pages) UpdateFrames(page);
        }

        foreach (var (key, mi) in _panelItems)
            mi.Icon = PanelOn(key) ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : null;
    }

    private static double DefaultWeight(string key) => key switch { "ticket" => 1, "dom" => 1.5, _ => 0.7 };

    /// <summary>Pone en el panel las secciones que van ahí, con un divisor entre cada una (solo si cambió cuáles van).</summary>
    private void LayoutSide(List<(string Key, Control Section)> parts)
    {
        string sig = string.Join(",", parts.Select(p => p.Key));
        if (sig == _sideSig && parts.All(p => ReferenceEquals(p.Section.Parent, _side))) return;
        _sideSig = sig;
        _side.Children.Clear();
        _side.RowDefinitions.Clear();
        var weights = _svc.Settings.SideWeights;
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                _side.RowDefinitions.Add(new RowDefinition(new GridLength(5)));
                var split = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Background = Ui.Bg1 };
                split.DragCompleted += (_, _) => SaveSideWeights(parts);
                Grid.SetRow(split, _side.RowDefinitions.Count - 1);
                _side.Children.Add(split);
            }

            var (key, section) = parts[i];
            double weight = weights.TryGetValue(key, out var w) && w > 0 ? w : DefaultWeight(key);
            double min = 90;
            _side.RowDefinitions.Add(new RowDefinition(new GridLength(weight, GridUnitType.Star)) { MinHeight = min });
            if (section.Parent is Panel old && !ReferenceEquals(old, _side)) old.Children.Remove(section);
            Grid.SetRow(section, _side.RowDefinitions.Count - 1);
            _side.Children.Add(section);
        }
    }

    /// <summary>Recuerda cómo quedó repartido el alto (los altos sirven de proporción).</summary>
    private void SaveSideWeights(List<(string Key, Control Section)> parts)
    {
        foreach (var (key, section) in parts)
            if (section.Bounds.Height > 0) _svc.Settings.SideWeights[key] = Math.Round(section.Bounds.Height, 1);
        _svc.Settings.Save();
    }

    private Window? OpenDomSettings()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;
        var w = new DomSettingsWindow(_svc.Settings.Dom, () =>
        {
            _dom.ApplySettings(_svc.Settings.Dom);
            _svc.Settings.Save();
        });
        w.Show(owner);
        return w;
    }

    // ===================================================================== ticket

    private Control BuildTicket()
    {
        var box = new DockPanel();
        var header = SectionHeader("Chart Trader", () => SetPanel("ticket", false), BuildDetachButton("ticket"));
        DockPanel.SetDock(header, Dock.Top);
        box.Children.Add(header);
        box.Children.Add(_dockedTraderHost);
        return box;
    }

    // ===================================================================== enlace con el gráfico activo

    private void HookBrackets(BracketManager m)
    {
        if (!_hookedBrackets.Add(m)) return;
        m.Message += msg => Dispatcher.UIThread.Post(() => _status(msg));
        m.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            foreach (var c in AllCharts.Where(c => ReferenceEquals(c.Model?.Brackets, m))) c.Model?.Invalidate();
            _dom.InvalidateVisual();
        });
    }

    private void BindSidePanel(ChartTab tab, bool force)
    {
        if (tab.Model == null) return;
        var data = tab.Model.Data;
        var account = AccountOf(tab)!;
        tab.Model.Account = account;
        tab.Model.Brackets = _svc.BracketsFor(account);
        if (force || _dom.Dom?.Data != data || _dom.Dom?.Broker != account)
        {
            _dom.Dom = new DomModel(data, _svc.Settings.Dom) { Broker = account, Step = Math.Max(1, _svc.Settings.Dom.ManualStep) };
            _tape.Tape = new TapeModel(data) { TimeZone = tab.Model.Settings.TimeZone, MinUsd = _svc.Settings.TapeMinUsd, Unit = _svc.Settings.Dom.Unit };
        }

        UpdatePanelTitles();

        // el Chart Trader de la derecha sigue al gráfico activo (reutiliza el control sin reconstruir el árbol UI)
        if (_dockedTrader == null)
        {
            _dockedTrader = new ChartTraderPanel(this, tab, docked: true);
            _dockedTraderHost.Child = _dockedTrader;
        }
        else if (!ReferenceEquals(_dockedTrader.Chart, tab))
        {
            _dockedTrader.Bind(tab);
        }

        _dockedTrader.Rebind();

        // cantidades sugeridas según el instrumento (para atajos qty-next / qty-prev)
        decimal step = data.Instrument.VolumeStep;
        _qtyPresetValues = step >= 1 ? new[] { 1m, 2m, 3m, 5m, 10m } : new[] { step, step * 10, step * 100, step * 1000 }.Where(v => v > 0).ToArray();
        if (_qtyPresetValues.Length == 0) _qtyPresetValues = new[] { 1m };
        if (tab.Quantity <= 0) tab.Quantity = _qtyPresetValues[0];
        _activeQty = tab.Quantity;

        _dom.InvalidateVisual();
        _tape.InvalidateVisual();
    }

    private decimal Qty() => Math.Max(0, _activeQty);

    /// <summary>Cantidad para operar desde un gráfico: la de su Chart Trader.</summary>
    private decimal QtyOf(ChartTab? chart) => chart?.Quantity > 0 ? chart.Quantity : Qty();

    /// <summary>Datos del instrumento donde se ejecuta (el del cross trading, si hay).</summary>
    internal TradingHub.Data.InstrumentData? TradeData(ChartTab chart) => chart.CrossData ?? chart.Model?.Data;

    /// <summary>Cuenta donde operan las órdenes de un gráfico (en el instrumento del cross trading, si hay).</summary>
    internal ITradingAccount? AccountOf(ChartTab? chart) =>
        chart?.Model == null ? null : _svc.AccountFor(chart.CrossData ?? chart.Model.Data, chart.AccountId);

    /// <summary>El gráfico dibuja la posición y las órdenes de la cuenta donde ejecuta.</summary>
    internal void ApplyTradingTarget(ChartTab chart)
    {
        if (chart.Model == null || AccountOf(chart) is not { } acc) return;
        chart.Model.Account = acc;
        chart.Model.Brackets = _svc.BracketsFor(acc);
        chart.Model.Invalidate();
    }

    /// <summary>Cross trading: las órdenes de este gráfico van a otro instrumento (null = el del gráfico).</summary>
    internal async Task SetCrossTradingAsync(ChartTab chart, string? symbol, bool save = true)
    {
        if (chart.Model == null) return;
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Equals(chart.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            chart.CrossSymbol = null;
            if (chart.CrossData != null)
            {
                _svc.Hub.Release(chart.CrossData);
                chart.CrossData = null;
            }
        }
        else
        {
            var list = await InstrumentPicker.InstrumentsAsync(_svc, chart.FeedId);
            var inst = list.FirstOrDefault(i => i.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            if (inst == null)
            {
                _status($"No encontré {symbol} en esta conexión");
                return;
            }

            var prevCross = chart.CrossData;
            chart.CrossSymbol = inst.Symbol;
            chart.CrossData = _svc.Open(chart.FeedId, inst);
            if (prevCross != null) _svc.Hub.Release(prevCross);
        }

        ApplyTradingTarget(chart);
        if (ReferenceEquals(chart, _active)) BindSidePanel(chart, force: true);
        chart.Trader?.Rebind();
        if (save) Workspace.Save(this);
        _status(chart.CrossSymbol != null
            ? $"Cross trading: mirás {chart.Symbol} y las órdenes de este gráfico van a {chart.CrossSymbol}"
            : $"Las órdenes de este gráfico van a {chart.Symbol}");
    }

    internal void SetChartAccount(ChartTab chart, string accountId)
    {
        chart.AccountId = accountId;
        ApplyTradingTarget(chart);
        if (ReferenceEquals(chart, _active)) BindSidePanel(chart, force: true);
        chart.Trader?.Rebind();
        Workspace.Save(this);
    }

    internal void SetTraderVisible(ChartTab chart, bool visible)
    {
        chart.TraderVisible = visible;
        chart.Trader?.ApplyVisible();
        chart.Trader?.Refresh();
        Workspace.Save(this);
    }

    /// <summary>Cambió la cantidad en el Chart Trader: si es el gráfico activo, el DOM y el ticket la siguen.</summary>
    internal void OnChartQuantityChanged(ChartTab chart)
    {
        // los dos paneles del mismo gráfico (el suyo y el de la derecha) muestran la misma cantidad
        chart.Trader?.SyncQuantity();
        if (ReferenceEquals(_dockedTrader?.Chart, chart)) _dockedTrader!.SyncQuantity();
        if (ReferenceEquals(chart, _active)) _activeQty = chart.Quantity;
        SyncChartDirectOrderInfo(chart);
    }

    /// <summary>Capital efectivo para el cálculo de riesgo porcentual (manual si se indicó; si no, saldo real/simulado).</summary>
    internal decimal EffectiveAccountEquity(ChartTab chart)
    {
        if (chart.RiskEquityOverride > 0) return chart.RiskEquityOverride;
        if (chart.AccountId == AccountCenter.SimId)
        {
            decimal bal = _svc.AccountCenter.SimSummary().Balance;
            return bal > 0 ? bal : _svc.Settings.SimStartBalance;
        }

        var entry = _svc.AccountCenter.Accounts(connectSessions: false).FirstOrDefault(a => a.Id == chart.AccountId);
        if (entry != null)
        {
            var snap = _svc.AccountCenter.Snapshot(entry);
            if (snap.Balance is > 0) return snap.Balance.Value;
        }

        if (_svc.CachedBrokerEquity(chart.AccountId) is > 0 and var eq) return eq;

        return _svc.Settings.SimStartBalance;
    }

    /// <summary>Presupuesto de riesgo actual del gráfico en moneda (monto fijo o % del capital).</summary>
    internal decimal CurrentRiskBudget(ChartTab chart)
    {
        if (chart.RiskMode == RiskSizingMode.FixedAmount) return Math.Max(0m, chart.RiskAmount);
        decimal eq = EffectiveAccountEquity(chart);
        return eq > 0 && chart.RiskPercent > 0 ? eq * chart.RiskPercent / 100m : 0m;
    }

    /// <summary>Calcula la cantidad por riesgo usando la plantilla de SL/TP del instrumento de ejecución.</summary>
    internal RiskSizingResult ComputeRiskSizingForTemplate(ChartTab chart)
    {
        var data = TradeData(chart);
        if (data == null) return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "Sin datos del instrumento.");
        var tpl = _svc.Settings.BracketTemplateFor(data.Instrument.Key);
        int? tp1 = tpl.Targets.FirstOrDefault(t => t.Ticks > 0)?.Ticks;
        decimal riskVal = chart.RiskMode == RiskSizingMode.FixedAmount ? chart.RiskAmount : chart.RiskPercent;
        return OrderEntryService.CalculateRiskSizingByTicks(
            data.Instrument, chart.RiskMode, riskVal, EffectiveAccountEquity(chart),
            tpl.StopTicks, tp1, data.LastPrice);
    }

    /// <summary>Recalcula y aplica la cantidad del gráfico cuando el modo «por riesgo» está encendido.</summary>
    internal RiskSizingResult RefreshRiskSizingQuantity(ChartTab chart, bool saveWorkspace = false)
    {
        var res = ComputeRiskSizingForTemplate(chart);
        if (chart.RiskSizingEnabled && res.IsValid && chart.Quantity != res.Quantity)
        {
            chart.Quantity = res.Quantity;
            OnChartQuantityChanged(chart);
        }
        else
        {
            SyncChartDirectOrderInfo(chart);
        }

        chart.Trader?.SyncRiskUi();
        if (ReferenceEquals(_dockedTrader?.Chart, chart)) _dockedTrader!.SyncRiskUi();
        if (saveWorkspace) Workspace.Save(this);
        return res;
    }

    internal void SyncChartDirectOrderInfo(ChartTab chart)
    {
        decimal qty = QtyOf(chart);
        decimal? risk = chart.RiskSizingEnabled ? CurrentRiskBudget(chart) : null;
        chart.View.Controller?.SetDirectOrderInfo(qty, risk);
    }

    /// <summary>Activa o desactiva el modo de orden directa / caja de posición por riesgo en un gráfico.</summary>
    internal void SetChartOrderMode(ChartTab? chart, ChartOrderMode mode)
    {
        if (chart?.View.Controller is not { } ctrl) return;
        if (ctrl.OrderMode == mode) mode = ChartOrderMode.Off;
        if (mode != ChartOrderMode.Off)
        {
            ctrl.ActiveTool = null;
            ctrl.KeepTool = null;
            chart.Tools?.Check(null);
            SyncChartDirectOrderInfo(chart);
        }

        ctrl.OrderMode = mode;
        OnChartOrderModeChanged(chart);
        if (mode == ChartOrderMode.DirectOrder)
            _status("Modo orden directa: clic en el gráfico para LMT (Shift+clic: STP · Esc: salir)");
        else if (mode == ChartOrderMode.RiskLong)
            _status("Largo por riesgo: hacé clic en el gráfico donde querés la entrada (Esc: salir)");
        else if (mode == ChartOrderMode.RiskShort)
            _status("Corto por riesgo: hacé clic en el gráfico donde querés la entrada (Esc: salir)");
        else
            _status("Modo orden directa desactivado");
    }

    private void OnChartOrderModeChanged(ChartTab chart)
    {
        _toolbar.SyncOrderMode();
        chart.Window?.Toolbar.SyncOrderMode();
    }

    private ITradingAccount? Account => AccountOf(_active);

    // ===================================================================== operar

    /// <summary>Confirma una orden en cuentas reales (si está activada la confirmación).</summary>
    private async Task<bool> ConfirmAsync(ChartTab chart, ITradingAccount acc, string description, bool checkQuantity = true, decimal qty = 0)
    {
        if (!acc.IsReal) return true;
        var profile = _svc.Connections.FindForAccount(chart.AccountId);
        if (checkQuantity && profile?.MaxOrderQuantity > 0 && (qty > 0 ? qty : QtyOf(chart)) > profile.MaxOrderQuantity)
        {
            _status($"Orden bloqueada: supera la cantidad máxima configurada ({profile.MaxOrderQuantity}).");
            return false;
        }

        if (profile?.ConfirmOrders == false && !_svc.Settings.ConfirmRealOrders) return true;
        var owner = chart.Window ?? TopLevel.GetTopLevel(this) as Window;
        return owner != null && await ConfirmDialog.ShowAsync(owner, "Confirmar orden REAL", $"{description}\nCuenta: {acc.Name}", "Enviar orden", danger: true);
    }

    private static bool IsEntry(ITradingAccount acc, OrderDirections dir) =>
        acc.Position.Volume == 0 || (dir == OrderDirections.Buy) == (acc.Position.Volume > 0);

    internal async Task<Order?> TradeAsync(ChartTab? chart, OrderTypes type, OrderDirections dir, decimal price, decimal? quantity = null)
    {
        var acc = AccountOf(chart);
        if (acc == null || chart == null) return null;
        decimal qty;
        if (quantity is > 0)
        {
            qty = quantity.Value;
        }
        else if (chart.RiskSizingEnabled)
        {
            var sizing = RefreshRiskSizingQuantity(chart);
            if (!sizing.IsValid)
            {
                _status(sizing.Error ?? "Configurá el SL para calcular el tamaño por riesgo.");
                return null;
            }

            qty = sizing.Quantity;
        }
        else
        {
            qty = QtyOf(chart);
        }

        if (qty <= 0)
        {
            _status("Poné una cantidad mayor a cero");
            return null;
        }

        string desc = $"{Localization.Lang.T(dir == OrderDirections.Buy ? "COMPRA" : "VENTA")} {Localization.Lang.T(type switch { OrderTypes.Market => "a mercado", OrderTypes.Limit => "límite", _ => "stop" })} {qty} {acc.Instrument.Symbol}{(price > 0 ? " @ " + acc.Instrument.FormatPrice(price) : "")}";
        if (!await ConfirmAsync(chart, acc, desc, qty: qty)) return null;
        bool entry = IsEntry(acc, dir);
        var order = type switch
        {
            OrderTypes.Market => acc.Market(dir, qty),
            OrderTypes.Limit => acc.Limit(dir, qty, price),
            _ => acc.Stop(dir, qty, price),
        };

        // orden de entrada con la plantilla activa: lleva el stop y los objetivos adjuntos
        var br = _svc.BracketsFor(acc);
        if (type != OrderTypes.Market && entry && br.Template.Enabled && order.State == OrderStates.Active) br.AttachTemplate(order);
        _status(desc + " enviada");
        chart.Model?.Invalidate();
        return order;
    }

    private async Task MoveOrderAsync(ChartTab? chart, Order order, decimal price)
    {
        var acc = AccountOf(chart);
        if (acc == null || chart == null) return;
        string desc = $"Mover orden {(order.Direction == OrderDirections.Buy ? "de compra" : "de venta")} a {acc.Instrument.FormatPrice(price)}";
        if (!await ConfirmAsync(chart, acc, desc, checkQuantity: false)) return;
        _status(_svc.BracketsFor(acc).Move(order, price));
        chart.Model?.Invalidate();
        _dom.InvalidateVisual();
    }

    private async Task OnBracketDroppedAsync(ChartTab chart, BracketDrag d, decimal price)
    {
        var acc = AccountOf(chart);
        if (acc == null) return;
        var br = _svc.BracketsFor(acc);
        string msg;
        if (d.Pending != null) msg = br.MovePending(d.Pending, d.Index, price);
        else if (d.Entry != null) msg = br.AttachToEntry(d.Entry, price, d.Role);
        else
        {
            if (!await ConfirmAsync(chart, acc, $"Poner stop/objetivo en {acc.Instrument.FormatPrice(price)}", checkQuantity: false)) return;
            msg = br.DropFromPosition(price, d.Role);
        }

        if (msg.Length > 0) _status(msg);
        chart.Model?.Invalidate();
        _dom.InvalidateVisual();
    }

    /// <summary>Cancela una orden desde su botón × sobre la etiqueta del gráfico.</summary>
    private async Task CancelOrderFromChartAsync(ChartTab chart, Order order)
    {
        var acc = AccountOf(chart);
        if (acc == null) return;
        var br = _svc.BracketsFor(acc);
        var role = br.RoleOf(order);
        string desc = role switch
        {
            BracketRole.StopLoss => "Cancelar el stop loss",
            BracketRole.Target => "Cancelar el objetivo",
            _ => $"Cancelar orden {(order.Direction == OrderDirections.Buy ? "de compra" : "de venta")} @ {acc.Instrument.FormatPrice(BracketManager.PriceOf(order))}",
        };
        if (acc.IsReal && !await ConfirmAsync(chart, acc, desc + "?", checkQuantity: false)) return;
        _status(br.CancelBracket(order));
        chart.Model?.Invalidate();
        _dom.InvalidateVisual();
    }

    /// <summary>Quita un stop/objetivo pendiente adjunto desde su botón × en el gráfico.</summary>
    private void RemovePendingFromChart(ChartTab chart, PendingBracket pb, int index)
    {
        var acc = AccountOf(chart);
        if (acc == null) return;
        _svc.BracketsFor(acc).RemovePending(pb, index);
        _status(index < 0 ? "Stop adjunto quitado" : "Objetivo adjunto quitado");
        chart.Model?.Invalidate();
    }

    /// <summary>Ejecuta las acciones rápidas de la etiqueta de posición abierta (× cerrar, BE breakeven, ⇄ revertir).</summary>
    private async Task HandlePositionActionAsync(ChartTab chart, ChartPillAction action)
    {
        switch (action)
        {
            case ChartPillAction.ClosePosition:
                await AccountActionAsync(chart, a => a.Flatten(), "Posición cerrada");
                break;
            case ChartPillAction.ReversePosition:
                await AccountActionAsync(chart, a => a.Reverse(), "Posición revertida");
                break;
            case ChartPillAction.BreakevenPosition:
                await BracketActionAsync(chart, b => b.MoveStopToBreakeven(), "Mover el stop a breakeven");
                break;
        }
    }

    /// <summary>Diálogo para editar precio y cantidad exactos de una orden activa (doble clic o menú contextual).</summary>
    private async Task EditOrderAsync(ChartTab chart, Order order)
    {
        var acc = AccountOf(chart);
        if (acc == null) return;
        var owner = chart.Window ?? TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;
        var inst = acc.Instrument;
        decimal curPrice = BracketManager.PriceOf(order);
        decimal curQty = order.Unfilled > 0 ? order.Unfilled : order.QuantityToFill;
        string kind = order.Type == OrderTypes.Stop ? "STP" : "LMT";
        string side = order.Direction == OrderDirections.Buy ? "COMPRA" : "VENTA";
        var res = await OrderEditDialog.ShowAsync(
            owner,
            "Modificar orden",
            $"{kind} {side} · {inst.Symbol} ({acc.Name})",
            curPrice,
            curQty,
            inst.TickSize,
            inst.VolumeStep);
        if (res is not { } edited) return;

        string desc = $"Modificar orden {side} a {edited.Quantity.ToString("0.########", CultureInfo.InvariantCulture)} @ {inst.FormatPrice(edited.Price)}";
        if (!await ConfirmAsync(chart, acc, desc, qty: edited.Quantity)) return;
        _status(_svc.BracketsFor(acc).ModifyOrder(order, edited.Price, edited.Quantity));
        chart.Model?.Invalidate();
        _dom.InvalidateVisual();
    }

    /// <summary>Menú rápido del botón «+» junto al eje de precios (estilo TradingView).</summary>
    private void ShowQuickOrderMenu(ChartTab tab, decimal price, Point p)
    {
        var model = tab.Model;
        if (model == null) return;
        var acc = AccountOf(tab);
        var inst = acc?.Instrument ?? model.Instrument;
        decimal last = acc is { LastPrice: > 0 } ? acc.LastPrice : model.Data.LastPrice;
        string ps = inst.FormatPrice(price);
        decimal qty = QtyOf(tab);
        string qs = qty.ToString("0.####", CultureInfo.InvariantCulture);
        DateTime atTime = model.LastLayout is { } layout && model.Series.Count > 0
            ? ChartDrawing.TimeAt(layout, model.Series, (float)p.X)
            : (model.Series.Count > 0 ? model.Series[^1].Time : DateTime.UtcNow);

        var items = new List<Control>
        {
            new MenuItem { Header = $"Orden rápida @ {ps}", IsEnabled = false, FontWeight = FontWeight.SemiBold },
        };

        if (price <= last)
        {
            items.Add(Item($"Comprar límite {qs} @ {ps}", MaterialIconKind.ArrowUpBold, () => _ = TradeAsync(tab, OrderTypes.Limit, OrderDirections.Buy, price)));
            items.Add(Item($"Vender stop {qs} @ {ps}", MaterialIconKind.ArrowDownBold, () => _ = TradeAsync(tab, OrderTypes.Stop, OrderDirections.Sell, price)));
        }
        else
        {
            items.Add(Item($"Vender límite {qs} @ {ps}", MaterialIconKind.ArrowDownBold, () => _ = TradeAsync(tab, OrderTypes.Limit, OrderDirections.Sell, price)));
            items.Add(Item($"Comprar stop {qs} @ {ps}", MaterialIconKind.ArrowUpBold, () => _ = TradeAsync(tab, OrderTypes.Stop, OrderDirections.Buy, price)));
        }

        items.Add(new Separator());
        items.Add(Item($"Largo por riesgo @ {ps}", MaterialIconKind.TrendingUp, () => DropRiskPositionDrawing(tab, ChartOrderMode.RiskLong, price, atTime)));
        items.Add(Item($"Corto por riesgo @ {ps}", MaterialIconKind.TrendingDown, () => DropRiskPositionDrawing(tab, ChartOrderMode.RiskShort, price, atTime)));
        items.Add(new Separator());
        items.Add(Item($"Alerta de precio en {ps}", MaterialIconKind.BellPlusOutline, () =>
        {
            model.Drawings.Add(new ChartDrawing { Kind = DrawingKind.HorizontalLine, Alert = true, ColorArgb = 0xFFF2B53A, LineStyle = LineStyleKind.Dashed, Points = { new ChartPoint(DateTime.UtcNow, (double)price) } });
            DrawingsTouched(tab);
        }));

        OpenMenu(new ContextMenu { ItemsSource = items }, tab.View);
    }

    /// <summary>Coloca una caja interactiva de Posición larga/corta preconfigurada con el riesgo del gráfico.</summary>
    internal void DropRiskPositionDrawing(ChartTab chart, ChartOrderMode mode, decimal entryPrice, DateTime? atTime = null)
    {
        var model = chart.Model;
        if (model == null) return;
        var layout = model.LastLayout;
        var inst = TradeData(chart)?.Instrument ?? model.Instrument;
        if (entryPrice <= 0) entryPrice = inst.RoundPrice(model.Data.LastPrice);
        if (entryPrice <= 0) return;

        bool isLong = mode != ChartOrderMode.RiskShort;
        var tpl = _svc.Settings.BracketTemplateFor(inst.Key);
        double tick = (double)(inst.TickSize > 0 ? inst.TickSize : 0.01m);
        double riskDist = tpl.StopTicks > 0
            ? tpl.StopTicks * tick
            : layout != null ? Math.Max(Math.Abs(layout.Main.Top - layout.Main.Bottom) * 0.06, tick * 6) : tick * 20;
        if (tick > 0) riskDist = Math.Max(tick, Math.Round(riskDist / tick) * tick);
        double rewardDist = tpl.Targets.FirstOrDefault(t => t.Ticks > 0) is { } tp1 ? tp1.Ticks * tick : riskDist * 2;
        if (tick > 0) rewardDist = Math.Max(tick, Math.Round(rewardDist / tick) * tick);

        DateTime start = atTime ?? (model.Series.Count > 0 ? model.Series[^1].Time : DateTime.UtcNow);
        DateTime end;
        if (layout != null && model.Series.Count > 0)
        {
            float sx = ChartDrawing.XOf(layout, model.Series, start);
            float span = (float)Math.Min(Math.Max(model.Viewport.BarWidth * 24, 180), layout.Plot.Width * 0.35);
            end = ChartDrawing.TimeAt(layout, model.Series, sx + span);
        }
        else
        {
            end = start + TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(15).Ticks, model.Period.ApproxDuration.Ticks * 20));
        }

        double ep = (double)entryPrice;
        double target = isLong ? ep + rewardDist : ep - rewardDist;
        double stop = isLong ? ep - riskDist : ep + riskDist;

        var d = new ChartDrawing
        {
            Kind = isLong ? DrawingKind.LongPosition : DrawingKind.ShortPosition,
            Color = model.Theme.DrawingDefault,
            Points = { new ChartPoint(start, ep), new ChartPoint(end, target), new ChartPoint(end, stop) },
        };
        if (chart.RiskMode == RiskSizingMode.FixedAmount)
        {
            d.RiskMode = PositionRiskMode.Amount;
            d.RiskAmount = chart.RiskAmount > 0 ? chart.RiskAmount : 100m;
        }
        else
        {
            d.RiskMode = PositionRiskMode.Percent;
            d.AccountSize = EffectiveAccountEquity(chart);
            d.RiskPercent = chart.RiskPercent > 0 ? chart.RiskPercent : 1m;
        }

        model.Settings.HideDrawings = false;
        foreach (var existing in model.Drawings) existing.Selected = false;
        d.Selected = true;
        model.Drawings.Add(d);
        chart.DrawingBar?.Suppress(null);
        DrawingsTouched(chart);
        chart.DrawingBar?.Refresh();
        _status("Posición por riesgo ubicada: ajustá entrada/SL/TP y tocá «Orden» para ejecutar");
    }

    /// <summary>Ejecuta una orden con tamaño calculado por riesgo + SL y TP exactos a partir de un dibujo de Posición.</summary>
    internal async Task ExecutePositionDrawingAsync(ChartTab chart, ChartDrawing d, bool marketEntry)
    {
        var acc = AccountOf(chart);
        var model = chart.Model;
        if (acc == null || model == null || !d.IsPosition || d.Points.Count < 3) return;
        var br = _svc.BracketsFor(acc);
        var inst = acc.Instrument;
        var inv = CultureInfo.InvariantCulture;

        bool isLong = d.Kind == DrawingKind.LongPosition;
        var dir = isLong ? OrderDirections.Buy : OrderDirections.Sell;
        decimal last = acc.LastPrice > 0 ? acc.LastPrice : model.Data.LastPrice;
        decimal entry = marketEntry ? last : inst.RoundPrice((decimal)d.Points[0].Price);
        decimal stop = inst.RoundPrice((decimal)d.Points[2].Price);
        decimal target = inst.RoundPrice((decimal)d.Points[1].Price);

        if (entry <= 0)
        {
            _status("Todavía no hay precio actual para ejecutar.");
            return;
        }

        if ((isLong && stop >= entry) || (!isLong && stop <= entry))
        {
            _status("El stop está del lado equivocado de la entrada.");
            return;
        }

        decimal? validTarget = (isLong ? target > entry : target < entry) ? target : null;
        decimal drawingBudget = d.EffectiveRiskBudget();
        decimal qty;
        RiskSizingResult sizing;

        if (drawingBudget > 0)
        {
            sizing = OrderEntryService.CalculateRiskSizing(inst, RiskSizingMode.FixedAmount, drawingBudget, 0m, entry, stop, validTarget);
            if (!sizing.IsValid)
            {
                _status(sizing.Error ?? "No se pudo calcular la cantidad por riesgo.");
                return;
            }

            qty = sizing.Quantity;
        }
        else if (d.Quantity > 0)
        {
            qty = OrderEntryService.NormalizeQuantity(inst, d.Quantity);
            decimal pv = inst.PointValue > 0 ? inst.PointValue : 1m;
            decimal dist = Math.Abs(entry - stop);
            decimal actRisk = qty * dist * pv;
            decimal? rew = validTarget is > 0 ? qty * Math.Abs(validTarget.Value - entry) * pv : null;
            sizing = new RiskSizingResult(qty, actRisk, actRisk, dist, inst.TickSize > 0 ? (int)Math.Round(dist / inst.TickSize) : 0, rew, rew.HasValue && actRisk > 0 ? rew.Value / actRisk : null, qty * entry * pv, null);
        }
        else
        {
            decimal riskVal = chart.RiskMode == RiskSizingMode.FixedAmount ? (chart.RiskAmount > 0 ? chart.RiskAmount : 100m) : (chart.RiskPercent > 0 ? chart.RiskPercent : 1m);
            sizing = OrderEntryService.CalculateRiskSizing(inst, chart.RiskMode, riskVal, EffectiveAccountEquity(chart), entry, stop, validTarget);
            if (!sizing.IsValid)
            {
                _status(sizing.Error ?? "No se pudo calcular la cantidad por riesgo.");
                return;
            }

            qty = sizing.Quantity;
        }

        if (qty <= 0)
        {
            _status("La cantidad calculada quedó en cero.");
            return;
        }

        OrderTypes type = marketEntry
            ? OrderTypes.Market
            : isLong
                ? (entry <= last || last <= 0 ? OrderTypes.Limit : OrderTypes.Stop)
                : (entry >= last || last <= 0 ? OrderTypes.Limit : OrderTypes.Stop);

        string sideTxt = Localization.Lang.T(isLong ? "COMPRA" : "VENTA");
        string typeTxt = Localization.Lang.T(type switch { OrderTypes.Market => "a mercado", OrderTypes.Limit => "límite", _ => "stop" });
        string rrTxt = sizing.RiskRewardRatio is > 0 ? $" · R:R 1:{sizing.RiskRewardRatio.Value.ToString("0.00", inv)}" : "";
        string tpTxt = validTarget is > 0 ? $" · TP {inst.FormatPrice(validTarget.Value)}" : "";
        string desc = $"{sideTxt} {typeTxt} {qty.ToString("0.########", inv)} {inst.Symbol} @ {inst.FormatPrice(entry)} · SL {inst.FormatPrice(stop)}{tpTxt} · Riesgo {sizing.ActualRisk.ToString("0.00", inv)}{rrTxt}";
        if (!await ConfirmAsync(chart, acc, desc, qty: qty)) return;

        var (order, err) = br.SubmitEntryWithExplicitBrackets(type, dir, qty, entry, stop, validTarget, "Riesgo");
        if (order == null || order.State == OrderStates.Failed)
        {
            _status(string.IsNullOrWhiteSpace(err) ? "La orden fue rechazada." : err);
            return;
        }

        _status(desc + " enviada");
        model.Invalidate();
        _dom.InvalidateVisual();
    }

    internal async Task AccountActionAsync(ChartTab? chart, Action<ITradingAccount> action, string message)
    {
        var acc = AccountOf(chart);
        if (acc == null || chart == null) return;
        if (acc.IsReal && !await ConfirmAsync(chart, acc, message + "?", checkQuantity: false)) return;
        action(acc);
        _status(message);
    }

    internal async Task BracketActionAsync(ChartTab? chart, Func<BracketManager, string> action, string description)
    {
        var acc = AccountOf(chart);
        if (acc == null || chart == null) return;
        if (acc.IsReal && !await ConfirmAsync(chart, acc, description + "?", checkQuantity: false)) return;
        _status(action(_svc.BracketsFor(acc)));
        chart.Model?.Invalidate();
        _dom.InvalidateVisual();
    }

    // ===================================================================== atajos de teclado

    /// <summary>Ejecuta un atajo sobre un gráfico (el activo si no se indica). Devuelve true si lo manejó.</summary>
    internal bool ExecuteHotkey(string id, ChartTab? chart = null)
    {
        chart ??= _active;
        if (chart?.Model == null) return false;
        var model = chart.Model;
        var toolbar = chart.Window?.Toolbar ?? _toolbar;
        decimal Best(bool bid)
        {
            var book = model.Data.Depth;
            if (bid && book.HasBid) return model.Instrument.FromTicks(book.BestBidTicks);
            if (!bid && book.HasAsk) return model.Instrument.FromTicks(book.BestAskTicks);
            return model.Data.LastPrice;
        }

        switch (id)
        {
            case "buy-market": _ = TradeAsync(chart, OrderTypes.Market, OrderDirections.Buy, 0); break;
            case "sell-market": _ = TradeAsync(chart, OrderTypes.Market, OrderDirections.Sell, 0); break;
            case "buy-bid": _ = TradeAsync(chart, OrderTypes.Limit, OrderDirections.Buy, Best(true)); break;
            case "sell-ask": _ = TradeAsync(chart, OrderTypes.Limit, OrderDirections.Sell, Best(false)); break;
            case "flatten": _ = AccountActionAsync(chart, a => a.Flatten(), "Posición cerrada"); break;
            case "reverse": _ = AccountActionAsync(chart, a => a.Reverse(), "Posición revertida"); break;
            case "cancel-all": _ = AccountActionAsync(chart, a => a.CancelAll(), "Órdenes canceladas"); break;
            case "close-25": _ = BracketActionAsync(chart, b => b.ClosePartial(0.25m), "Cerrar el 25% de la posición"); break;
            case "close-50": _ = BracketActionAsync(chart, b => b.ClosePartial(0.5m), "Cerrar la mitad de la posición"); break;
            case "breakeven": _ = BracketActionAsync(chart, b => b.MoveStopToBreakeven(), "Mover el stop a breakeven"); break;
            case "brackets": _ = BracketActionAsync(chart, b => b.ApplyTemplate(), "Poner el stop y los objetivos"); break;
            case "qty-next":
            case "qty-prev":
            {
                var values = _qtyPresetValues;
                if (values.Length == 0) break;
                decimal q = QtyOf(chart);
                decimal next = id == "qty-next" ? values.FirstOrDefault(v => v > q, values[^1]) : values.LastOrDefault(v => v < q, values[0]);
                chart.Quantity = next;
                chart.Trader?.SyncQuantity();
                OnChartQuantityChanged(chart);
                _status($"Cantidad: {next.ToString("0.####", CultureInfo.InvariantCulture)}");
                break;
            }

            case "period-m1": toolbar.SetPeriod(ChartPeriod.M1); break;
            case "period-m5": toolbar.SetPeriod(ChartPeriod.M5); break;
            case "period-m15": toolbar.SetPeriod(ChartPeriod.M15); break;
            case "period-h1": toolbar.SetPeriod(ChartPeriod.H1); break;
            case "period-h4": toolbar.SetPeriod(ChartPeriod.H4); break;
            case "period-d1": toolbar.SetPeriod(ChartPeriod.D1); break;
            case "style-candles": toolbar.SetStyle(ChartStyle.Candles); break;
            case "style-footprint": toolbar.SetStyle(ChartStyle.Footprint); break;
            case "style-heikin": toolbar.SetStyle(ChartStyle.HeikinAshi); break;
            case "autoscale":
                model.Viewport.AutoScale = true;
                model.Invalidate();
                break;
            case "go-last":
                model.Viewport.ScrollBars = 0;
                model.Invalidate();
                break;
            case "tool-cursor":
            case var tool when tool.StartsWith("tool-", StringComparison.Ordinal) && Hotkeys.DrawingTools.Any(t => t.Value == tool):
            {
                DrawingKind? kind = id == "tool-cursor" ? null : Hotkeys.DrawingTools.First(t => t.Value == id).Key;
                if (chart.View.Controller is { } c)
                {
                    c.ActiveTool = kind;
                    if (c.KeepTool != kind) c.KeepTool = null;
                }

                chart.Tools?.Check(kind);
                chart.View.Focus();
                break;
            }

            case "layout-1": _ = SetLayoutAsync(PaneLayout.One); break;
            case "layout-4": _ = SetLayoutAsync(PaneLayout.Four); break;
            case "next-tab":
            case "prev-tab":
                if (_tabControl.ItemCount > 1)
                    _tabControl.SelectedIndex = (_tabControl.SelectedIndex + (id == "next-tab" ? 1 : _tabControl.ItemCount - 1)) % _tabControl.ItemCount;
                break;
            case "detach": Detach(chart); break;
            case "toggle-dom": TogglePanel("dom"); break;
            case "toggle-trader":
                SetTraderVisible(chart, !chart.TraderVisible);
                _status(chart.TraderVisible ? $"Chart Trader de {chart.Caption} a la vista" : $"Chart Trader de {chart.Caption} oculto");
                break;
            case "toggle-panel": TogglePanel("side"); break;
            default: return false;
        }

        return true;
    }

    // ===================================================================== menú contextual

    /// <summary>Abre las alertas del gráfico (crear, pausar, borrar) con la condición ya armada si se pasa.</summary>
    internal async Task OpenAlertsAsync(ChartTab tab, AlertOperand? left, AlertOperand? right, AlertOperand? lower = null, AlertCondition? condition = null)
    {
        if (tab.Model == null) return;
        var owner = tab.Window ?? TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;
        if (await AlertDialog.ShowAsync(owner, tab.Model, left, right, lower, condition))
        {
            tab.Model.Invalidate();
            Workspace.Save(this);
        }
    }

    private void ShowChartMenu(ChartTab tab, Point p)
    {
        var model = tab.Model;
        if (model == null) return;
        var items = new List<Control>();
        var acc = AccountOf(tab);
        var br = acc != null ? _svc.BracketsFor(acc) : null;
        var ctrl = tab.View.Controller;
        float x = (float)p.X, y = (float)p.Y;

        // orden propia bajo el mouse
        if (br != null && ctrl?.OrderAt(x, y) is { } order)
        {
            var role = br.RoleOf(order);
            items.Add(Item("Modificar precio y cantidad…", MaterialIconKind.PencilOutline, () => _ = EditOrderAsync(tab, order)));
            items.Add(Item(role switch { BracketRole.StopLoss => "Cancelar el stop loss", BracketRole.Target => "Cancelar el objetivo", _ => "Cancelar la orden" },
                MaterialIconKind.CloseCircleOutline, () => _ = CancelOrderFromChartAsync(tab, order)));
            if (role == BracketRole.Target)
            {
                var qty = new MenuItem { Header = "Cantidad del objetivo", Icon = Ui.Icon(MaterialIconKind.ScaleBalance, 16) };
                foreach (var f in new[] { 0.25m, 0.5m, 0.75m, 1m })
                    qty.Items.Add(Item($"{f * 100:0}% de la posición", null, () => _status(br.SetTargetFraction(order, f))));
                items.Add(qty);
            }

            if (role == BracketRole.StopLoss) items.Add(Item("Stop a breakeven", MaterialIconKind.ShieldOutline, () => _ = BracketActionAsync(tab, b => b.MoveStopToBreakeven(), "Mover el stop a breakeven")));
            if (role == BracketRole.None && !order.ReduceOnly && IsEntry(acc!, order.Direction))
                items.Add(Item("Adjuntar stop y objetivos de la plantilla", MaterialIconKind.TargetVariant, () =>
                {
                    br.AttachTemplate(order);
                    _status("Stop y objetivos adjuntos: se envían cuando se llene la orden");
                    model.Invalidate();
                }));
            items.Add(new Separator());
        }
        else if (br != null && ctrl?.HandleAt(x, y, false) is { Drag.Pending: { } pb } handle)
        {
            items.Add(Item(handle.Drag.Index < 0 ? "Quitar el stop adjunto" : "Quitar el objetivo adjunto", MaterialIconKind.CloseCircleOutline, () =>
            {
                br.RemovePending(pb, handle.Drag.Index);
                model.Invalidate();
            }));
            items.Add(new Separator());
        }

        // posición abierta
        if (br != null && acc!.Position.Volume != 0)
        {
            items.Add(Item("Cerrar la mitad a mercado", MaterialIconKind.ContentCut, () => _ = BracketActionAsync(tab, b => b.ClosePartial(0.5m), "Cerrar la mitad de la posición")));
            items.Add(Item("Cerrar todo a mercado", MaterialIconKind.CloseBoxOutline, () => _ = AccountActionAsync(tab, a => a.Flatten(), "Posición cerrada")));
            items.Add(Item("Stop a breakeven", MaterialIconKind.ShieldOutline, () => _ = BracketActionAsync(tab, b => b.MoveStopToBreakeven(), "Mover el stop a breakeven")));
            items.Add(Item("Poner stop y objetivos de la plantilla", MaterialIconKind.TargetVariant, () => _ = BracketActionAsync(tab, b => b.ApplyTemplate(), "Poner el stop y los objetivos")));
            items.Add(new Separator());
        }

        // clic derecho sobre un dibujo: queda elegido (como en TradingView)
        if (model.LastLayout is { } hitLayout && !model.Settings.HideDrawings)
        {
            for (int i = model.Drawings.Count - 1; i >= 0; i--)
            {
                var d = model.Drawings[i];
                if (!d.HitTest(hitLayout, model.Series, x, y, out _)) continue;
                foreach (var o in model.Drawings) o.Selected = false;
                d.Selected = true;
                model.Invalidate();
                break;
            }
        }

        var sel = model.Drawings.FirstOrDefault(d => d.Selected && d.IsVisibleOn(model.Period));
        if (sel != null)
        {
            if (sel.IsPosition && acc != null)
            {
                items.Add(Item("Ejecutar orden por riesgo (Entrada + SL + TP)",
                    sel.Kind == DrawingKind.LongPosition ? MaterialIconKind.ArrowUpBold : MaterialIconKind.ArrowDownBold,
                    () => _ = ExecutePositionDrawingAsync(tab, sel, marketEntry: false)));
                items.Add(Item("Entrar a mercado por riesgo (SL + TP del dibujo)",
                    MaterialIconKind.FlashOutline,
                    () => _ = ExecutePositionDrawingAsync(tab, sel, marketEntry: true)));
                items.Add(new Separator());
            }

            // alertas sobre el dibujo: cruza / toca una línea; entra / sale de un canal o un rectángulo
            var lines = ChartAlertEngine.DrawingLines(model, sel);
            if (lines.Count > 0)
            {
                var price = AlertOperand.Price("close", "Precio (cierre)");
                if (sel.IsChannel && lines.Count >= 2)
                {
                    var upper = lines[0];
                    var lowerLine = lines[^1];
                    var alerts = new MenuItem { Header = "Agregar alerta", Icon = Ui.Icon(MaterialIconKind.BellPlusOutline, 16) };
                    alerts.Items.Add(Item("Entra en el canal…", null, () => _ = OpenAlertsAsync(tab, price, upper, lowerLine, AlertCondition.EnteringChannel)));
                    alerts.Items.Add(Item("Sale del canal…", null, () => _ = OpenAlertsAsync(tab, price, upper, lowerLine, AlertCondition.ExitingChannel)));
                    alerts.Items.Add(Item("Dentro del canal…", null, () => _ = OpenAlertsAsync(tab, price, upper, lowerLine, AlertCondition.InsideChannel)));
                    alerts.Items.Add(Item("Fuera del canal…", null, () => _ = OpenAlertsAsync(tab, price, upper, lowerLine, AlertCondition.OutsideChannel)));
                    alerts.Items.Add(new Separator());
                    foreach (var l in lines)
                    {
                        alerts.Items.Add(Item($"Cruza «{l.Label}»…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.Crossing)));
                        alerts.Items.Add(Item($"Toca «{l.Label}»…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.Touching)));
                    }

                    items.Add(alerts);
                }
                else if (lines.Count == 1)
                {
                    var l = lines[0];
                    var alerts = new MenuItem { Header = "Agregar alerta", Icon = Ui.Icon(MaterialIconKind.BellPlusOutline, 16) };
                    alerts.Items.Add(Item("Cruza la línea…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.Crossing)));
                    alerts.Items.Add(Item("Cruza hacia arriba…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.CrossingUp)));
                    alerts.Items.Add(Item("Cruza hacia abajo…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.CrossingDown)));
                    alerts.Items.Add(Item("Toca la línea…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.Touching)));
                    items.Add(alerts);
                }
                else
                {
                    var alerts = new MenuItem { Header = "Agregar alerta", Icon = Ui.Icon(MaterialIconKind.BellPlusOutline, 16) };
                    foreach (var l in lines)
                        alerts.Items.Add(Item($"«{l.Label}»…", null, () => _ = OpenAlertsAsync(tab, price, l, null, AlertCondition.Crossing)));
                    items.Add(alerts);
                }
            }

            items.Add(Item("Configurar dibujo…", MaterialIconKind.TuneVariant, () => EditDrawing(tab, sel)));
            items.Add(Item("Borrar dibujo", MaterialIconKind.DeleteOutline, () =>
            {
                model.Drawings.Remove(sel);
                // las alertas de ese dibujo se van con él
                model.Alerts.RemoveAll(a => a.Uses(sel.Id.ToString("N")));
                DrawingsTouched(tab);
            }));
            items.Add(Item(sel.Locked ? "Desbloquear" : "Bloquear", MaterialIconKind.LockOutline, () => { sel.Locked = !sel.Locked; DrawingsTouched(tab); }));
            items.Add(Item(sel.EffectiveLineStyle == LineStyleKind.Solid ? "Línea punteada" : "Línea sólida", MaterialIconKind.Minus, () =>
            {
                sel.LineStyle = sel.EffectiveLineStyle == LineStyleKind.Solid ? LineStyleKind.Dashed : LineStyleKind.Solid;
                sel.Dashed = false;
                DrawingsTouched(tab);
            }));
            var colors = new MenuItem { Header = "Color", Icon = Ui.Icon(MaterialIconKind.Palette, 16) };
            foreach (var (name, c) in new[] { ("Azul", 0xFF3D8BFDu), ("Ámbar", 0xFFF2B53Au), ("Verde", 0xFF26C281u), ("Rojo", 0xFFF0525Au), ("Blanco", 0xFFFFFFFFu), ("Violeta", 0xFFB478FFu) })
                colors.Items.Add(Item(name, null, () => { sel.ColorArgb = c; DrawingsTouched(tab); }));
            items.Add(colors);
            if (sel.Kind is DrawingKind.HorizontalLine or DrawingKind.HorizontalRay or DrawingKind.CrossLine)
                items.Add(Item(sel.IsAlert ? "Quitar alerta" : "Alertar cuando el precio toque", MaterialIconKind.BellOutline, () =>
                {
                    if (sel.IsAlert)
                    {
                        sel.Alert = false;
                        if (sel.Text == "alerta") sel.Text = "";
                    }
                    else sel.Alert = true;
                    DrawingsTouched(tab);
                }));
            items.Add(new Separator());
        }

        var layout = model.LastLayout;
        // alertas como en TradingView: la línea de un indicador bajo el mouse (un POC virgen, un VWAP…) se captura y la
        // alerta queda sobre esa línea, no sobre el precio del mouse
        var snapped = layout != null ? ChartAlertEngine.LineAt(model, x, y, 10) : null;
        // como un dibujo elegido: la línea capturada se resalta mientras el menú está abierto
        model.HighlightedLine = snapped;
        model.Invalidate();
        if (layout != null && snapped is { } line)
        {
            bool onPrice = layout.Main.Rect.Contains(x, y);
            var left = onPrice ? AlertOperand.Price("close", "Precio (cierre)") : line;
            var right = onPrice ? line : AlertOperand.Fixed((decimal)(layout.PanelAt(y)?.ValueAt(y) ?? 0));
            var lineMenu = new MenuItem { Header = $"Alerta en «{line.Label}»", Icon = Ui.Icon(MaterialIconKind.BellPlusOutline, 16) };
            lineMenu.Items.Add(Item("Cruza la línea…", null, () => _ = OpenAlertsAsync(tab, left, right, null, AlertCondition.Crossing)));
            lineMenu.Items.Add(Item("Cruza hacia arriba…", null, () => _ = OpenAlertsAsync(tab, left, right, null, AlertCondition.CrossingUp)));
            lineMenu.Items.Add(Item("Cruza hacia abajo…", null, () => _ = OpenAlertsAsync(tab, left, right, null, AlertCondition.CrossingDown)));
            lineMenu.Items.Add(Item("Toca la línea…", null, () => _ = OpenAlertsAsync(tab, left, right, null, AlertCondition.Touching)));
            // arriba de todo: es lo que se buscó al hacer clic derecho sobre la línea
            items.Insert(0, lineMenu);
            items.Insert(1, new Separator());
        }

        if (layout != null && layout.PanelAt(y) is { } anyPanel)
        {
            items.Add(Item(model.Alerts.Count > 0 ? $"Alertas del gráfico ({model.Alerts.Count(a => a.Active)} activas)…" : "Crear alerta…", MaterialIconKind.BellCogOutline,
                () => _ = OpenAlertsAsync(tab, snapped != null && anyPanel.IsPrice ? AlertOperand.Price("close", "Precio (cierre)") : null,
                    snapped ?? (anyPanel.IsPrice ? AlertOperand.Fixed(model.Instrument.RoundPrice((decimal)anyPanel.ValueAt(y))) : null))));
        }

        if (layout != null && layout.Main.Rect.Contains(x, y))
        {
            decimal price = model.Instrument.RoundPrice((decimal)layout.Main.ValueAt(y));
            decimal last = model.Data.LastPrice;
            string ps = model.Instrument.FormatPrice(price);
            if (price < last)
            {
                items.Add(Item($"Comprar límite {QtyOf(tab)} @ {ps}", MaterialIconKind.ArrowUpBold, () => _ = TradeAsync(tab, OrderTypes.Limit, OrderDirections.Buy, price)));
                items.Add(Item($"Vender stop {QtyOf(tab)} @ {ps}", MaterialIconKind.ArrowDownBold, () => _ = TradeAsync(tab, OrderTypes.Stop, OrderDirections.Sell, price)));
            }
            else
            {
                items.Add(Item($"Vender límite {QtyOf(tab)} @ {ps}", MaterialIconKind.ArrowDownBold, () => _ = TradeAsync(tab, OrderTypes.Limit, OrderDirections.Sell, price)));
                items.Add(Item($"Comprar stop {QtyOf(tab)} @ {ps}", MaterialIconKind.ArrowUpBold, () => _ = TradeAsync(tab, OrderTypes.Stop, OrderDirections.Buy, price)));
            }

            DateTime atTime = model.Series.Count > 0 ? ChartDrawing.TimeAt(layout, model.Series, x) : DateTime.UtcNow;
            items.Add(Item($"Largo por riesgo @ {ps}", MaterialIconKind.TrendingUp, () => DropRiskPositionDrawing(tab, ChartOrderMode.RiskLong, price, atTime)));
            items.Add(Item($"Corto por riesgo @ {ps}", MaterialIconKind.TrendingDown, () => DropRiskPositionDrawing(tab, ChartOrderMode.RiskShort, price, atTime)));

            if (snapped != null && layout.Main.Rect.Contains(x, y))
            {
                // sobre una línea de indicador: la alerta rápida es sobre esa línea (sigue al nivel, no a un precio fijo)
                var target = snapped;
                items.Add(Item($"Alerta cuando el precio cruce «{target.Label}»", MaterialIconKind.BellPlusOutline, () =>
                {
                    model.Alerts.Add(new ChartAlert { Left = AlertOperand.Price("close", "Precio (cierre)"), Condition = AlertCondition.Crossing, Right = target.Copy(), Frequency = AlertFrequency.OncePerBar });
                    model.Invalidate();
                    Workspace.Save(this);
                    _status($"Alerta creada: el precio cruza «{target.Label}»");
                }));
            }
            else
                items.Add(Item($"Alerta de precio en {ps}", MaterialIconKind.BellPlusOutline, () =>
                {
                    model.Drawings.Add(new ChartDrawing { Kind = DrawingKind.HorizontalLine, Alert = true, ColorArgb = 0xFFF2B53A, LineStyle = LineStyleKind.Dashed, Points = { new ChartPoint(DateTime.UtcNow, (double)price) } });
                    DrawingsTouched(tab);
                }));
            if (acc?.ActiveOrders.Any() == true) items.Add(Item("Cancelar todas las órdenes", MaterialIconKind.CloseCircleOutline, () => _ = AccountActionAsync(tab, a => a.CancelAll(), "Órdenes canceladas")));
            items.Add(new Separator());
        }

        // opciones de los indicadores en ese punto (por ejemplo, unir perfiles de volumen desde un inicio hasta un fin)
        foreach (var slot in model.Indicators.ToList())
        {
            IReadOnlyList<IndicatorMenuItem> extra;
            try
            {
                extra = slot.Indicator.GetMenuItems((int)x, (int)y);
            }
            catch (Exception ex)
            {
                this.LogWarn($"Menú de {slot.Indicator.Name}: {ex.Message}");
                continue;
            }

            if (extra.Count == 0) continue;
            foreach (var mi in extra)
            {
                var run = mi.Run;
                items.Add(Item(mi.Text, mi.Checked ? MaterialIconKind.Check : MaterialIconKind.ChartBellCurve, () =>
                {
                    try
                    {
                        run();
                    }
                    catch (Exception ex)
                    {
                        _status(ex.Message);
                    }

                    model.Invalidate();
                    Workspace.Save(this);
                }));
            }

            items.Add(new Separator());
        }

        items.Add(Item("Indicadores…", MaterialIconKind.FunctionVariant, () => OpenIndicators(tab)));
        items.Add(Item("Editar footprint…", MaterialIconKind.ViewColumnOutline, () => OpenFootprintEditor(tab)));
        items.Add(Item("Configuración del gráfico…", MaterialIconKind.PaletteOutline, () => OpenChartSettings(tab)));
        var strategyMenu = new MenuItem { Header = "Estrategias en el gráfico", Icon = Ui.Icon(MaterialIconKind.RobotOutline, 16) };
        foreach (var i in StrategyMenuItems(tab)) strategyMenu.Items.Add(i);
        items.Add(strategyMenu);
        var templates = new MenuItem { Header = "Plantillas de gráfico", Icon = Ui.Icon(MaterialIconKind.BookmarkMultipleOutline, 16) };
        foreach (var i in ChartTemplateItems(tab)) templates.Items.Add(i);
        items.Add(templates);
        var legend = new MenuItem { Header = "Leyenda del gráfico", Icon = Ui.Icon(MaterialIconKind.FormatListBulleted, 16) };
        void LegendToggle(string text, Func<bool> get, Action<bool> set)
        {
            var mi = new MenuItem { Header = text, Icon = get() ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : null };
            mi.Click += (_, _) =>
            {
                set(!get());
                model.Invalidate();
                Workspace.Save(this);
            };
            legend.Items.Add(mi);
        }

        LegendToggle("Nombre del instrumento", () => model.Settings.ShowLegendTitle, v => model.Settings.ShowLegendTitle = v);
        LegendToggle("Valores de la vela (Ap, Máx, Mín, Cie…)", () => model.Settings.ShowLegendValues, v => model.Settings.ShowLegendValues = v);
        LegendToggle("Nombres de los indicadores", () => model.Settings.ShowIndicatorNames, v => model.Settings.ShowIndicatorNames = v);
        items.Add(legend);
        var marks = new MenuItem { Header = "Marcar mis operaciones", Icon = model.Settings.ShowTradeMarks ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : Ui.Icon(MaterialIconKind.SwapVertical, 16) };
        ToolTip.SetTip(marks, "Triángulos en cada ejecución y una línea de la entrada a la salida de cada operación");
        marks.Click += (_, _) =>
        {
            model.Settings.ShowTradeMarks = !model.Settings.ShowTradeMarks;
            model.Invalidate();
            Workspace.Save(this);
        };
        items.Add(marks);
        var sessionLines = new MenuItem { Header = "Líneas de inicio de sesión (día)", Icon = model.Settings.ShowSessionLines ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : Ui.Icon(MaterialIconKind.ViewColumnOutline, 16) };
        sessionLines.Click += (_, _) =>
        {
            model.Settings.ShowSessionLines = !model.Settings.ShowSessionLines;
            model.Invalidate();
            Workspace.Save(this);
        };
        items.Add(sessionLines);
        var heat = new MenuItem { Header = "Mapa de calor de liquidez (libro)", Icon = model.Settings.ShowLiquidityHeatmap ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : Ui.Icon(MaterialIconKind.Fire, 16) };
        heat.Click += (_, _) =>
        {
            model.Settings.ShowLiquidityHeatmap = !model.Settings.ShowLiquidityHeatmap;
            model.Invalidate();
            Workspace.Save(this);
            if (model.Settings.ShowLiquidityHeatmap && model.Data.Liquidity.Count == 0)
                _status("Mapa de calor: se va pintando con las fotos del libro de órdenes que llegan en vivo (y las guardadas de las últimas horas).");
        };
        items.Add(heat);
        items.Add(Item("Restablecer vista (Alt+R)", MaterialIconKind.Restore, () => model.ResetView()));
        var replay = new MenuItem { Header = "Replay aleatorio (práctica)", Icon = Ui.Icon(MaterialIconKind.Dice5Outline, 16) };
        replay.Items.Add(Item("Al azar, viendo el instrumento y la fecha", MaterialIconKind.PlayCircleOutline, () => _ = OpenRandomReplayAsync(blind: false)));
        replay.Items.Add(Item("A ciegas (sin instrumento ni fecha)", MaterialIconKind.EyeOffOutline, () => _ = OpenRandomReplayAsync(blind: true)));
        if (tab.IsReplay && model.Settings.BlindReplay) replay.Items.Add(Item("Revelar este replay", MaterialIconKind.EyeOutline, () => RevealReplay(tab)));
        items.Add(replay);
        items.Add(Item("Workbench (热力 / 成交 / 流动 / 衍生 / 期权)…", MaterialIconKind.ViewDashboardVariantOutline, () =>
        {
            if (TopLevel.GetTopLevel(this) is TradingHub.App.Windows.MainWindow mw) mw.Navigate("workbench");
            else if (App.Services != null) _ = App.Services.Workbench.StartAsync().ContinueWith(_ => Shell.OpenUrl(App.Services.Workbench.BaseUrl + "/wb/"));
        }));
        items.Add(Item("Escala automática", MaterialIconKind.ArrowExpandVertical, () => { model.Viewport.AutoScale = true; model.Invalidate(); }));
        items.Add(Item("Ir al último precio", MaterialIconKind.PageLast, () => { model.Viewport.ScrollBars = 0; model.Invalidate(); }));
        if (model.FocusTrade != null) items.Add(Item("Quitar el resaltado de la operación", MaterialIconKind.SelectionRemove, () => ClearFocusTrade(tab)));
        if (tab.Window == null) items.Add(Item("Sacar a una ventana aparte", MaterialIconKind.OpenInNew, () => Detach(tab)));
        if (tab.Window == null && tab.Page is { Charts.Count: > 1 })
        {
            bool big = ReferenceEquals(tab.Page.Maximized, tab);
            items.Add(Item(big ? "Volver a mostrar todos los gráficos" : "Agrandar este gráfico", big ? MaterialIconKind.ArrowCollapse : MaterialIconKind.ArrowExpand, () => ToggleMaximize(tab)));
            items.Add(Item("Pasar este gráfico a una pestaña nueva", MaterialIconKind.TabPlus, () => _ = MoveToNewPageAsync(tab)));
        }
        else if (tab.Window is { } window) items.Add(Item("Volver a la ventana principal", MaterialIconKind.DockWindow, () => DockBack(window)));
        var chartMenu = new ContextMenu { ItemsSource = items };
        var highlighted = snapped;
        chartMenu.Closed += (_, _) =>
        {
            // solo la de este menú (al abrir otro, el anterior se cierra después de elegir la línea nueva)
            if (highlighted == null || !ReferenceEquals(model.HighlightedLine, highlighted)) return;
            model.HighlightedLine = null;
            model.Invalidate();
        };
        OpenMenu(chartMenu, tab.View);
    }

    private ContextMenu? _openMenu;

    /// <summary>Abre un menú del gráfico cerrando el anterior (varios clics derechos seguidos dejaban varios menús abiertos).</summary>
    private void OpenMenu(ContextMenu menu, Control target)
    {
        var prev = _openMenu;
        _openMenu = null;
        try
        {
            prev?.Close();
        }
        catch (InvalidOperationException)
        {
            // ya estaba cerrado
        }

        _openMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openMenu, menu)) _openMenu = null;
        };
        menu.Open(target);
    }

    /// <summary>Zona horaria del gráfico (clic en la hora de la esquina): este gráfico o todos.</summary>
    private void ShowTimeZoneMenu(ChartTab tab)
    {
        var model = tab.Model;
        if (model == null) return;
        var menu = new ContextMenu();
        var items = new List<Control>();
        items.Add(new MenuItem { Header = "Zona horaria del gráfico", IsEnabled = false });
        foreach (var mi in TimeZoneItems(model.Settings.TimeZoneId, id => ApplyTimeZone(tab, id, all: false))) items.Add(mi);
        items.Add(new Separator());
        var all = new MenuItem { Header = "Aplicar a todos los gráficos", Icon = Ui.Icon(MaterialIconKind.ViewGridOutline, 16) };
        foreach (var mi in TimeZoneItems(model.Settings.TimeZoneId, id => ApplyTimeZone(tab, id, all: true))) all.Items.Add(mi);
        items.Add(all);
        items.Add(Item("Más zonas horarias (Ajustes)…", MaterialIconKind.CogOutline, () => (TopLevel.GetTopLevel(this) as MainWindow)?.Navigate("settings")));
        menu.ItemsSource = items;
        OpenMenu(menu, tab.View);
    }

    private static readonly (string Id, string Name)[] CommonTimeZones =
    {
        ("", "Hora de esta computadora"), ("UTC", "UTC"), ("Asia/Shanghai", "Shanghái / Pekín (UTC+8)"), ("Asia/Hong_Kong", "Hong Kong (UTC+8)"),
        ("Asia/Singapore", "Singapur (UTC+8)"), ("Asia/Tokyo", "Tokio (UTC+9)"), ("Europe/London", "Londres"), ("Europe/Berlin", "Berlín / Madrid"),
        ("America/New_York", "Nueva York"), ("America/Chicago", "Chicago"), ("America/Argentina/Buenos_Aires", "Buenos Aires (UTC-3)"),
    };

    private static IEnumerable<MenuItem> TimeZoneItems(string? current, Action<string?> pick)
    {
        foreach (var (id, name) in CommonTimeZones)
        {
            if (id != "" && !TimeZoneInfo.TryFindSystemTimeZoneById(id, out _)) continue;
            bool on = (current ?? "") == id;
            var mi = new MenuItem { Header = name, Icon = on ? Ui.Icon(MaterialIconKind.Check, 15, Ui.Accent) : null };
            string? chosen = id == "" ? null : id;
            mi.Click += (_, _) => pick(chosen);
            yield return mi;
        }
    }

    private void ApplyTimeZone(ChartTab tab, string? id, bool all)
    {
        if (all)
        {
            _svc.Settings.TimeZoneId = id;
            _svc.Settings.Save();
            foreach (var t in Tabs)
            {
                if (t.Model == null) continue;
                t.Model.Settings.TimeZoneId = id;
                t.Model.Invalidate();
            }
        }
        else if (tab.Model != null)
        {
            tab.Model.Settings.TimeZoneId = id;
            tab.Model.Invalidate();
        }

        Workspace.Save(this);
    }

    private static MenuItem Item(string header, MaterialIconKind? icon, Action onClick)
    {
        var mi = new MenuItem { Header = header };
        if (icon is { } k) mi.Icon = Ui.Icon(k, 16);
        mi.Click += (_, _) => onClick();
        return mi;
    }

    // ===================================================================== cotización y posición

    private void UpdateQuote(InstrumentData data)
    {
        _toolbar.UpdateQuote();
    }

    /// <summary>
    /// Cuentas para elegir en un gráfico. Si la elegida es de Rithmic y la sesión todavía no la listó
    /// (conectando), igual figura, para que el selector no quede en blanco.
    /// </summary>
    internal List<AccountOption> AccountOptions(ChartTab tab, InstrumentData data)
    {
        var list = _svc.AccountsFor(data).ToList();
        if (tab.AccountId.StartsWith("rithmic|", StringComparison.Ordinal) && list.All(a => a.Id != tab.AccountId))
            list.Add(new AccountOption(tab.AccountId, $"{tab.AccountId.Split('|')[^1]} · Rithmic (conectando…)", false));
        return list;
    }

    internal void UpdatePosition()
    {
        // el Chart Trader activo ya refresca cuenta, posición, órdenes y PnL en Tick (4 Hz)
    }
}
