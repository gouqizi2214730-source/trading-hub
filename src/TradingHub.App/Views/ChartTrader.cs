using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using TradingHub.App.Controls;
using TradingHub.App.Services;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.App.Views;

/// <summary>
/// Chart Trader de cada gráfico (como en ATAS): cuenta, cross trading (mirar un instrumento y ejecutar en
/// otro, p. ej. el mini y el micro), cantidad, botones de mercado/ask/bid, cancelar, revertir, breakeven,
/// cerrar, resultado y stop/objetivo automáticos. Cada gráfico opera solo lo suyo.
/// </summary>
internal sealed class ChartTraderPanel : UserControl
{
    private readonly TradingView _host;
    private ChartTab _chart;
    private readonly ComboBox _account = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _cross = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4) };
    private readonly NumericUpDown _qty = new() { Minimum = 0, Maximum = 1_000_000, FormatString = "0.########", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly WrapPanel _presets = new() { ItemSpacing = 4, LineSpacing = 4 };
    private readonly Button _modeQtyBtn = new() { Content = "Cantidad", MinHeight = 24, Padding = new Thickness(6, 2), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly Button _modeRiskBtn = new() { Content = "Por riesgo", MinHeight = 24, Padding = new Thickness(6, 2), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _qtyBox = new() { Spacing = 6 };
    private readonly StackPanel _riskBox = new() { Spacing = 6, IsVisible = false };
    private readonly Button _riskUnitBtn = new() { Content = "$", MinWidth = 34, MinHeight = 26, Padding = new Thickness(6, 2), FontSize = 12, FontWeight = FontWeight.Bold };
    private readonly NumericUpDown _riskValue = new() { Minimum = 0, Maximum = 10_000_000, Increment = 25, FormatString = "0.##", HorizontalAlignment = HorizontalAlignment.Stretch, NumberFormat = CultureInfo.InvariantCulture.NumberFormat };
    private readonly WrapPanel _riskPresets = new() { ItemSpacing = 4, LineSpacing = 4 };
    private readonly StackPanel _equityRow = new() { Spacing = 4, IsVisible = false };
    private readonly NumericUpDown _equityBox = new() { Minimum = 0, Maximum = 1_000_000_000, Increment = 500, FormatString = "0.##", HorizontalAlignment = HorizontalAlignment.Stretch, NumberFormat = CultureInfo.InvariantCulture.NumberFormat };
    private readonly TextBlock _equityHint = new() { Classes = { "faint", "small" }, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _riskSummary = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _pnl = new() { FontSize = 18, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _position = new() { Classes = { "muted", "small" }, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    // alto fijo (un renglón; el texto entero en el tooltip): que cambie con el precio nunca corre los botones de abajo
    private readonly TextBlock _target = new() { FontSize = 11, Height = 16, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.Accent };
    private readonly TextBlock _buyAsk = new() { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 };
    private readonly TextBlock _sellAsk = new() { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 };
    private readonly TextBlock _buyBid = new() { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 };
    private readonly TextBlock _sellBid = new() { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 };
    private readonly ToggleSwitch _brackets = new() { OnContent = "", OffContent = "", MinWidth = 0, Padding = new Thickness(0) };
    private readonly NumericUpDown _sl = new() { Minimum = 0, Maximum = 100000, Increment = 1, FormatString = "0", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _targets = new() { Spacing = 6 };
    private readonly StackPanel _bracketBox = new() { Spacing = 8 };
    private readonly CheckBox _be = new() { Content = "Breakeven al TP1", FontSize = 11.5 };
    private readonly TextBlock _chartLabel = new() { Classes = { "faint", "small" }, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly bool _docked;
    private string _templateSig = "";
    private readonly Border _expanded = new();
    private readonly Border _collapsed = new();
    private readonly TextBlock _realWarning = new() { Text = "CUENTA REAL", Foreground = Brushes.OrangeRed, FontWeight = FontWeight.Bold, FontSize = 11, IsVisible = false };
    private readonly TextBlock _accountHint = new() { FontSize = 11, Height = 16, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.Warn, IsVisible = false };
    private string _settingsKey = "";
    private string? _lastCrossSymbol = "\0";
    private decimal _lastBestAsk = decimal.MinValue;
    private decimal _lastBestBid = decimal.MinValue;
    private bool _syncing;

    /// <param name="docked">En el panel de la derecha (junto al DOM): siempre abierto y del ancho del panel.</param>
    public ChartTraderPanel(TradingView host, ChartTab chart, bool docked = false)
    {
        _host = host;
        _chart = chart;
        _docked = docked;
        _expanded.Child = Build();
        if (!docked)
        {
            _expanded.Width = 214;
            _expanded.Background = Ui.Bg1;
            _expanded.BorderBrush = Ui.Line;
            _expanded.BorderThickness = new Thickness(1, 0, 0, 0);
        }

        var open = new Button { Content = Ui.Icon(MaterialIconKind.ChevronLeft, 14), Padding = new Thickness(0), MinHeight = 0, Width = 14, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(open, "Mostrar el Chart Trader de este gráfico");
        open.Click += (_, _) => _host.SetTraderVisible(_chart, true);
        _collapsed.Child = open;
        _collapsed.Background = Ui.Bg1;
        _collapsed.BorderBrush = Ui.Line;
        _collapsed.BorderThickness = new Thickness(1, 0, 0, 0);
        Content = new Panel { Children = { _expanded, _collapsed } };
        ApplyVisible();
    }

    /// <summary>Gráfico al que opera este panel.</summary>
    public ChartTab Chart => _chart;

    /// <summary>Cambia el gráfico al que opera este panel (panel acoplado: evita recrear controles al cambiar pestaña).</summary>
    public void Bind(ChartTab chart)
    {
        if (ReferenceEquals(_chart, chart)) return;
        _chart = chart;
        _settingsKey = "";
        _lastCrossSymbol = "\0";
        _lastBestAsk = decimal.MinValue;
        _lastBestBid = decimal.MinValue;
    }

    public void ApplyVisible()
    {
        _expanded.IsVisible = _docked || _chart.TraderVisible;
        _collapsed.IsVisible = !_docked && !_chart.TraderVisible;
    }

    private Control Build()
    {
        var close = Ui.IconButton(MaterialIconKind.ChevronRight, "Ocultar el Chart Trader de este gráfico", () => _host.SetTraderVisible(_chart, false), 15);
        var head = new DockPanel { Margin = new Thickness(10, 8, 4, 4) };
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new TextBlock { Text = "CHART TRADER", Classes = { "h3" }, VerticalAlignment = VerticalAlignment.Center });

        _account.SelectionChanged += (_, _) =>
        {
            if (_syncing || _account.SelectedItem is not ComboBoxItem { Tag: AccountOption a } || a.Id == _chart.AccountId) return;
            var target = _chart;
            // después de que el selector termine de cerrarse (cambiarlo adentro de su propio evento lo dejaba trabado)
            Dispatcher.UIThread.Post(() => _host.SetChartAccount(target, a.Id));
        };
        _cross.Click += (_, _) => ShowCrossPicker();
        ToolTip.SetTip(_cross, "Cross trading: mirás este gráfico y las órdenes van a otro instrumento (por ejemplo, mirás el ES y ejecutás en el MES)");
        _qty.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _chart.Quantity = Math.Max(0, _qty.Value ?? 0);
            _host.OnChartQuantityChanged(_chart);
        };

        _modeQtyBtn.Click += (_, _) => SetRiskSizingEnabled(false);
        _modeRiskBtn.Click += (_, _) => SetRiskSizingEnabled(true);
        ToolTip.SetTip(_modeRiskBtn, "Calcula la cantidad automáticamente según el riesgo máximo y el SL en ticks (以损定仓)");
        _riskUnitBtn.Click += (_, _) =>
        {
            _chart.RiskMode = _chart.RiskMode == RiskSizingMode.FixedAmount ? RiskSizingMode.PercentOfEquity : RiskSizingMode.FixedAmount;
            _host.RefreshRiskSizingQuantity(_chart, saveWorkspace: true);
        };
        ToolTip.SetTip(_riskUnitBtn, "Alternar entre monto fijo ($) y porcentaje del capital (%)");
        _riskValue.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            decimal v = Math.Max(0, _riskValue.Value ?? 0);
            if (_chart.RiskMode == RiskSizingMode.FixedAmount) _chart.RiskAmount = v;
            else _chart.RiskPercent = Math.Min(100m, v);
            _host.RefreshRiskSizingQuantity(_chart, saveWorkspace: true);
        };
        _equityBox.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _chart.RiskEquityOverride = Math.Max(0, _equityBox.Value ?? 0);
            _host.RefreshRiskSizingQuantity(_chart, saveWorkspace: true);
        };

        var sizeSwitch = Pairs((_modeQtyBtn, _modeRiskBtn));
        _qtyBox.Children.Add(_qty);
        _qtyBox.Children.Add(_presets);

        var riskInputGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,*") };
        riskInputGrid.Children.Add(_riskUnitBtn);
        Grid.SetColumn(_riskValue, 2);
        riskInputGrid.Children.Add(_riskValue);
        _equityRow.Children.Add(Label("Capital (0 = auto)"));
        _equityRow.Children.Add(_equityBox);
        _equityRow.Children.Add(_equityHint);
        _riskBox.Children.Add(riskInputGrid);
        _riskBox.Children.Add(_riskPresets);
        _riskBox.Children.Add(_equityRow);
        _riskBox.Children.Add(_riskSummary);

        Button Trade(string text, TextBlock? sub, string cls, string tip, Action onClick)
        {
            var b = new Button { MinHeight = sub != null ? 40 : 30, Padding = new Thickness(2, 3), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (cls.Length > 0) b.Classes.Add(cls);
            b.Content = sub != null
                ? Ui.V(0, new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center }, sub)
                : new TextBlock { Text = text, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => onClick();
            return b;
        }

        decimal? Q() => _chart.RiskSizingEnabled ? null : (_chart.Quantity > 0 ? _chart.Quantity : 0);
        var grid = Pairs(
            (Trade("Comprar MKT", null, "buy", "Compra a mercado", () => _ = _host.TradeAsync(_chart, OrderTypes.Market, OrderDirections.Buy, 0, Q())),
             Trade("Vender MKT", null, "sell", "Venta a mercado", () => _ = _host.TradeAsync(_chart, OrderTypes.Market, OrderDirections.Sell, 0, Q()))),
            (Trade("Comprar Ask", _buyAsk, "buy-soft", "Compra límite en el ask (se llena enseguida, con precio tope)", () => AtBook(OrderDirections.Buy, ask: true)),
             Trade("Vender Ask", _sellAsk, "sell-soft", "Venta límite en el ask (espera en la oferta)", () => AtBook(OrderDirections.Sell, ask: true))),
            (Trade("Comprar Bid", _buyBid, "buy-soft", "Compra límite en el bid (espera en la demanda)", () => AtBook(OrderDirections.Buy, ask: false)),
             Trade("Vender Bid", _sellBid, "sell-soft", "Venta límite en el bid (se llena enseguida, con precio tope)", () => AtBook(OrderDirections.Sell, ask: false))),
            (Trade("Canc. compras", null, "", "Cancela las órdenes de compra", () => CancelSide(OrderDirections.Buy)),
             Trade("Canc. ventas", null, "", "Cancela las órdenes de venta", () => CancelSide(OrderDirections.Sell))),
            (Trade("Cancelar todo", null, "", "Cancela todas las órdenes", () => _ = _host.AccountActionAsync(_chart, a => a.CancelAll(), "Órdenes canceladas")),
             Trade("Revertir", null, "", "Da vuelta la posición", () => _ = _host.AccountActionAsync(_chart, a => a.Reverse(), "Posición revertida"))));
        var be = Trade("Breakeven", null, "", "Mueve el stop al precio de entrada", () => _ = _host.BracketActionAsync(_chart, b => b.MoveStopToBreakeven(), "Mover el stop a breakeven"));
        // parciales: cierran una parte a mercado; el stop y los objetivos se ajustan solos
        var partials = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,4,*,4,*") };
        partials.Children.Add(new TextBlock { Text = "Cerrar", Classes = { "muted", "small" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        int col = 1;
        foreach (var pct in new[] { 25, 50, 75 })
        {
            decimal f = pct / 100m;
            var b = Trade($"{pct}%", null, "", $"Cierra el {pct}% de la posición a mercado (el stop y los objetivos se ajustan)", () => _ = _host.BracketActionAsync(_chart, br => br.ClosePartial(f), $"Cerrar el {pct}% de la posición"));
            b.MinHeight = 26;
            Grid.SetColumn(b, col);
            partials.Children.Add(b);
            col += 2;
        }
        var flat = Trade("Cerrar posición", null, "primary", "Cierra toda la posición a mercado y cancela las órdenes", () => _ = _host.AccountActionAsync(_chart, a => a.Flatten(), "Posición cerrada"));

        // stop y objetivo automáticos (plantilla del instrumento donde se ejecuta)
        _brackets.IsCheckedChanged += (_, _) => EditTemplate(t => t.Enabled = _brackets.IsChecked == true);
        _sl.ValueChanged += (_, _) => EditTemplate(t => t.StopTicks = (int)(_sl.Value ?? 0));
        _be.IsCheckedChanged += (_, _) => EditTemplate(t => t.BreakevenAfterFirstTarget = _be.IsChecked == true);
        var slHead = new DockPanel();
        DockPanel.SetDock(_brackets, Dock.Right);
        slHead.Children.Add(_brackets);
        slHead.Children.Add(new TextBlock { Text = "SL / TP automáticos", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        ToolTip.SetTip(slHead, "Al entrar se ponen solos el stop y el objetivo (en ticks desde la entrada), en OCO");
        Control TicksRow(string label, IBrush color, NumericUpDown box)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto") };
            g.Children.Add(new TextBlock { Text = label, Foreground = color, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            var unit = new TextBlock { Text = "ticks", Classes = { "faint", "small" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            Grid.SetColumn(unit, 2);
            g.Children.Add(unit);
            return g;
        }

        var slRow = TicksRow("SL", Ui.Down, _sl);
        var addTarget = new Button { Content = "+ objetivo", Padding = new Thickness(6, 2), MinHeight = 24, FontSize = 11 };
        ToolTip.SetTip(addTarget, "Hasta 3 objetivos parciales: cada uno cierra un % de la posición");
        addTarget.Click += (_, _) => EditTemplate(t =>
        {
            if (t.Targets.Count >= 3) return;
            if (t.Targets.Count == 0) t.Targets.Add(new BracketTarget { Ticks = Math.Max(1, t.StopTicks * 2), Percent = 100 });
            else t.Targets.Add(new BracketTarget { Ticks = Math.Max(1, t.Targets.Max(x => x.Ticks) * 2) });
            Rebalance(t);
        }, reload: true);
        var apply = new Button { Content = "Aplicar a la posición", Padding = new Thickness(6, 2), MinHeight = 24, FontSize = 11 };
        ToolTip.SetTip(apply, "Reemplaza el stop y los objetivos de la posición abierta por estos");
        apply.Click += (_, _) => _ = _host.BracketActionAsync(_chart, b => b.ApplyTemplate(), "Poner el stop y los objetivos a la posición");
        _bracketBox.Children.Add(slHead);
        _bracketBox.Children.Add(slRow);
        _bracketBox.Children.Add(_targets);
        _bracketBox.Children.Add(Ui.H(6, addTarget, apply));
        _bracketBox.Children.Add(_be);

        var riskChartRow = Pairs(
            (Trade("Largo por riesgo", null, "buy-soft", "Coloca en el gráfico una caja interactiva de Largo por riesgo (ajustá SL/TP y ejecutá)", () => _host.SetChartOrderMode(_chart, TradingHub.Charting.Rendering.ChartOrderMode.RiskLong)),
             Trade("Corto por riesgo", null, "sell-soft", "Coloca en el gráfico una caja interactiva de Corto por riesgo (ajustá SL/TP y ejecutá)", () => _host.SetChartOrderMode(_chart, TradingHub.Charting.Rendering.ChartOrderMode.RiskShort))));

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(10, 0, 10, 12) };
        if (_docked) body.Children.Add(_chartLabel);
        body.Children.Add(Label("Cuenta"));
        body.Children.Add(_account);
        body.Children.Add(_realWarning);
        body.Children.Add(_accountHint);
        body.Children.Add(Label("Cross trading"));
        body.Children.Add(_cross);
        body.Children.Add(_target);
        body.Children.Add(Label("Tamaño de posición"));
        body.Children.Add(sizeSwitch);
        body.Children.Add(_qtyBox);
        body.Children.Add(_riskBox);
        body.Children.Add(riskChartRow);
        body.Children.Add(grid);
        body.Children.Add(be);
        body.Children.Add(partials);
        body.Children.Add(flat);
        body.Children.Add(new Border { Height = 1, Background = Ui.Line, Margin = new Thickness(0, 2) });
        body.Children.Add(_pnl);
        body.Children.Add(_position);
        body.Children.Add(new Border { Height = 1, Background = Ui.Line, Margin = new Thickness(0, 2) });
        body.Children.Add(_bracketBox);

        var root = new DockPanel();
        if (!_docked)
        {
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);
        }

        root.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        return root;
    }

    private static TextBlock Label(string text) => new() { Text = text, Classes = { "muted", "small" }, Margin = new Thickness(0, 2, 0, -4) };

    /// <summary>Botones de a dos columnas (como en ATAS).</summary>
    private static Grid Pairs(params (Control Left, Control Right)[] rows)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*"), RowSpacing = 6 };
        for (int i = 0; i < rows.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(rows[i].Left, i);
            Grid.SetRow(rows[i].Right, i);
            Grid.SetColumn(rows[i].Right, 2);
            g.Children.Add(rows[i].Left);
            g.Children.Add(rows[i].Right);
        }

        return g;
    }

    private void AtBook(OrderDirections dir, bool ask)
    {
        var data = _host.TradeData(_chart);
        if (data == null) return;
        decimal price = ask ? data.BestAsk : data.BestBid;
        if (price <= 0) price = data.LastPrice;
        if (price <= 0)
        {
            _host.SetStatus("Todavía no hay precio del libro para esa orden");
            return;
        }

        _ = _host.TradeAsync(_chart, OrderTypes.Limit, dir, price, _chart.RiskSizingEnabled ? null : _chart.Quantity);
    }

    private void CancelSide(OrderDirections dir) =>
        _ = _host.AccountActionAsync(_chart, a =>
        {
            foreach (var o in a.ActiveOrders.Where(o => o.Direction == dir).ToList()) a.Cancel(o);
        }, dir == OrderDirections.Buy ? "Órdenes de compra canceladas" : "Órdenes de venta canceladas");

    private BracketTemplate? CurrentTemplate() => _host.TradeData(_chart) is { } data ? _host.Services.Settings.BracketTemplateFor(data.Instrument.Key) : null;

    private void EditTemplate(Action<BracketTemplate> edit, bool reload = false)
    {
        if (_syncing || CurrentTemplate() is not { } t) return;
        edit(t);
        _host.Services.Settings.Save();
        _templateSig = Sig(t);
        if (reload) LoadTemplate(t);
        if (_chart.RiskSizingEnabled) _host.RefreshRiskSizingQuantity(_chart);
    }

    private void SetRiskSizingEnabled(bool enabled)
    {
        if (_chart.RiskSizingEnabled == enabled) return;
        _chart.RiskSizingEnabled = enabled;
        if (enabled && CurrentTemplate() is { } t)
        {
            bool changed = false;
            if (t.StopTicks <= 0)
            {
                t.StopTicks = 20;
                changed = true;
            }

            if (!t.Enabled)
            {
                t.Enabled = true;
                changed = true;
            }

            if (changed)
            {
                _host.Services.Settings.Save();
                LoadTemplate(t);
            }
        }

        _host.RefreshRiskSizingQuantity(_chart, saveWorkspace: true);
    }

    private RiskSizingMode? _lastRiskPresetMode;

    public void SyncRiskUi()
    {
        bool riskOn = _chart.RiskSizingEnabled;
        _qtyBox.IsVisible = !riskOn;
        _riskBox.IsVisible = riskOn;
        _modeQtyBtn.Classes.Set("primary", !riskOn);
        _modeRiskBtn.Classes.Set("primary", riskOn);

        bool byAmount = _chart.RiskMode == RiskSizingMode.FixedAmount;
        _riskUnitBtn.Content = byAmount ? "$" : "%";
        _equityRow.IsVisible = !byAmount;

        if (_lastRiskPresetMode != _chart.RiskMode)
        {
            _lastRiskPresetMode = _chart.RiskMode;
            _riskPresets.Children.Clear();
            decimal[] values = byAmount ? new[] { 25m, 50m, 100m, 250m } : new[] { 0.5m, 1m, 2m, 3m };
            foreach (var v in values)
            {
                decimal val = v;
                var b = new Button
                {
                    Content = byAmount ? $"${val:0.##}" : $"{val:0.##}%",
                    Padding = new Thickness(6, 2),
                    MinHeight = 22,
                    FontSize = 11,
                };
                b.Click += (_, _) => _riskValue.Value = val;
                _riskPresets.Children.Add(b);
            }
        }

        _syncing = true;
        _riskValue.Increment = byAmount ? 25m : 0.25m;
        _riskValue.Maximum = byAmount ? 10_000_000m : 100m;
        _riskValue.Value = byAmount ? _chart.RiskAmount : _chart.RiskPercent;
        _equityBox.Value = _chart.RiskEquityOverride;
        _syncing = false;

        if (!byAmount)
        {
            decimal eq = _host.EffectiveAccountEquity(_chart);
            _equityHint.Text = _chart.RiskEquityOverride > 0
                ? $"Capital manual: {eq.ToString("0.##", CultureInfo.InvariantCulture)}"
                : $"Capital cuenta: {eq.ToString("0.##", CultureInfo.InvariantCulture)}";
        }

        if (riskOn)
        {
            var res = _host.ComputeRiskSizingForTemplate(_chart);
            var inv = CultureInfo.InvariantCulture;
            if (res.IsValid)
            {
                string rr = res.RiskRewardRatio is > 0 ? $" · 1:{res.RiskRewardRatio.Value.ToString("0.00", inv)}" : "";
                _riskSummary.Text = $"Cant: {res.Quantity.ToString("0.########", inv)} · Riesgo {res.ActualRisk.ToString("0.##", inv)} · SL {res.StopDistanceTicks}t{rr}";
                _riskSummary.Foreground = Ui.Accent;
            }
            else
            {
                _riskSummary.Text = res.Error ?? "Configurá el SL para calcular la cantidad.";
                _riskSummary.Foreground = Ui.Warn;
            }
        }
    }

    private static string Sig(BracketTemplate t) =>
        $"{t.Enabled}|{t.StopTicks}|{t.BreakevenAfterFirstTarget}|{string.Join(",", t.Targets.Select(x => x.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + x.Percent.ToString(CultureInfo.InvariantCulture)))}";

    /// <summary>Reparte el 100% entre los objetivos (el último se lleva el resto).</summary>
    private static void Rebalance(BracketTemplate t)
    {
        if (t.Targets.Count == 0) return;
        decimal each = Math.Floor(100m / t.Targets.Count);
        for (int i = 0; i < t.Targets.Count; i++) t.Targets[i].Percent = i == t.Targets.Count - 1 ? 100 - each * (t.Targets.Count - 1) : each;
    }

    /// <summary>Muestra la plantilla de stop y objetivos (la misma en el panel del gráfico y en el de la derecha).</summary>
    private void LoadTemplate(BracketTemplate t)
    {
        _syncing = true;
        _brackets.IsChecked = t.Enabled;
        _sl.Value = t.StopTicks;
        _be.IsChecked = t.BreakevenAfterFirstTarget;
        _targets.Children.Clear();
        int n = Math.Max(1, t.Targets.Count);
        for (int i = 0; i < n; i++)
        {
            int index = i;
            var target = i < t.Targets.Count ? t.Targets[i] : null;
            var ticks = new NumericUpDown { Minimum = 0, Maximum = 100000, Increment = 1, FormatString = "0", Value = target?.Ticks ?? 0, HorizontalAlignment = HorizontalAlignment.Stretch, NumberFormat = CultureInfo.InvariantCulture.NumberFormat };
            ticks.ValueChanged += (_, _) => EditTemplate(tt =>
            {
                int v = (int)(ticks.Value ?? 0);
                if (index < tt.Targets.Count)
                {
                    if (v <= 0 && tt.Targets.Count == 1) tt.Targets.Clear(); // 0 = sin objetivo
                    else tt.Targets[index].Ticks = Math.Max(1, v);
                }
                else if (v > 0) tt.Targets.Add(new BracketTarget { Ticks = v, Percent = 100 });
            });
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions(n > 1 ? "30,*,4,46,2,20" : "30,*,Auto") };
            g.Children.Add(new TextBlock { Text = n > 1 ? $"TP{i + 1}" : "TP", Foreground = Ui.Up, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(ticks, 1);
            g.Children.Add(ticks);
            if (n > 1)
            {
                var pct = new NumericUpDown { Minimum = 1, Maximum = 100, Increment = 5, FormatString = "0", Value = target?.Percent ?? 100, ShowButtonSpinner = false, NumberFormat = CultureInfo.InvariantCulture.NumberFormat };
                ToolTip.SetTip(pct, "% de la posición que cierra este objetivo");
                pct.ValueChanged += (_, _) => EditTemplate(tt =>
                {
                    if (index < tt.Targets.Count) tt.Targets[index].Percent = pct.Value ?? 100;
                });
                Grid.SetColumn(pct, 3);
                g.Children.Add(pct);
                var remove = new Button { Content = "×", Padding = new Thickness(0), MinHeight = 0, Width = 20, Height = 24, FontSize = 13, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
                ToolTip.SetTip(remove, "Quitar este objetivo");
                remove.Click += (_, _) => EditTemplate(tt =>
                {
                    if (index < tt.Targets.Count) tt.Targets.RemoveAt(index);
                    Rebalance(tt);
                }, reload: true);
                Grid.SetColumn(remove, 5);
                g.Children.Add(remove);
            }
            else
            {
                var unit = new TextBlock { Text = "ticks", Classes = { "faint", "small" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
                Grid.SetColumn(unit, 2);
                g.Children.Add(unit);
            }

            _targets.Children.Add(g);
        }

        _templateSig = Sig(t);
        _syncing = false;
    }

    // ------------------------------------------------------------------ cross trading

    private async void ShowCrossPicker()
    {
        var chart = _chart;
        var list = new ListBox { MaxHeight = 320, Width = 260 };
        var search = new TextBox { Watermark = "Buscar instrumento (MES, MNQ, BTCUSDC…)" };
        var flyout = new Flyout { Placement = PlacementMode.LeftEdgeAlignedTop };
        var none = new ListBoxItem { Content = $"Ninguno · ejecutar en {chart.Symbol}", Tag = "" };
        IReadOnlyList<Instrument> instruments = Array.Empty<Instrument>();
        try
        {
            instruments = await InstrumentPicker.InstrumentsAsync(_host.Services, chart.FeedId);
        }
        catch (Exception ex)
        {
            _host.SetStatus("No pude traer los instrumentos: " + ex.Message);
        }

        void Fill()
        {
            var q = (search.Text ?? "").Trim();
            list.Items.Clear();
            list.Items.Add(none);
            // primero los "hermanos" del instrumento (mismo subyacente: ES ↔ MES, NQ ↔ MNQ, BTC…)
            var root = Root(chart.Symbol);
            foreach (var i in instruments
                         .Where(i => !i.Symbol.Equals(chart.Symbol, StringComparison.OrdinalIgnoreCase))
                         .Where(i => q.Length == 0 || i.Symbol.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(i => Root(i.Symbol) == root ? 0 : 1)
                         .Take(200))
            {
                list.Items.Add(new ListBoxItem
                {
                    Tag = i.Symbol,
                    Content = Ui.V(0, new TextBlock { Text = i.Symbol, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = i.Description, Classes = { "faint", "small" } }),
                });
            }
        }

        search.TextChanged += (_, _) => Fill();
        list.SelectionChanged += async (_, _) =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: string symbol }) return;
            flyout.Hide();
            await _host.SetCrossTradingAsync(chart, symbol.Length == 0 ? null : symbol);
        };
        Fill();
        flyout.Content = Ui.V(8, Ui.H3("Ejecutar en"), search, list, Ui.Faint("Las órdenes, el stop y los objetivos de este gráfico van al instrumento elegido; los precios se mandan tal cual (ideal para mini y micro).")).Also(v =>
        {
            v.Margin = new Thickness(12);
            v.Width = 280;
        });
        flyout.ShowAt(_cross);
        search.Focus();
    }

    /// <summary>Subyacente aproximado para ordenar sugerencias (MESZ6 → ES, MNQ → NQ, BTCUSDC → BTC).</summary>
    private static string Root(string symbol)
    {
        var s = symbol.ToUpperInvariant();
        if (s.StartsWith('M') && s.Length > 2 && char.IsLetter(s[1]) && char.IsLetter(s[2])) s = s[1..];
        foreach (var quote in new[] { "USDT", "USDC", "BUSD", "USD" })
            if (s.EndsWith(quote, StringComparison.Ordinal) && s.Length > quote.Length) return s[..^quote.Length];
        return s.Length > 2 ? s[..2] : s;
    }

    // ------------------------------------------------------------------ refresco

    /// <summary>Vuelve a armar cuentas, cantidades sugeridas y plantilla (cambió el instrumento o la cuenta).</summary>
    public void Rebind()
    {
        _settingsKey = "";
        Refresh();
    }

    public void SyncQuantity()
    {
        _syncing = true;
        _qty.Value = _chart.Quantity;
        _syncing = false;
    }

    /// <summary>Se llama unas veces por segundo: posición, resultado y precios del libro.</summary>
    public void Refresh()
    {
        var model = _chart.Model;
        if (model == null || !_expanded.IsVisible) return;
        var data = model.Data;
        var tradeData = _host.TradeData(_chart) ?? data;
        var inst = tradeData.Instrument;

        // cuentas: la lista se rehace solo si cambió y la elegida se marca sin tocar las demás
        var accounts = _host.AccountOptions(_chart, data);
        _syncing = true;
        Ui.SyncAccounts(_account, accounts, _chart.AccountId);
        _syncing = false;
        ToolTip.SetTip(_account, (_account.SelectedItem as ComboBoxItem)?.Content as string); // el nombre entero (el panel es angosto)
        _realWarning.IsVisible = accounts.FirstOrDefault(a => a.Id == _chart.AccountId)?.IsReal == true;

        // cantidades y stop/objetivo del instrumento (solo si cambió el instrumento o la cuenta)
        string key = inst.Key + "#" + _chart.AccountId;
        if (key != _settingsKey)
        {
            _settingsKey = key;
            _lastBestAsk = decimal.MinValue;
            _lastBestBid = decimal.MinValue;
            _syncing = true;
            decimal step = inst.VolumeStep > 0 ? inst.VolumeStep : 1;
            decimal[] presets = step >= 1 ? new[] { 1m, 2m, 5m, 10m } : new[] { step, step * 10, step * 100, step * 1000 };
            _presets.Children.Clear();
            foreach (var v in presets)
            {
                var b = new Button { Content = v.ToString("0.####", CultureInfo.InvariantCulture), Padding = new Thickness(7, 2), MinHeight = 22, FontSize = 11 };
                b.Click += (_, _) => _qty.Value = v;
                _presets.Children.Add(b);
            }

            _qty.Increment = step;
            if (_chart.Quantity <= 0) _chart.Quantity = presets[0];
            _qty.Value = _chart.Quantity;
            _syncing = false;
            LoadTemplate(_host.Services.Settings.BracketTemplateFor(inst.Key));
            _host.RefreshRiskSizingQuantity(_chart);
        }
        else if (!_bracketBox.IsKeyboardFocusWithin && Sig(_host.Services.Settings.BracketTemplateFor(inst.Key)) != _templateSig)
        {
            // la cambió el otro panel (el del gráfico o el de la derecha)
            LoadTemplate(_host.Services.Settings.BracketTemplateFor(inst.Key));
            if (_chart.RiskSizingEnabled) _host.RefreshRiskSizingQuantity(_chart);
        }
        else if (_chart.RiskSizingEnabled)
        {
            _host.RefreshRiskSizingQuantity(_chart);
        }

        SyncRiskUi();

        if (_docked)
        {
            string lbl = $"Opera en el gráfico activo: {_chart.Symbol} · {model.Period.DisplayName}";
            if (_chartLabel.Text != lbl) _chartLabel.Text = lbl;
        }

        // cuentas de Rithmic: si todavía no aparecen, se dice por qué (conectando, rechazo…). En los gráficos de Rithmic el
        // renglón queda reservado aunque esté vacío: que el aviso aparezca o se vaya nunca corre los botones de abajo
        bool isRithmicFeed = _host.Services.Connections.Enabled.Any(x => x.IsRithmic && x.MarketDataId == data.Instrument.FeedId);
        _accountHint.IsVisible = isRithmicFeed;
        if (isRithmicFeed)
        {
            var rithmic = _host.Services.RithmicStatusFor(data) ?? "";
            if (_accountHint.Text != rithmic)
            {
                _accountHint.Text = rithmic;
                ToolTip.SetTip(_accountHint, rithmic.Length > 0 ? rithmic : null);
            }
        }

        if (_lastCrossSymbol != _chart.CrossSymbol)
        {
            _lastCrossSymbol = _chart.CrossSymbol;
            _cross.Content = _chart.CrossSymbol is { } cs
                ? Ui.H(6, Ui.Icon(MaterialIconKind.SwapHorizontal, 14, Ui.Accent), new TextBlock { Text = cs, FontWeight = FontWeight.SemiBold })
                : Ui.H(6, Ui.Icon(MaterialIconKind.SwapHorizontal, 14, Ui.Text2), new TextBlock { Text = "Ninguno", Classes = { "muted" } });
        }
        if (_chart.CrossSymbol != null)
        {
            decimal a = data.LastPrice, b = tradeData.LastPrice;
            bool far = a > 0 && b > 0 && Math.Abs(a - b) / a > 0.001m;
            _target.Text = $"Mirás {_chart.Symbol}, ejecuta en {_chart.CrossSymbol}" + (far ? $" · ojo: precios distintos ({inst.FormatPrice(b)})" : "");
            ToolTip.SetTip(_target, _target.Text);
            _target.Foreground = far ? Ui.Warn : Ui.Accent;
            _target.IsVisible = true;
        }
        else
        {
            _target.IsVisible = false;
        }

        decimal askPx = tradeData.BestAsk, bidPx = tradeData.BestBid;
        if (askPx != _lastBestAsk)
        {
            _lastBestAsk = askPx;
            string sAsk = askPx > 0 ? inst.FormatPrice(askPx) : "—";
            _buyAsk.Text = sAsk;
            _sellAsk.Text = sAsk;
        }
        if (bidPx != _lastBestBid)
        {
            _lastBestBid = bidPx;
            string sBid = bidPx > 0 ? inst.FormatPrice(bidPx) : "—";
            _buyBid.Text = sBid;
            _sellBid.Text = sBid;
        }

        var acc = _host.AccountOf(_chart);
        var pos = acc?.Position;
        if (pos == null || pos.IsFlat)
        {
            decimal realized = Math.Round(pos?.RealizedPnL ?? 0, 2);
            _pnl.Text = realized != 0 ? $"{realized:+0.00;-0.00}" : "Sin posición";
            _pnl.Foreground = realized > 0 ? Ui.Up : realized < 0 ? Ui.Down : Ui.Text1;
            _pnl.FontSize = realized != 0 ? 18 : 13;
            int orders = acc?.ActiveOrders.Count() ?? 0;
            _position.Text = (realized != 0 ? "Plana · resultado del día" : "Plana") + (orders > 0 ? $" · {orders} orden(es)" : "");
        }
        else
        {
            _pnl.Text = $"{pos.UnrealizedPnL:+0.00;-0.00;0.00}";
            _pnl.Foreground = pos.UnrealizedPnL >= 0 ? Ui.Up : Ui.Down;
            _pnl.FontSize = 18;
            int orders = acc!.ActiveOrders.Count();
            _position.Text = $"{(pos.Volume > 0 ? "LARGO" : "CORTO")} {Math.Abs(pos.Volume).ToString("0.########", CultureInfo.InvariantCulture)} @ {inst.FormatPrice(pos.AveragePrice)}" + (orders > 0 ? $" · {orders} orden(es)" : "");
        }
    }
}
