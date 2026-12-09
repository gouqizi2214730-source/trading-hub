using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using TradingHub.Common.Logging;
using TradingHub.Data;
using TradingHub.Indicators;
using TradingHub.Market;
using TradingHub.Trading;
using TradingHub.Trading.Statistics;
using IndicatorCandle = TradingHub.Indicators.IndicatorCandle;

namespace TradingHub.Charting;

/// <summary>Un indicador agregado al gráfico.</summary>
public sealed class IndicatorSlot
{
    internal IndicatorSlot(Indicator indicator)
    {
        Indicator = indicator;
        var t = indicator.GetType();
        WantsTrades = Overrides(t, "OnNewTrade") || Overrides(t, "OnNewTrades");
        WantsDepth = Overrides(t, "MarketDepthChanged") || Overrides(t, "MarketDepthsChanged");
        WantsBestBidAsk = Overrides(t, "OnBestBidAskChanged");
        WantsMyTrades = Overrides(t, "OnNewMyTrade");
    }

    public Indicator Indicator { get; }
    public SubPanel? Panel { get; internal set; }
    public bool Visible { get; set; } = true;
    public string? Error { get; internal set; }

    /// <summary>Las líneas que el indicador dibujó en el gráfico de precio la última vez que se dibujó (para las alertas).</summary>
    public IReadOnlyList<DrawnLine> DrawnLines { get; internal set; } = Array.Empty<DrawnLine>();

    /// <summary>Cambia con cada captura de <see cref="DrawnLines"/>.</summary>
    internal int DrawnGeneration;

    /// <summary>StaticVersion en la que se capturaron <see cref="DrawnLines"/> por última vez.</summary>
    internal long CapturedStaticVersion = -1;

    internal bool NeedsRecalc = true;
    internal bool Initialized;
    internal bool WantsTrades, WantsDepth, WantsBestBidAsk, WantsMyTrades;
    internal bool WantsCumulative;
    internal List<CumulativeTradesRequest> PendingCumulative { get; } = new();

    private static bool Overrides(Type t, string method)
    {
        for (var c = t; c != null && c != typeof(Indicator); c = c.BaseType)
        {
            if (c.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly).Any(m => m.Name == method))
                return true;
        }

        return false;
    }

    public override string ToString() => Indicator.Name;
}

/// <summary>Panel de indicadores debajo del gráfico de precio.</summary>
public sealed class SubPanel
{
    public List<IndicatorSlot> Slots { get; } = new();
    public double HeightRatio { get; set; } = 0.2;
}

public sealed record AlertInfo(DateTime Time, string Instrument, string Message, string SoundFile, Color Background, Color Foreground, string Source);

/// <summary>Una entrada o salida de una estrategia puesta en el gráfico.</summary>
public readonly record struct StrategySignal(DateTime Time, decimal Price, bool Buy, bool Entry, string Label);

/// <summary>
/// Una estrategia puesta en el gráfico como un indicador: marca dónde entra y dónde sale (lo histórico y lo nuevo).
/// La app la corre (solo visual o ejecutando en una cuenta) y deja acá lo que hay que dibujar.
/// </summary>
public sealed class StrategyOverlay
{
    public string Name { get; set; } = "";

    /// <summary>"visual", "en vivo · cuenta", "calculando…"</summary>
    public string Status { get; set; } = "";

    public bool Visible { get; set; } = true;
    public bool Live { get; set; }
    public string? Error { get; set; }
    public SkiaSharp.SKColor Color { get; set; } = new(180, 120, 255);
    public IReadOnlyList<StrategySignal> Signals { get; set; } = Array.Empty<StrategySignal>();
    public IReadOnlyList<TradeLink> Links { get; set; } = Array.Empty<TradeLink>();

    /// <summary>Lo que dibuja la estrategia: rangos, líneas, niveles, marcas y textos.</summary>
    public IReadOnlyList<StrategyShape> Shapes { get; set; } = Array.Empty<StrategyShape>();

    /// <summary>Líneas continuas de la estrategia (un valor por vela).</summary>
    public IReadOnlyList<StrategyLine> Lines { get; set; } = Array.Empty<StrategyLine>();

    /// <summary>Objeto de la app que la maneja.</summary>
    public object? Tag { get; set; }
}

public enum StrategyShapeKind
{
    Line,
    Box,
    HorizontalLine,
    Marker,
    Text,
}

public enum StrategyMarker
{
    ArrowUp,
    ArrowDown,
    Circle,
    Square,
    Diamond,
    Cross,
}

/// <summary>Un dibujo de una estrategia listo para pintar. Dash: 0 continua, 1 rayada, 2 punteada.</summary>
public sealed record StrategyShape(StrategyShapeKind Kind, DateTime Time1, decimal Price1, DateTime Time2, decimal Price2, SkiaSharp.SKColor Color,
    byte FillAlpha, float Width, int Dash, StrategyMarker Marker, string Text, bool ExtendRight);

/// <summary>Una línea continua de una estrategia (null corta la línea).</summary>
public sealed record StrategyLine(string Name, SkiaSharp.SKColor Color, float Width, int Dash, IReadOnlyList<(DateTime Time, decimal? Value)> Points);

/// <summary>Una ejecución propia para marcar en el gráfico.</summary>
public readonly record struct TradeMark(DateTime Time, decimal Price, bool Buy, decimal Quantity);

/// <summary>Una operación cerrada (entrada → salida) para unirla con una línea en el gráfico.</summary>
public readonly record struct TradeLink(DateTime OpenTime, decimal OpenPrice, DateTime CloseTime, decimal ClosePrice, bool IsLong, decimal Pnl);

/// <summary>
/// Operación resaltada (al elegirla en una lista de operaciones): recuadro de la entrada a la salida, marcas, el peor y
/// el mejor precio por el que pasó (MAE y MFE) y una etiqueta con el detalle.
/// </summary>
public sealed record TradeFocus(DateTime EntryTime, decimal EntryPrice, DateTime ExitTime, decimal ExitPrice, bool IsLong, decimal Quantity, decimal Pnl, string Label);

/// <summary>
/// Estado completo de un gráfico: datos, velas, indicadores, configuración y navegación.
/// Implementa <see cref="IIndicatorHost"/> para que los indicadores accedan a las velas y al gráfico.
/// Todo se usa desde el hilo de UI.
/// </summary>
public sealed class ChartModel : IIndicatorHost, IIndicatorDataProvider, IDisposable
{
    private readonly List<IndicatorCandle> _wrappers = new();
    private readonly List<(Indicator Ind, TimeSpan Interval, Action Action, DateTime Next)> _timers = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _invokes = new();
    private readonly Action _onStatusChanged;
    private int? _autoStep;
    private CumulativeTrade? _openCumulative;
    private long _lastBestBid = long.MinValue, _lastBestAsk = long.MaxValue;
    private long _lastHeatmapGen = -1;
    private readonly Dictionary<long, (decimal Bid, decimal Ask, decimal Between)> _tickScratch = new(256);
    private readonly ChartInfo _chartInfo;
    private readonly InstrumentInfo _instrumentInfo = new();
    private readonly MarketDepthInfo _depthInfo;

    public ChartModel(InstrumentData data, ChartPeriod period, ChartSettings? settings = null)
    {
        Data = data;
        Period = period;
        Settings = settings ?? new ChartSettings();
        Theme = ChartTheme.With(Settings.Colors);
        Series = new CandleSeries(data.Instrument, period, 1);
        _chartInfo = new ChartInfo(() => (IChartContainer?)LastLayout?.Main ?? EmptyContainer.Instance);
        _depthInfo = new MarketDepthInfo(DepthSnapshotArgs, () => SumDepth(BookSide.Ask), () => SumDepth(BookSide.Bid));

        _onStatusChanged = () => Invalidate();
        data.TradesAppended += OnTradesAppended;
        data.HistoryLoaded += OnHistoryLoaded;
        data.DepthUpdated += OnDepthUpdated;
        data.StatusChanged += _onStatusChanged;
        Rebuild();
    }

    public InstrumentData Data { get; }
    public Instrument Instrument => Data.Instrument;
    public ChartPeriod Period { get; private set; }
    public ChartSettings Settings { get; }
    public ChartViewport Viewport { get; } = new();
    public ChartTheme Theme { get; set; } = ChartTheme.Base;
    public CandleSeries Series { get; private set; }
    public List<IndicatorSlot> Indicators { get; } = new();
    public List<SubPanel> SubPanels { get; } = new();
    /// <summary>Dibujos del gráfico. Los gráficos del mismo instrumento comparten la misma lista (se sincronizan).</summary>
    public List<Drawings.ChartDrawing> Drawings { get; set; } = new();

    /// <summary>Línea de indicador elegida con el clic derecho (se resalta mientras está abierto su menú).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AlertOperand? HighlightedLine { get; set; }

    /// <summary>Pide capturar las líneas dibujadas en el próximo render (p. ej. al abrir menú contextual sin alertas activas).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CaptureDrawnLinesOnce { get; set; }

    /// <summary>Si es true, omite DrawnLineCapture en renders en vivo sin alertas activas y captura bajo demanda al usar clic derecho/alertas.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LazyDrawnLineCapture { get; set; }

    /// <summary>Alertas sobre el precio y las líneas de los indicadores de este gráfico (ver <see cref="ChartAlertEngine"/>).</summary>
    public List<ChartAlert> Alerts { get; set; } = new();

    /// <summary>Gestor de trading (broker simulado) — opcional.</summary>
    public TradingManager? Trading { get; set; }

    /// <summary>Cuenta con la que se opera desde el gráfico (órdenes y posición dibujadas).</summary>
    public ITradingAccount? Account { get; set; }

    /// <summary>Estrategias puestas en el gráfico (aparecen en la leyenda y marcan sus operaciones).</summary>
    public List<StrategyOverlay> Strategies { get; } = new();

    /// <summary>Ejecuciones propias en este instrumento (se marcan en el gráfico).</summary>
    public IReadOnlyList<TradeMark> TradeMarks { get; set; } = Array.Empty<TradeMark>();

    /// <summary>Operaciones cerradas: línea de la entrada a la salida.</summary>
    public IReadOnlyList<TradeLink> TradeLinks { get; set; } = Array.Empty<TradeLink>();

    /// <summary>Operación resaltada (null = ninguna).</summary>
    public TradeFocus? FocusTrade { get; set; }

    /// <summary>
    /// Centra la vista en un intervalo de tiempo (con aire a los costados) y, si no entra, achica las velas. Usa el
    /// ancho del último cuadro dibujado (o uno típico si todavía no se dibujó).
    /// </summary>
    public void CenterOn(DateTime fromUtc, DateTime toUtc)
    {
        var series = Series;
        if (series.Count == 0) return;
        int b0 = Math.Max(0, series.FindBar(fromUtc)), b1 = Math.Max(b0, series.FindBar(toUtc));
        double plot = LastLayout is { } l ? l.Plot.Width : 900;
        var vp = Viewport;
        double span = b1 - b0 + 1;
        double needed = Math.Max(30, span * 1.8 + 10);
        if (needed * vp.BarWidth > plot) vp.BarWidth = Math.Clamp(plot / needed, ChartViewport.MinBarWidth, ChartViewport.MaxBarWidth);
        double mid = (b0 + b1) / 2.0;
        double scroll = series.Count - 1 - mid + vp.RightMarginBars + 0.5 - plot / 2 / vp.BarWidth;
        vp.ScrollBars = Math.Max(0, scroll);
        vp.AutoScale = true;
        Invalidate();
    }

    /// <summary>
    /// Restablecer la vista (como Alt+R en TradingView): ancho de vela por defecto, pegado al último precio y escala de
    /// precios automática.
    /// </summary>
    public void ResetView()
    {
        var vp = Viewport;
        vp.BarWidth = Settings.Style == ChartStyle.Footprint ? 110 : 8;
        vp.ScrollBars = 0;
        vp.AutoScale = true;
        Invalidate();
    }

    /// <summary>Stop loss / objetivos de la cuenta (para dibujarlos y arrastrarlos desde la posición).</summary>
    public BracketManager? Brackets { get; set; }

    public TradingStatisticsProvider Statistics { get; set; } = new();

    /// <summary>Distribución del último cuadro dibujado.</summary>
    public ChartLayout? LastLayout { get; internal set; }

    public bool IsDirty { get; private set; } = true;

    /// <summary>Versión de la capa estática (velas, footprint, mapa de calor, indicadores y ejes). No sube cuando solo cambia el cursor o la capa interactiva.</summary>
    public long StaticVersion { get; private set; } = 1;

    /// <summary>Versión que además se incrementa cada vez que el renderer reconstruye el cuadro estático (incluyendo cambios de tamaño de ventana).</summary>
    internal long StaticRenderVersion { get; set; } = 1;
    public event Action? Invalidated;
    public event Action<AlertInfo>? AlertRaised;

    /// <summary>Vuelve a armar los colores con los de este gráfico (después de cambiarlos en su configuración).</summary>
    public void ApplyColors()
    {
        Theme = ChartTheme.With(Settings.Colors);
        Invalidate();
    }

    public void Invalidate()
    {
        StaticVersion++;
        StaticRenderVersion++;
        IsDirty = true;
        Invalidated?.Invoke();
    }

    /// <summary>Marca sucia solo la capa interactiva (cruz, dibujos del usuario, arrastre de órdenes/brackets, reloj) conservando la caché de la capa base.</summary>
    public void InvalidateOverlay()
    {
        IsDirty = true;
        Invalidated?.Invoke();
    }

    internal void ClearDirty() => IsDirty = false;

    public string Title => $"{Instrument.Symbol} · {Period.DisplayName}";

    // =================================================================== construcción

    public void SetPeriod(ChartPeriod period)
    {
        if (period == Period) return;
        Period = period;
        _autoStep = null;
        Rebuild();
    }

    /// <summary>Ticks por fila que se muestran en el footprint (0 = automático según el zoom).</summary>
    public void SetPriceStep(int step)
    {
        Settings.PriceStep = Math.Max(0, step);
        int baseStep = BaseStepFor(Settings.PriceStep);
        if (baseStep != Series.PriceStep) Rebuild();
        else Invalidate();
    }

    /// <summary>Ticks por fila con que se construyen las velas (resolución base del footprint).</summary>
    public int EffectivePriceStep => Series.PriceStep;

    /// <summary>
    /// Paso base: fino (≈150 filas por vela típica) para poder acercar el zoom sin reconstruir.
    /// Si el usuario fija un paso, el base es el mayor divisor de ese paso que no supere al automático.
    /// </summary>
    private int BaseStepFor(int userStep)
    {
        if (_autoStep == null && Data.Trades.Count > 100) _autoStep = Data.SuggestStep(Period, 150);
        return CandleSeries.BaseStep(userStep, _autoStep ?? 1);
    }

    private static readonly ChartPeriod[] Ladder = { ChartPeriod.M1, ChartPeriod.M5, ChartPeriod.M15, ChartPeriod.H1, ChartPeriod.H4, ChartPeriod.D1 };

    /// <summary>
    /// Deja armadas en segundo plano las velas de los períodos vecinos (el de arriba y el de abajo del actual): pasar de
    /// 1 h a 4 h y volver es instantáneo.
    /// </summary>
    private void PrewarmNeighbors()
    {
        if (!Period.IsTimeBased || Data.Trades.Count < 200_000) return;
        int i = Array.FindIndex(Ladder, p => p == Period);
        if (i < 0) return;
        foreach (int j in new[] { i + 1, i - 1 })
            if (j >= 0 && j < Ladder.Length) Data.Prewarm(Ladder[j], Settings.PriceStep, 150);
    }

    /// <summary>Reconstruye las velas desde las operaciones y recalcula los indicadores.</summary>
    public void Rebuild()
    {
        int step = BaseStepFor(Settings.PriceStep);
        Series = Data.GetSeries(Period, step);
        _wrappers.Clear();
        for (int i = 0; i < Series.Count; i++) _wrappers.Add(new IndicatorCandle(Series[i], Series));
        _seenTrades = Data.Trades.Count;
        UpdateInfos();
        foreach (var s in Indicators) s.NeedsRecalc = true;
        _openCumulative = null;
        ProcessPending();
        Invalidate();
        PrewarmNeighbors();
    }

    private void UpdateInfos()
    {
        _instrumentInfo.Instrument = Instrument.Symbol;
        _instrumentInfo.Exchange = Instrument.Exchange;
        _instrumentInfo.TickSize = Series.RowSize;
        _instrumentInfo.InstrumentTickSize = Instrument.TickSize > 0 ? Instrument.TickSize : Series.RowSize;
        _instrumentInfo.Sources = Data.Feed is TradingHub.Feeds.AggregateFeed agg ? agg.Sources.Select(f => f.DisplayName).ToArray() : new[] { Data.Feed.DisplayName };
        var feeds = Data.Feed is TradingHub.Feeds.AggregateFeed agg2 ? agg2.Sources : new[] { Data.Feed };
        _instrumentInfo.SourceIsSpot = feeds.Select(f => f is TradingHub.Feeds.Venues.ICryptoVenue { IsSpot: true }).ToArray();
        _instrumentInfo.SourceVenues = feeds.Select(f => f is TradingHub.Feeds.Venues.ICryptoVenue v ? v.Venue : f.DisplayName).ToArray();
        _instrumentInfo.TickCost = Instrument.PointValue * Series.RowSize;
        _instrumentInfo.LotSize = Instrument.VolumeStep;
        _instrumentInfo.Description = Instrument.Description;
        _instrumentInfo.TimeZoneOffset = Settings.TimeZone.GetUtcOffset(DateTime.UtcNow);

        _chartInfo.TimeFrame = Period.Code;
        _chartInfo.ChartType = Period.Type switch
        {
            PeriodType.Seconds => "Seconds",
            PeriodType.Tick => "Tick",
            PeriodType.Volume => "Volume",
            PeriodType.Range => "Range",
            PeriodType.Delta => "Delta",
            PeriodType.Renko => "Renko",
            _ => "TimeFrame",
        };
        _chartInfo.ChartVisualMode = Settings.Style switch
        {
            ChartStyle.Footprint => ChartVisualModes.Clusters,
            ChartStyle.Line => ChartVisualModes.Line,
            ChartStyle.Bars => ChartVisualModes.Bars,
            _ => ChartVisualModes.Candles,
        };
        int dec = Instrument.DecimalPlaces(Series.RowSize);
        _chartInfo.StringFormat = "{0:F" + dec + "}";
        _chartInfo.VolumeDecimals = Instrument.VolumeDecimals;
        var c = _chartInfo.ColorsStore;
        c.UpCandleColor = ToColor(Theme.UpCandle);
        c.DownCandleColor = ToColor(Theme.DownCandle);
        c.FootprintAskColor = ToColor(Theme.Ask);
        c.FootprintBidColor = ToColor(Theme.Bid);
        c.BaseBackgroundColor = ToColor(Theme.BackgroundBottom);
        c.AxisTextColor = ToColor(Theme.AxisText);
    }

    private static Color ToColor(SkiaSharp.SKColor c) => Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue);

    // =================================================================== indicadores

    public IndicatorSlot AddIndicator(Indicator indicator, bool applyDefaultColors = true)
    {
        var slot = new IndicatorSlot(indicator);
        indicator.HostAttach(this);
        if (indicator.Panel == IndicatorDataProvider.NewPanel)
        {
            var panel = new SubPanel();
            panel.Slots.Add(slot);
            slot.Panel = panel;
            SubPanels.Add(panel);
        }

        Indicators.Add(slot);
        try
        {
            indicator.HostInitialize(applyDefaultColors);
            slot.Initialized = true;
        }
        catch (Exception ex)
        {
            slot.Error = ex.Message;
            this.LogError($"Error al inicializar {indicator.Name}", ex);
        }

        indicator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Indicator.Panel)) MoveToPanelByName(slot, indicator.Panel);
        };
        slot.NeedsRecalc = true;
        ProcessPending();
        Invalidate();
        return slot;
    }

    /// <summary>
    /// Cambia un indicador por otro en el mismo lugar (mismo panel, mismo orden, misma visibilidad): por ejemplo, su versión
    /// recién compilada o editada.
    /// </summary>
    public IndicatorSlot ReplaceIndicator(IndicatorSlot old, Indicator replacement)
    {
        int index = Indicators.IndexOf(old);
        if (index < 0) return AddIndicator(replacement, applyDefaultColors: false);
        var panel = old.Panel;
        int inPanel = panel?.Slots.IndexOf(old) ?? -1;
        Indicators.RemoveAt(index);
        panel?.Slots.Remove(old);
        _timers.RemoveAll(t => t.Ind == old.Indicator);
        try { old.Indicator.HostDetach(); }
        catch (Exception ex) { this.LogError("Error al quitar el indicador", ex); }

        var slot = new IndicatorSlot(replacement) { Visible = old.Visible, Panel = panel };
        replacement.HostAttach(this);
        if (panel != null) panel.Slots.Insert(Math.Max(0, inPanel), slot);
        Indicators.Insert(index, slot);
        try
        {
            replacement.HostInitialize(false);
            slot.Initialized = true;
        }
        catch (Exception ex)
        {
            slot.Error = ex.Message;
            this.LogError($"Error al inicializar {replacement.Name}", ex);
        }

        replacement.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Indicator.Panel)) MoveToPanelByName(slot, replacement.Panel);
        };
        slot.NeedsRecalc = true;
        ProcessPending();
        Invalidate();
        return slot;
    }

    /// <summary>Agrega el indicador a un panel existente (para superponer indicadores).</summary>
    public void MoveToPanel(IndicatorSlot slot, SubPanel? target)
    {
        if (slot.Panel == target) return;
        if (slot.Panel != null)
        {
            slot.Panel.Slots.Remove(slot);
            if (slot.Panel.Slots.Count == 0) SubPanels.Remove(slot.Panel);
        }

        slot.Panel = target;
        if (target != null)
        {
            target.Slots.Add(slot);
            if (!SubPanels.Contains(target)) SubPanels.Add(target);
        }

        Invalidate();
    }

    private void MoveToPanelByName(IndicatorSlot slot, string panel)
    {
        if (panel == IndicatorDataProvider.NewPanel && slot.Panel == null) MoveToPanel(slot, new SubPanel());
        else if (panel == IndicatorDataProvider.CandlesPanel && slot.Panel != null) MoveToPanel(slot, (SubPanel?)null);
    }

    public void RemoveIndicator(IndicatorSlot slot)
    {
        Indicators.Remove(slot);
        if (slot.Panel != null)
        {
            slot.Panel.Slots.Remove(slot);
            if (slot.Panel.Slots.Count == 0) SubPanels.Remove(slot.Panel);
        }

        _timers.RemoveAll(t => t.Ind == slot.Indicator);
        try { slot.Indicator.HostDetach(); }
        catch (Exception ex) { this.LogError("Error al quitar el indicador", ex); }
        Invalidate();
    }

    /// <summary>Procesa recálculos, timers y pedidos pendientes. Llamar en cada tick de UI.</summary>
    public void Update()
    {
        RefreshFixedProfiles();
        while (_invokes.TryDequeue(out var a))
        {
            try { a(); }
            catch (Exception ex) { this.LogError("Error en acción diferida", ex); }
        }

        ProcessPending(enforceFrameBudget: true);

        if (_timers.Count > 0)
        {
            var now = DateTime.UtcNow;
            for (int i = 0; i < _timers.Count; i++)
            {
                var t = _timers[i];
                if (now < t.Next) continue;
                _timers[i] = (t.Ind, t.Interval, t.Action, now + t.Interval);
                try { t.Action(); }
                catch (Exception ex) { this.LogError("Error en timer de indicador", ex); }
            }
        }
    }

    /// <summary>Presupuesto máximo por cuadro en milisegundos para recálculos diferidos en vivo (0 = sin límite, procesa todos).</summary>
    public int MaxSyncRecalcMsPerFrame { get; set; }

    private void ProcessPending(bool enforceFrameBudget = false)
    {
        long startTick = enforceFrameBudget && MaxSyncRecalcMsPerFrame > 0 ? Environment.TickCount64 : 0;
        int recalcDone = 0;
        foreach (var slot in Indicators.ToArray())
        {
            if (slot.NeedsRecalc)
            {
                if (startTick > 0 && recalcDone > 0 && Environment.TickCount64 - startTick >= MaxSyncRecalcMsPerFrame)
                {
                    IsDirty = true;
                    continue;
                }

                slot.NeedsRecalc = false;
                Safe(slot, () => slot.Indicator.HostRecalculate());
                UpdateLinesTillTouch(slot.Indicator, 0);
                recalcDone++;
                Invalidate();
            }

            if (slot.PendingCumulative.Count > 0)
            {
                var reqs = slot.PendingCumulative.ToArray();
                slot.PendingCumulative.Clear();
                foreach (var r in reqs)
                {
                    var list = BuildCumulativeTrades(r.BeginTime, r.EndTime);
                    Safe(slot, () => slot.Indicator.HostCumulativeResponse(r, list));
                }

                slot.WantsCumulative = true;
                Invalidate();
            }
        }
    }

    private void Safe(IndicatorSlot slot, Action a)
    {
        try
        {
            a();
            slot.Error = null;
        }
        catch (Exception ex)
        {
            if (slot.Error == null) this.LogError($"Error en el indicador {slot.Indicator.Name}: {ex.Message}", ex);
            slot.Error = ex.Message;
        }
    }

    // =================================================================== datos en vivo

    private void OnHistoryLoaded()
    {
        _autoStep = null;
        Rebuild();
    }

    // la serie se comparte entre gráficos del mismo instrumento: lo que cambió se mide desde lo que este gráfico ya vio,
    // no desde lo que la serie ya procesó (otro gráfico pudo haberla puesto al día antes)
    private int _seenTrades;

    private void OnTradesAppended(int start, int count)
    {
        int candlesBefore = _wrappers.Count;
        Series.Append(Data.Trades);
        for (int i = _wrappers.Count; i < Series.Count; i++) _wrappers.Add(new IndicatorCandle(Series[i], Series));
        bool changed = Data.Trades.Count > _seenTrades && Series.Count > 0;
        _seenTrades = Data.Trades.Count;
        if (!changed) return;
        var res = new AppendResult(Math.Clamp(candlesBefore - 1, 0, Series.Count - 1), Series.Count - candlesBefore);

        // ticks para los indicadores que los piden
        List<MarketDataArg>? args = null;
        bool anyCum = Indicators.Any(s => s.WantsCumulative);
        if (Indicators.Any(s => s.WantsTrades) || anyCum)
        {
            args = new List<MarketDataArg>(count);
            for (int i = start; i < start + count; i++)
            {
                var side = Data.Trades.GetSide(i);
                args.Add(new MarketDataArg
                {
                    Id = Data.Trades.GetId(i),
                    Time = Data.Trades.GetTime(i),
                    Price = Data.Trades.GetPrice(i),
                    Volume = Data.Trades.GetVolume(i),
                    Direction = side == TradeSide.Buy ? TradeDirection.Buy : side == TradeSide.Sell ? TradeDirection.Sell : TradeDirection.Between,
                    DataType = MarketDataType.Trade,
                    Security = Instrument.Symbol,
                });
            }
        }

        foreach (var slot in Indicators)
        {
            if (slot.NeedsRecalc) continue;
            Safe(slot, () => slot.Indicator.HostCalculate(res.FirstChangedBar));
            if (slot.WantsTrades && args != null) Safe(slot, () => slot.Indicator.HostNewTrades(args));
            UpdateLinesTillTouch(slot.Indicator, res.FirstChangedBar);
        }

        if (anyCum && args != null) FeedCumulative(args);
        Invalidate();
    }

    private void OnDepthUpdated(DepthUpdate update)
    {
        var snap = update.Snapshot;
        bool bestChanged = snap.BestBidTicks != _lastBestBid || snap.BestAskTicks != _lastBestAsk;
        _lastBestBid = snap.BestBidTicks;
        _lastBestAsk = snap.BestAskTicks;

        bool wantsDepth = false;
        bool wantsBest = false;
        for (int i = 0; i < Indicators.Count; i++)
        {
            var s = Indicators[i];
            if (s.NeedsRecalc) continue;
            if (s.WantsDepth) wantsDepth = true;
            if (s.WantsBestBidAsk) wantsBest = true;
        }

        if (wantsDepth && update.Changes.Count > 0)
        {
            var args = new List<MarketDataArg>(update.Changes.Count);
            foreach (var c in update.Changes)
            {
                args.Add(new MarketDataArg
                {
                    Time = snap.Time,
                    Price = Instrument.FromTicks(c.PriceTicks),
                    Volume = c.Size,
                    DataType = c.Side == BookSide.Bid ? MarketDataType.Bid : MarketDataType.Ask,
                    Security = Instrument.Symbol,
                });
            }

            foreach (var slot in Indicators)
            {
                if (slot.WantsDepth && !slot.NeedsRecalc)
                    Safe(slot, () => slot.Indicator.HostMarketDepths(args));
            }
        }

        if (bestChanged && wantsBest)
        {
            var bid = new MarketDataArg { Time = snap.Time, Price = Instrument.FromTicks(snap.BestBidTicks), Volume = snap.BestBidSize, DataType = MarketDataType.Bid };
            var ask = new MarketDataArg { Time = snap.Time, Price = Instrument.FromTicks(snap.BestAskTicks), Volume = snap.BestAskSize, DataType = MarketDataType.Ask };
            foreach (var slot in Indicators)
            {
                if (slot.WantsBestBidAsk && !slot.NeedsRecalc)
                {
                    Safe(slot, () => slot.Indicator.HostBestBidAsk(bid));
                    Safe(slot, () => slot.Indicator.HostBestBidAsk(ask));
                }
            }
        }

        // Invalida la capa estática si llegó nueva muestra de liquidez (cada SampleSeconds) con mapa de calor o indicadores visibles,
        // o si algún indicador escucha cambios de profundidad / mejor bid-ask
        long liqGen = Data.Liquidity.Generation;
        bool hasVisibleIndicators = false;
        for (int i = 0; i < Indicators.Count; i++)
        {
            if (Indicators[i].Visible) { hasVisibleIndicators = true; break; }
        }

        bool liqUpdated = liqGen != _lastHeatmapGen && (Settings.ShowLiquidityHeatmap || hasVisibleIndicators);
        if (liqUpdated) _lastHeatmapGen = liqGen;
        if (liqUpdated || (wantsDepth && update.Changes.Count > 0) || (bestChanged && wantsBest))
            Invalidate();
    }

    private IEnumerable<MarketDataArg> DepthSnapshotArgs()
    {
        var snap = Data.Depth;
        foreach (var b in snap.Bids)
            yield return new MarketDataArg { Price = Instrument.FromTicks(b.PriceTicks), Volume = b.Size, DataType = MarketDataType.Bid, Time = snap.Time };
        foreach (var a in snap.Asks)
            yield return new MarketDataArg { Price = Instrument.FromTicks(a.PriceTicks), Volume = a.Size, DataType = MarketDataType.Ask, Time = snap.Time };
    }

    private decimal SumDepth(BookSide side)
    {
        decimal s = 0;
        foreach (var l in side == BookSide.Bid ? Data.Depth.Bids : Data.Depth.Asks) s += l.Size;
        return s;
    }

    // =================================================================== operaciones acumuladas

    private List<CumulativeTrade> BuildCumulativeTrades(DateTime from, DateTime to)
    {
        var res = new List<CumulativeTrade>();
        var store = Data.Trades;
        int i = store.LowerBound(from);
        CumulativeTrade? cur = null;
        long curTime = 0;
        for (; i < store.Count; i++)
        {
            long t = store.GetTimeTicks(i);
            if (to != DateTime.MaxValue && t > to.Ticks) break;
            if (store.GetId(i) < 0) continue; // historia armada con velas: no son operaciones reales
            var side = store.GetSide(i);
            var dir = side == TradeSide.Buy ? TradeDirection.Buy : side == TradeSide.Sell ? TradeDirection.Sell : TradeDirection.Between;
            var price = store.GetPrice(i);
            var vol = store.GetVolume(i);
            if (cur == null || t / TimeSpan.TicksPerMillisecond != curTime || cur.Direction != dir)
            {
                if (cur != null) cur.State = CumulativeTradeStates.Finished;
                cur = new CumulativeTrade { Time = new DateTime(t, DateTimeKind.Utc), FirstPrice = price, Lastprice = price, Direction = dir };
                curTime = t / TimeSpan.TicksPerMillisecond;
                res.Add(cur);
            }

            cur.Lastprice = price;
            cur.Volume += vol;
            cur.Ticks.Add(new MarketDataArg { Time = new DateTime(t, DateTimeKind.Utc), Price = price, Volume = vol, Direction = dir, DataType = MarketDataType.Trade });
        }

        _openCumulative = cur;
        return res;
    }

    private void FeedCumulative(List<MarketDataArg> ticks)
    {
        var slots = Indicators.Where(s => s.WantsCumulative && !s.NeedsRecalc).ToList();
        foreach (var tk in ticks)
        {
            var cur = _openCumulative;
            bool same = cur != null && cur.Direction == tk.Direction &&
                        cur.Time.Ticks / TimeSpan.TicksPerMillisecond == tk.Time.Ticks / TimeSpan.TicksPerMillisecond;
            if (same)
            {
                cur!.Lastprice = tk.Price;
                cur.Volume += tk.Volume;
                cur.Ticks.Add(tk);
                foreach (var s in slots) Safe(s, () => s.Indicator.HostUpdateCumulativeTrade(cur));
            }
            else
            {
                if (cur != null) cur.State = CumulativeTradeStates.Finished;
                var n = new CumulativeTrade { Time = tk.Time, FirstPrice = tk.Price, Lastprice = tk.Price, Volume = tk.Volume, Direction = tk.Direction };
                n.Ticks.Add(tk);
                _openCumulative = n;
                foreach (var s in slots) Safe(s, () => s.Indicator.HostCumulativeTrade(n));
            }
        }
    }

    // =================================================================== líneas hasta toque

    private void UpdateLinesTillTouch(Indicator ind, int fromBar)
    {
        if (ind.HorizontalLinesTillTouch.Count == 0) return;
        int last = Series.Count - 1;
        foreach (var line in ind.HorizontalLinesTillTouch)
        {
            if (line.Finished) continue;
            long rowTicks = Instrument.ToTicks(line.FirstPrice);
            int start = Math.Max(line.FirstBar + 1, Math.Min(fromBar, line.SecondBar));
            line.SecondBar = Math.Max(line.SecondBar, line.FirstBar);
            for (int b = Math.Max(start, line.FirstBar + 1); b <= last; b++)
            {
                var c = Series[b];
                line.SecondBar = b;
                if (c.LowTicks <= rowTicks && c.HighTicks >= rowTicks)
                {
                    line.Finished = true;
                    break;
                }

                if (line.Length > 0 && b - line.FirstBar >= line.Length)
                {
                    line.Finished = true;
                    break;
                }
            }
        }
    }

    // =================================================================== IIndicatorHost

    public int BarCount => Series.Count;

    public IndicatorCandle GetCandle(int bar) => _wrappers[Math.Clamp(bar, 0, _wrappers.Count - 1)];

    /// <summary>Fotos del libro durante una vela (de la historia de liquidez del instrumento).</summary>
    public IReadOnlyList<DepthSample> GetDepthSamples(int bar)
    {
        if (bar < 0 || bar >= Series.Count || Data.Liquidity.Count == 0) return Array.Empty<DepthSample>();
        var from = Series[bar].Time;
        var to = bar + 1 < Series.Count ? Series[bar + 1].Time : Period.IsTimeBased ? from + Period.ApproxDuration : DateTime.MaxValue;
        return Data.Liquidity.Between(from, to);
    }

    /// <summary>Operaciones de una vela (con el mercado de origen si el instrumento es agregado).</summary>
    public IEnumerable<BarTrade> GetTrades(int bar)
    {
        if (bar < 0 || bar >= Series.Count) yield break;
        var c = Series[bar];
        if (c.FirstTradeIndex < 0 || c.LastTradeIndex < c.FirstTradeIndex) yield break;
        var store = Data.Trades;
        bool aggregate = Data.Feed is TradingHub.Feeds.AggregateFeed;
        int last = Math.Min(c.LastTradeIndex, store.Count - 1);
        for (int i = c.FirstTradeIndex; i <= last; i++)
        {
            long id = store.GetId(i);
            yield return new BarTrade(id, store.GetTime(i), store.GetPrice(i), store.GetVolume(i), store.GetSide(i) == TradingHub.Market.TradeSide.Buy,
                aggregate ? TradingHub.Feeds.AggregateFeed.SourceOf(id) : 0);
        }
    }

    /// <summary>Recorrido incremental sin asignaciones de operaciones desde <paramref name="startOffset"/> en una vela.</summary>
    public int VisitTrades(int bar, int startOffset, Action<BarTrade> visit)
    {
        if (bar < 0 || bar >= Series.Count) return 0;
        var c = Series[bar];
        if (c.FirstTradeIndex < 0 || c.LastTradeIndex < c.FirstTradeIndex) return 0;
        var store = Data.Trades;
        int last = Math.Min(c.LastTradeIndex, store.Count - 1);
        int total = last - c.FirstTradeIndex + 1;
        if (total <= 0) return 0;
        int offset = Math.Clamp(startOffset, 0, total);
        if (offset >= total) return total;
        bool aggregate = Data.Feed is TradingHub.Feeds.AggregateFeed;
        for (int i = c.FirstTradeIndex + offset; i <= last; i++)
        {
            store.ReadAt(i, out long id, out long timeTicks, out long priceTicks, out decimal vol, out var side);
            visit(new BarTrade(
                id,
                new DateTime(timeTicks, DateTimeKind.Utc),
                Instrument.FromTicks(priceTicks),
                vol,
                side == TradeSide.Buy,
                aggregate ? TradingHub.Feeds.AggregateFeed.SourceOf(id) : 0));
        }

        return total;
    }

    /// <summary>Niveles al tick de una vela: con las filas del gráfico en 1 tick son los de la vela; si no, se arman de las operaciones.</summary>
    public IEnumerable<PriceVolumeInfo> GetTickLevels(int bar)
    {
        if (bar < 0 || bar >= Series.Count) return Array.Empty<PriceVolumeInfo>();
        if (Series.PriceStep <= 1) return GetCandle(bar).GetAllPriceLevels();
        var c = Series[bar];
        if (c.FirstTradeIndex < 0 || c.LastTradeIndex < c.FirstTradeIndex) return GetCandle(bar).GetAllPriceLevels();
        var store = Data.Trades;
        _tickScratch.Clear();
        int last = Math.Min(c.LastTradeIndex, store.Count - 1);
        for (int i = c.FirstTradeIndex; i <= last; i++)
        {
            store.ReadAt(i, out _, out _, out long p, out decimal vol, out var side);
            ref var v = ref CollectionsMarshal.GetValueRefOrAddDefault(_tickScratch, p, out _);
            if (side == TradeSide.Buy) v.Ask += vol;
            else if (side == TradeSide.Sell) v.Bid += vol;
            else v.Between += vol;
        }

        var keys = new long[_tickScratch.Count];
        int n = 0;
        foreach (var k in _tickScratch.Keys) keys[n++] = k;
        Array.Sort(keys, 0, n);
        var list = new List<PriceVolumeInfo>(n);
        for (int i = 0; i < n; i++)
        {
            var p = keys[i];
            var v = _tickScratch[p];
            list.Add(new PriceVolumeInfo(Instrument.FromTicks(p)) { Bid = v.Bid, Ask = v.Ask, Between = v.Between, Volume = v.Bid + v.Ask + v.Between });
        }

        return list;
    }

    /// <summary>Recorrido sin asignaciones de los niveles al tick de una vela (sin SortedDictionary ni PriceVolumeInfo).</summary>
    public void VisitTickLevels(int bar, Action<long, decimal, decimal, decimal> visit)
    {
        if (bar < 0 || bar >= Series.Count) return;
        var c = Series[bar];
        int step = Series.PriceStep;
        if (step <= 1 || c.FirstTradeIndex < 0 || c.LastTradeIndex < c.FirstTradeIndex)
        {
            var lv = c.Levels;
            if (lv.IsEmpty) return;
            if (lv.IsDense)
            {
                for (long r = lv.MinRow; r <= lv.MaxRow; r++)
                {
                    ref readonly var d = ref lv.UnsafeAt(r);
                    if (!d.IsEmpty) visit(r * step, d.Bid, d.Ask, d.Between);
                }
            }
            else
            {
                lv.ForEachUnordered((r, d) => visit(r * step, d.Bid, d.Ask, d.Between));
            }

            return;
        }

        var store = Data.Trades;
        _tickScratch.Clear();
        int last = Math.Min(c.LastTradeIndex, store.Count - 1);
        for (int i = c.FirstTradeIndex; i <= last; i++)
        {
            store.ReadAt(i, out _, out _, out long p, out decimal vol, out var side);
            ref var v = ref CollectionsMarshal.GetValueRefOrAddDefault(_tickScratch, p, out _);
            if (side == TradeSide.Buy) v.Ask += vol;
            else if (side == TradeSide.Sell) v.Bid += vol;
            else v.Between += vol;
        }

        foreach (var kv in _tickScratch)
            visit(kv.Key, kv.Value.Bid, kv.Value.Ask, kv.Value.Between);
    }

    public InstrumentInfo InstrumentInfo => _instrumentInfo;
    public ChartInfo ChartInfo => _chartInfo;
    public MarketDepthInfo MarketDepthInfo => _depthInfo;
    public TradingManager TradingManager => Trading!;
    public TradingStatisticsProvider TradingStatisticsProvider => Statistics;
    public int FirstVisibleBar => LastLayout?.FirstVisible ?? Math.Max(0, Series.Count - 50);
    public int LastVisibleBar => LastLayout?.LastVisible ?? Math.Max(0, Series.Count - 1);
    public int CandlesCount => Series.Count;

    public bool IsNewSession(DateTime previous, DateTime current) => Series.Session.IsNewSession(previous, current);
    public bool IsNewWeek(DateTime previous, DateTime current) => Series.Session.IsNewWeek(previous, current);
    public bool IsNewMonth(DateTime previous, DateTime current) => Series.Session.IsNewMonth(previous, current);

    public bool IsNewSession(int bar) => bar > 0 && bar < Series.Count && Series.Session.IsNewSession(Series[bar - 1].Time, Series[bar].Time);
    public bool IsNewWeek(int bar) => bar > 0 && bar < Series.Count && Series.Session.IsNewWeek(Series[bar - 1].Time, Series[bar].Time);
    public bool IsNewMonth(int bar) => bar > 0 && bar < Series.Count && Series.Session.IsNewMonth(Series[bar - 1].Time, Series[bar].Time);

    public IChartContainer GetContainer(Indicator indicator)
    {
        var layout = LastLayout;
        if (layout == null) return EmptyContainer.Instance;
        var slot = Indicators.FirstOrDefault(s => s.Indicator == indicator);
        if (slot?.Panel == null) return layout.Main;
        return layout.Panels.FirstOrDefault(p => p.SubPanel == slot.Panel) ?? (IChartContainer)layout.Main;
    }

    public void RequestRecalculate(Indicator indicator)
    {
        var slot = Indicators.FirstOrDefault(s => s.Indicator == indicator);
        if (slot != null) slot.NeedsRecalc = true;
        Invalidate();
    }

    public void RequestRedraw() => Invalidate();

    public void AddAlert(Indicator source, string soundFile, string instrument, string message, Color background, Color foreground) =>
        AlertRaised?.Invoke(new AlertInfo(DateTime.Now, instrument, message, soundFile, background, foreground, source?.Name ?? ""));

    public void BeginInvoke(Action action) => _invokes.Enqueue(action);

    public void SubscribeTimer(Indicator indicator, TimeSpan interval, Action action)
    {
        if (interval < TimeSpan.FromMilliseconds(10)) interval = TimeSpan.FromMilliseconds(10);
        _timers.Add((indicator, interval, action, DateTime.UtcNow + interval));
    }

    public void UnsubscribeTimer(Indicator indicator, TimeSpan interval, Action action) =>
        _timers.RemoveAll(t => t.Ind == indicator && t.Action == action);

    public void RequestCumulativeTrades(Indicator indicator, CumulativeTradesRequest request)
    {
        var slot = Indicators.FirstOrDefault(s => s.Indicator == indicator || ReferenceEquals(s.Indicator, indicator));
        slot?.PendingCumulative.Add(request);
    }

    // ----------------------------------------------------------------- perfiles fijos (día, semana, mes…)

    private readonly List<(Indicator Indicator, FixedProfilePeriods Period)> _fixedProfileSubs = new();
    private int _fixedProfileBars = -1;

    public void RequestFixedProfile(Indicator indicator, FixedProfileRequest request)
    {
        if (!_fixedProfileSubs.Contains((indicator, request.Period))) _fixedProfileSubs.Add((indicator, request.Period));
        var p = request.Period;
        BeginInvoke(() => RespondFixedProfile(indicator, p));
    }

    /// <summary>Vuelve a mandar los perfiles de los períodos en curso cuando aparece una vela nueva.</summary>
    private void RefreshFixedProfiles()
    {
        if (_fixedProfileSubs.Count == 0 || Series.Count == _fixedProfileBars) return;
        _fixedProfileBars = Series.Count;
        foreach (var (ind, period) in _fixedProfileSubs.ToList())
        {
            if (Indicators.All(s => !ReferenceEquals(s.Indicator, ind)))
            {
                _fixedProfileSubs.Remove((ind, period));
                continue;
            }

            RespondFixedProfile(ind, period);
        }
    }

    private void RespondFixedProfile(Indicator indicator, FixedProfilePeriods period)
    {
        var range = FixedProfileRange(period);
        if (range is not { } r) return;
        var store = Data.Trades;
        int first = Series[r.First].FirstTradeIndex, last = Series[r.Last].LastTradeIndex;
        if (first < 0 || last < first || last >= store.Count) return;
        var origin = new CandleSeries(Instrument, Period, 1, Series.Session);
        var scaled = new TradingHub.Data.Candle { Time = Series[r.First].Time };
        var exact = new TradingHub.Data.Candle { Time = Series[r.First].Time };
        for (int i = first; i <= last; i++)
        {
            long price = store.GetPriceTicks(i);
            decimal vol = store.GetVolume(i);
            var side = store.GetSide(i);
            long t = store.GetTimeTicks(i);
            scaled.AddTrade(price, Series.RowOf(price), vol, side, t, i);
            exact.AddTrade(price, price, vol, side, t, i);
        }

        try
        {
            indicator.HostFixedProfileResponse(new IndicatorCandle(scaled, Series), new IndicatorCandle(exact, origin), period);
        }
        catch (Exception ex)
        {
            indicator.LogWarn($"Error en el perfil fijo de {indicator.Name}: {ex.Message}");
        }
    }

    /// <summary>Velas (primera y última) que forman el período pedido.</summary>
    private (int First, int Last)? FixedProfileRange(FixedProfilePeriods period)
    {
        int n = Series.Count;
        if (n == 0) return null;
        var session = Series.Session;
        Func<DateTime, DateTime, bool> isNew = period switch
        {
            FixedProfilePeriods.CurrentWeek or FixedProfilePeriods.LastWeek => session.IsNewWeek,
            FixedProfilePeriods.CurrentMonth or FixedProfilePeriods.LastMonth => session.IsNewMonth,
            FixedProfilePeriods.Contract => (_, _) => false,
            _ => session.IsNewSession,
        };

        // inicio del período en curso
        int start = n - 1;
        while (start > 0 && !isNew(Series[start - 1].Time, Series[start].Time)) start--;
        bool previous = period is FixedProfilePeriods.LastDay or FixedProfilePeriods.LastWeek or FixedProfilePeriods.LastMonth;
        if (!previous) return (start, n - 1);
        if (start == 0) return null;
        int end = start - 1, pstart = end;
        while (pstart > 0 && !isNew(Series[pstart - 1].Time, Series[pstart].Time)) pstart--;
        return (pstart, end);
    }

    public void Dispose()
    {
        Data.TradesAppended -= OnTradesAppended;
        Data.HistoryLoaded -= OnHistoryLoaded;
        Data.DepthUpdated -= OnDepthUpdated;
        Data.StatusChanged -= _onStatusChanged;
        _timers.Clear();
        _fixedProfileSubs.Clear();
        foreach (var s in Indicators.ToArray())
        {
            try { s.Indicator.HostDetach(); }
            catch { /* ignorar */ }
        }

        Indicators.Clear();
    }

    /// <summary>Contenedor vacío hasta el primer dibujado.</summary>
    private sealed class EmptyContainer : IChartContainer
    {
        public static readonly EmptyContainer Instance = new();
        public Rectangle Region => Rectangle.Empty;
        public Rectangle RelativeRegion => Rectangle.Empty;
        public int BarsWidth => 1;
        public int BarSpacing => 0;
        public decimal Step => 1;
        public decimal PriceRowHeight => 1;
        public int TotalBars => 0;
        public decimal High => 1;
        public decimal Low => 0;
        public decimal Minimum => 0;
        public decimal Maximum => 1;
        public int FirstVisibleBarNumber => 0;
        public int LastVisibleBarNumber => 0;
        public int GetXByBar(int bar, bool isStartOfBar = true) => 0;
        public int GetYByPrice(decimal price, bool isStartOfPrice = true) => 0;
        public decimal GetPriceByY(int y) => 0;
        public int GetBarByX(int x) => 0;
        public int GetYByValue(decimal value) => 0;
        public decimal GetValueByY(int y) => 0;
    }
}
