using System.Globalization;
using SkiaSharp;
using TradingHub.Charting.Drawings;
using TradingHub.Common.Logging;
using TradingHub.Data;
using TradingHub.Indicators;
using TradingHub.Rendering.Context;
using TradingHub.Trading;
using Rectangle = System.Drawing.Rectangle;
using PointF = System.Drawing.PointF;
using TradingHub.Rendering;

namespace TradingHub.Charting.Rendering;

/// <summary>Estado de interacción que afecta al dibujo (mouse, objeto en construcción, mensajes).</summary>
public sealed class ChartRenderState
{
    public float? MouseX { get; set; }
    public float? MouseY { get; set; }
    public bool Crosshair { get; set; } = true;

    /// <summary>Cruz de otro gráfico vinculado: instante y (si es el mismo instrumento) precio.</summary>
    public DateTime? LinkedTime { get; set; }
    public double? LinkedPrice { get; set; }
    public ChartDrawing? Preview { get; set; }
    public string? Message { get; set; }

    /// <summary>Orden que se está arrastrando y el precio donde quedaría.</summary>
    public Order? DragOrder { get; set; }
    public decimal DragPrice { get; set; }

    /// <summary>Stop/objetivo que se está arrastrando desde la posición o una orden pendiente.</summary>
    public BracketDrag? BracketDrag { get; set; }

    /// <summary>Zonas que empiezan un arrastre de stop/objetivo (las arma el dibujo de cada cuadro).</summary>
    public List<BracketHandle> Handles { get; } = new();

    /// <summary>Botones rápidos sobre etiquetas de órdenes/posición (× cancelar/cerrar, BE, ⇄ revertir).</summary>
    public List<TradingActionHit> TradingActions { get; } = new();

    /// <summary>Rectángulos completos de las etiquetas de órdenes activas (arrastrar o doble clic para editar).</summary>
    public List<OrderPillHit> OrderPills { get; } = new();

    /// <summary>Botón «+» junto al eje de precios para orden rápida en el nivel del cursor.</summary>
    public SKRect? QuickOrderPlusButton { get; set; }
    public decimal QuickOrderPlusPrice { get; set; }

    /// <summary>Modo de orden directa desde el gráfico (clic directo, largo/corto por riesgo).</summary>
    public ChartOrderMode OrderMode { get; set; }

    /// <summary>Teclas modificadoras actuales (para previsualizar orden con Alt / Shift+Alt).</summary>
    public InputModifiers CurrentModifiers { get; set; }

    /// <summary>Cantidad actual del gráfico (mostrada en la vista previa de orden directa).</summary>
    public decimal DirectOrderQty { get; set; }

    /// <summary>Presupuesto de riesgo activo en moneda si el gráfico está en modo «por riesgo».</summary>
    public decimal? DirectOrderRiskAmount { get; set; }

    /// <summary>Botón para volver a lo último (abajo a la derecha) si el gráfico está corrido hacia atrás.</summary>
    public SKRect? GoLatestButton { get; set; }

    /// <summary>Zonas clicables de la leyenda: ocultar, configurar o quitar indicadores y plegar la lista.</summary>
    public List<LegendHit> Legend { get; } = new();

    /// <summary>La ✕ de la etiqueta de la operación resaltada (saca el resaltado).</summary>
    public SKRect? FocusTradeClose { get; set; }

    /// <summary>Botón «A» abajo del eje de precios: escala automática (como en TradingView).</summary>
    public SKRect? AutoScaleButton { get; set; }

    /// <summary>Rectángulo de zoom (Ctrl + arrastre): se amplía a lo que encierra al soltar.</summary>
    public SKRect? ZoomBox { get; set; }

    /// <summary>Hora y zona horaria en la esquina del eje de tiempo (clic: elegir la zona horaria, como en TradingView).</summary>
    public SKRect? TimeZoneButton { get; set; }

    /// <summary>Dibujar con un gesto: cuánto se llenó el anillo de mantener apretado (0 a 1) y dónde.</summary>
    public float? InkHold { get; set; }

    public SKPoint InkHoldAt { get; set; }

    /// <summary>El trazo que se está haciendo con el gesto (en píxeles).</summary>
    public IReadOnlyList<SKPoint>? InkStroke { get; set; }

    /// <summary>Los dibujos que el garabato que se está haciendo va a borrar (se ven apagados).</summary>
    public HashSet<ChartDrawing>? InkVictims { get; set; }

    /// <summary>Medición con Shift + arrastre (queda hasta el próximo clic; no se guarda).</summary>
    public ChartDrawing? Measure { get; set; }
}

public enum LegendAction
{
    Name,
    ToggleVisible,
    Settings,
    Remove,
    Collapse,
}

/// <summary>Zona clicable de la leyenda del gráfico.</summary>
public sealed record LegendHit(SKRect Rect, IndicatorSlot? Slot, LegendAction Action, StrategyOverlay? Strategy = null);

/// <summary>
/// Arrastre de stop/objetivo. Entry = null: desde la posición abierta. Pending + Index: mueve un stop
/// (−1) u objetivo adjunto a una orden pendiente. Role = None: lo decide el lado donde se suelta.
/// </summary>
public sealed record BracketDrag(Order? Entry, BracketRole Role, PendingBracket? Pending = null, int Index = -1);

/// <summary>Zona del gráfico que inicia un arrastre (botones SL/TP o la línea de la posición).</summary>
public sealed record BracketHandle(SKRect Rect, BracketDrag Drag, bool IsButton);

/// <summary>Modo activo de colocación directa de órdenes sobre el gráfico.</summary>
public enum ChartOrderMode
{
    Off,
    DirectOrder,
    RiskLong,
    RiskShort,
}

/// <summary>Acción rápida ejecutada desde los botones integrados en las etiquetas de trading del gráfico.</summary>
public enum ChartPillAction
{
    CancelOrder,
    RemovePendingBracket,
    ClosePosition,
    ReversePosition,
    BreakevenPosition,
}

/// <summary>Botón clicable sobre una etiqueta de orden, bracket o posición en el gráfico.</summary>
public sealed record TradingActionHit(SKRect Rect, ChartPillAction Action, Order? Order = null, PendingBracket? Pending = null, int PendingIndex = -1);

/// <summary>Etiqueta de una orden activa sobre el gráfico (para hit-test de arrastre y doble clic).</summary>
public sealed record OrderPillHit(SKRect Rect, Order Order);

/// <summary>Dibuja un gráfico completo sobre un SKCanvas (sin depender de la UI).</summary>
public sealed partial class ChartRenderer : IDisposable
{
    private static readonly SKPathEffect? Dash3x3 = RenderContext.GetCachedDash(new[] { 3f, 3f });
    private static readonly SKPathEffect? Dash4x3 = RenderContext.GetCachedDash(new[] { 4f, 3f });
    private static readonly SKPathEffect? Dash4x4 = RenderContext.GetCachedDash(new[] { 4f, 4f });
    private static readonly SKPathEffect? Dash6x4 = RenderContext.GetCachedDash(new[] { 6f, 4f });
    private static readonly SKPathEffect? Dash2x3 = RenderContext.GetCachedDash(new[] { 2f, 3f });

    private readonly FootprintRenderer _footprint = new();
    private readonly LiquidityHeatmapRenderer _heatmap = new();
    private readonly CandleRenderer _candles = new();
    private readonly SeriesRenderer _series = new();
    private readonly SKPaint _fill = new() { IsAntialias = false, Style = SKPaintStyle.Fill };
    private readonly SKPaint _stroke = new() { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
    private readonly SKPaint _text = new() { IsAntialias = true };
    private RenderContext? _pooledCtx;

    private SKPicture? _staticPicture;
    private StaticCacheKey _staticKey;
    private List<(float X, string Text, bool Major)> _cachedTimeTicks = new();
    private bool _disposed;
    public long StaticCacheHits { get; private set; }
    public long StaticCacheMisses { get; private set; }

    public void InvalidateCache() { _staticPicture?.Dispose(); _staticPicture = null; _staticKey = default; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _staticPicture?.Dispose();
        _staticPicture = null;
        _pooledCtx?.Dispose();
        _pooledCtx = null;
        _footprint.Dispose();
        _heatmap.Dispose();
        _candles.Dispose();
        _series.Dispose();
        _stroke.PathEffect = null;
        _fill.Dispose();
        _stroke.Dispose();
        _text.Dispose();
    }

    private readonly record struct StaticCacheKey(
        int WidthBits, int HeightBits, long StaticVersion, int SeriesCount, int TradesCount, long TradesGen,
        int PriceStep, long LastTimeTicks, long LastCloseTicks, long LastHighTicks, long LastLowTicks,
        decimal LastVolume, decimal LastDelta, int FirstVisible, int LastVisible,
        long BarWidthBits, long ScrollBarsBits, long MainTopBits, long MainBottomBits, int StructuralHash);

    private static StaticCacheKey BuildStaticKey(ChartModel model, ChartLayout layout, float width, float height)
    {
        var series = model.Series;
        var last = series.Count > 0 ? series[^1] : null;
        var hc = new HashCode();
        hc.Add(model.Settings.Style); hc.Add(model.Settings.PriceStep); hc.Add(model.Settings.ShowGrid);
        hc.Add(model.Settings.ShowLiquidityHeatmap); hc.Add(model.Settings.HeatmapOpacity); hc.Add(model.Settings.ShowSessionLines);
        hc.Add(model.Settings.ShowLastPriceLine); hc.Add(model.Settings.ShowTradeMarks);
        hc.Add(model.Settings.TimeZoneId); hc.Add(model.Settings.BlindReplay);
        hc.Add(model.Theme.BackgroundTop); hc.Add(model.Theme.BackgroundBottom);
        hc.Add(model.Theme.UpCandle); hc.Add(model.Theme.DownCandle);
        hc.Add((model.Settings.ShowLiquidityHeatmap || model.Indicators.Count > 0) ? model.Data.Liquidity.Generation : 0L);
        hc.Add(model.CaptureDrawnLinesOnce);
        hc.Add(model.Indicators.Count);
        bool trackTrades = false;
        for (int i = 0; i < model.Indicators.Count; i++)
        {
            var s = model.Indicators[i];
            hc.Add(s.Visible); hc.Add(s.NeedsRecalc); hc.Add(s.Error);
            if (s.Visible && (s.WantsTrades || s.WantsCumulative)) trackTrades = true;
        }
        hc.Add(model.SubPanels.Count);
        for (int i = 0; i < layout.Panels.Count; i++) { var p = layout.Panels[i]; hc.Add(p.Rect.Top); hc.Add(p.Rect.Bottom); hc.Add(p.Top); hc.Add(p.Bottom); }
        hc.Add(model.Strategies.Count);
        for (int i = 0; i < model.Strategies.Count; i++) { var st = model.Strategies[i]; hc.Add(st.Visible); hc.Add(st.Signals.Count); hc.Add(st.Lines.Count); hc.Add(st.Shapes.Count); }
        hc.Add(model.TradeMarks.Count); hc.Add(model.TradeLinks.Count);
        return new StaticCacheKey(
            BitConverter.SingleToInt32Bits(width), BitConverter.SingleToInt32Bits(height), model.StaticVersion,
            series.Count, trackTrades ? model.Data.Trades.Count : 0, model.Data.Trades.Generation, series.PriceStep,
            last?.Time.Ticks ?? 0, last?.CloseTicks ?? 0, last?.HighTicks ?? 0, last?.LowTicks ?? 0,
            last?.Volume ?? 0m, last?.Delta ?? 0m, layout.FirstVisible, layout.LastVisible,
            BitConverter.DoubleToInt64Bits(layout.BarWidth), BitConverter.DoubleToInt64Bits(layout.ScrollBars),
            BitConverter.DoubleToInt64Bits(layout.Main.Top), BitConverter.DoubleToInt64Bits(layout.Main.Bottom), hc.ToHashCode());
    }

    public ChartLayout Render(SKCanvas canvas, ChartModel model, float width, float height, ChartRenderState? state = null)
    {
        state ??= new ChartRenderState();
        var layout = ComputeLayout(model, width, height);
        if (_disposed) return layout;
        _inkVictims = state.InkVictims;
        _measure = state.Measure;
        state.Legend.Clear();
        state.GoLatestButton = null;
        state.FocusTradeClose = null;
        state.QuickOrderPlusButton = null;
        var t = model.Theme;
        model.LastLayout = layout;
        model.ChartInfo.Region = new Rectangle(0, 0, (int)width, (int)height);

        var key = BuildStaticKey(model, layout, width, height);
        List<(float X, string Text, bool Major)> timeTicks;

        if (_staticPicture != null && key == _staticKey)
        {
            StaticCacheHits++;
            timeTicks = _cachedTimeTicks;
            canvas.DrawPicture(_staticPicture);
        }
        else
        {
            StaticCacheMisses++;
            model.StaticRenderVersion++;
            timeTicks = ComputeTimeTicks(model, layout);
            _cachedTimeTicks = timeTicks;
            _staticPicture?.Dispose();
            using var recorder = new SKPictureRecorder();
            var sc = recorder.BeginRecording(new SKRect(0, 0, width, height));

            using (var bgShader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, height), new[] { t.BackgroundTop, t.BackgroundBottom }, SKShaderTileMode.Clamp))
            using (var bg = new SKPaint { Shader = bgShader })
            {
                sc.DrawRect(0, 0, width, height, bg);
            }

            var axisLabels = new List<AxisLabel>();
            foreach (var panel in layout.Panels)
            {
                sc.Save();
                sc.ClipRect(panel.Rect);
                if (model.Settings.ShowGrid) DrawGrid(sc, model, layout, panel, timeTicks);
                if (panel.IsPrice) DrawMainPanelStatic(sc, model, layout, panel, axisLabels);
                else DrawSubPanel(sc, model, layout, panel, axisLabels);
                sc.Restore();

                DrawCustomRenders(sc, model, layout, panel, width, height, above: true);
            }

            model.CaptureDrawnLinesOnce = false;

            _stroke.Color = t.PanelSeparator;
            _stroke.StrokeWidth = 1;
            foreach (var p in layout.Panels.Skip(1))
                sc.DrawLine(0, MathF.Floor(p.Rect.Top) + 0.5f, width, MathF.Floor(p.Rect.Top) + 0.5f, _stroke);

            DrawPriceAxis(sc, model, layout, axisLabels);
            if (model.Strategies.Count > 0) DrawStrategySignals(sc, model, layout);
            if (model.Settings.ShowTradeMarks) DrawTradeMarks(sc, model, layout);

            _staticPicture = recorder.EndRecording();
            _staticKey = key;
            canvas.DrawPicture(_staticPicture);
        }

        DrawUserDrawings(canvas, model, layout, state);

        if (model.FocusTrade != null) DrawFocusTrade(canvas, model, layout, state);
        if (model.HighlightedLine != null) DrawHighlightedLine(canvas, model, layout);
        DrawTrading(canvas, model, layout, state);
        DrawTimeAxis(canvas, model, layout, timeTicks, state);
        DrawPanelTitles(canvas, model, layout, state);
        if (model.Settings.ShowInfoPanel) DrawInfo(canvas, model, layout, state);
        if (state.Crosshair) DrawCrosshair(canvas, model, layout, state);
        DrawOverlay(canvas, model, layout, state);
        DrawGoLatest(canvas, model, layout, state);
        DrawAutoScale(canvas, model, layout, state);
        if (state.ZoomBox is { } zb)
        {
            using var zf = new SKPaint { Color = model.Theme.Crosshair.WithAlpha(40), Style = SKPaintStyle.Fill };
            using var zs = new SKPaint { Color = model.Theme.Crosshair, Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = true, PathEffect = Dash4x3 };
            canvas.DrawRect(zb, zf);
            canvas.DrawRect(zb, zs);
        }

        DrawInk(canvas, model, layout, state);
        model.ClearDirty();
        return layout;
    }

    // =================================================================== distribución

    public static ChartLayout ComputeLayout(ChartModel model, float width, float height)
    {
        var vp = model.Viewport;
        var series = model.Series;
        float axisW = ChartLayout.PriceAxisWidth, timeH = ChartLayout.TimeAxisHeight;
        var plot = new SKRect(0, 0, Math.Max(50, width - axisW), Math.Max(50, height - timeH));

        // limita el desplazamiento
        // (con barras muy anchas o un gráfico angosto entran menos de 3 y el mínimo pasaba al máximo)
        double visibleBars = plot.Width / vp.BarWidth;
        double maxScroll = Math.Max(0, series.Count + vp.RightMarginBars - 3);
        vp.ScrollBars = Math.Clamp(vp.ScrollBars, Math.Min(-(visibleBars - 3), maxScroll), maxScroll);

        var layout = new ChartLayout
        {
            Bounds = new SKRect(0, 0, width, height),
            Plot = plot,
            PriceAxis = new SKRect(plot.Right, 0, width, plot.Bottom),
            TimeAxis = new SKRect(0, plot.Bottom, plot.Right, height),
            Count = series.Count,
            BarWidth = vp.BarWidth,
            BarSpacing = vp.BarSpacing,
            ScrollBars = vp.ScrollBars,
            RightMarginBars = vp.RightMarginBars,
        };

        layout.FirstVisible = Math.Max(0, layout.BarAt(plot.Left + (float)(vp.BarWidth * 0.35)));
        layout.LastVisible = Math.Min(series.Count - 1, layout.BarAt(plot.Right));
        if (layout.LastVisible < layout.FirstVisible) layout.LastVisible = layout.FirstVisible - 1;

        // alturas de paneles
        double totalRatio = model.SubPanels.Sum(p => p.HeightRatio);
        double scale = totalRatio > 0.65 ? 0.65 / totalRatio : 1;
        float y = plot.Top;
        float mainH = (float)(plot.Height * (1 - totalRatio * scale));
        var main = new PanelLayout(layout, new SKRect(plot.Left, y, plot.Right, y + mainH), true)
        {
            RowSize = series.RowSize,
            RowCenterOf = p => series.RowCenter(series.PriceToRow(p)),
        };
        layout.Panels.Add(main);
        y += mainH;
        foreach (var sp in model.SubPanels)
        {
            float h = (float)(plot.Height * sp.HeightRatio * scale);
            layout.Panels.Add(new PanelLayout(layout, new SKRect(plot.Left, y, plot.Right, y + h), false)
            {
                SubPanel = sp,
                RowSize = series.RowSize,
                RowCenterOf = p => series.RowCenter(series.PriceToRow(p)),
            });
            y += h;
        }

        ComputeMainRange(model, layout, main);
        foreach (var p in layout.Panels.Skip(1)) ComputeSubRange(model, layout, p);
        return layout;
    }

    private static void ComputeMainRange(ChartModel model, ChartLayout layout, PanelLayout main)
    {
        var vp = model.Viewport;
        var series = model.Series;
        bool footprint = model.Settings.Style == ChartStyle.Footprint;
        double row = (double)series.RowSize;

        if (!vp.AutoScale && vp.PriceTop > vp.PriceBottom)
        {
            main.Top = vp.PriceTop;
            main.Bottom = vp.PriceBottom;
            return;
        }

        double min = double.MaxValue, max = double.MinValue;
        for (int i = Math.Max(0, layout.FirstVisible); i <= Math.Min(layout.LastVisible, series.Count - 1); i++)
        {
            var c = series[i];
            if (c.Trades == 0) continue;
            double hi = (double)series.TicksToPrice(c.HighTicks), lo = (double)series.TicksToPrice(c.LowTicks);
            if (footprint)
            {
                hi = (double)series.RowCenter(series.RowOf(c.HighTicks)) + row / 2;
                lo = (double)series.RowCenter(series.RowOf(c.LowTicks)) - row / 2;
            }

            if (hi > max) max = hi;
            if (lo < min) min = lo;
        }

        var overlay = model.Indicators.Where(s => s.Panel == null && s.Visible);
        var (imin, imax) = SeriesRenderer.ValueRange(overlay, layout.FirstVisible, layout.LastVisible, true);
        if (min != double.MaxValue && imin != double.MaxValue)
        {
            // los indicadores amplían la escala solo si no la deforman demasiado
            double span = Math.Max(max - min, row * 4);
            if (imin > min - span * 1.5) min = Math.Min(min, imin);
            if (imax < max + span * 1.5) max = Math.Max(max, imax);
        }

        if (min == double.MaxValue)
        {
            double last = (double)model.Data.LastPrice;
            if (last == 0) last = 100;
            min = last - row * 20;
            max = last + row * 20;
        }

        double rangeV = Math.Max(max - min, row * 6);
        double mid = (max + min) / 2;
        double margin = rangeV * 0.08;
        // el modo combinado escribe el delta arriba y el volumen abajo de cada vela: deja lugar
        if (footprint && model.Settings.Layout.ShowTotals && main.Rect.Height > 100)
            margin += rangeV * 26 / main.Rect.Height;
        main.Top = mid + rangeV / 2 + margin;
        main.Bottom = mid - rangeV / 2 - margin;
        vp.PriceTop = main.Top;
        vp.PriceBottom = main.Bottom;
    }

    private static void ComputeSubRange(ChartModel model, ChartLayout layout, PanelLayout panel)
    {
        var slots = panel.SubPanel!.Slots;
        var (min, max) = SeriesRenderer.ValueRange(slots, layout.FirstVisible, layout.LastVisible, false);
        if (min == double.MaxValue)
        {
            min = 0;
            max = 1;
        }

        if (max - min < 1e-12)
        {
            double d = Math.Abs(max) > 0 ? Math.Abs(max) * 0.1 : 1;
            min -= d;
            max += d;
        }

        double margin = (max - min) * 0.1;
        panel.Top = max + margin;
        panel.Bottom = min - margin;
    }

    // =================================================================== paneles

    private void DrawMainPanelStatic(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout main, List<AxisLabel> axisLabels)
    {
        var slots = model.Indicators.Where(s => s.Panel == null).ToList();
        if (model.Settings.ShowLiquidityHeatmap) _heatmap.Render(canvas, model, layout, main);
        if (model.Settings.ShowSessionLines) DrawSessionLines(canvas, model, layout, main);

        _series.RenderBands(canvas, layout, main, slots);
        DrawCustomRendersCore(canvas, model, layout, main, slots, above: false);

        var paint = _series.CollectPaintBars(model, layout);
        var style = model.Settings.Style;

        // si un indicador dibuja sus propias velas (Heikin Ashi…), reemplazan a las del gráfico
        if (!SeriesRenderer.ChartReplacedByIndicator(model, layout))
        {
            var hidden = new HashSet<int>(paint.Where(kv => kv.Value.Alpha == 0).Select(kv => kv.Key));
            if (style == ChartStyle.Footprint && _footprint.CanShowClusters(model, main, layout.BarWidth))
                _footprint.Render(canvas, model, layout, main, _candles, hidden);
            else
                _candles.Render(canvas, model, layout, main, style == ChartStyle.Footprint ? ChartStyle.Candles : style, paint);
        }

        _series.RenderSeries(canvas, model, layout, main, slots, axisLabels);
        _series.RenderDrawingObjects(canvas, model, layout, main, slots);

        if (model.Settings.ShowLastPriceLine && model.Series.Count > 0)
        {
            var last = model.Series[^1];
            float y = MathF.Floor(main.Y(model.Series.TicksToPrice(last.CloseTicks))) + 0.5f;
            _stroke.Color = model.Theme.LastPriceLine;
            _stroke.PathEffect = Dash3x3;
            canvas.DrawLine(main.Rect.Left, y, main.Rect.Right, y, _stroke);
            _stroke.PathEffect = null;
        }
    }

    private void DrawUserDrawings(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        if (model.Settings.HideDrawings && _measure == null && state.Preview == null) return;
        int decimals = Instrument_Decimals(model);
        canvas.Save();
        canvas.ClipRect(layout.Main.Rect);
        if (!model.Settings.HideDrawings)
        {
            using var faded = _inkVictims is { Count: > 0 } ? new SKPaint { Color = SKColors.White.WithAlpha(60) } : null;
            foreach (var d in model.Drawings)
            {
                bool victim = faded != null && _inkVictims!.Contains(d);
                if (victim) canvas.SaveLayer(faded);
                d.Render(canvas, layout, model.Series, model.Theme, decimals, model.Data.Trades);
                if (victim) canvas.Restore();
            }
        }

        state.Preview?.Render(canvas, layout, model.Series, model.Theme, decimals, model.Data.Trades);
        _measure?.Render(canvas, layout, model.Series, model.Theme, decimals);
        canvas.Restore();
    }

    private HashSet<ChartDrawing>? _inkVictims;
    private ChartDrawing? _measure;

    /// <summary>Dibujar con un gesto: el anillo que se llena mientras se mantiene apretado y el trazo de tinta.</summary>
    private static void DrawInk(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        if (state.InkHold == null && state.InkStroke == null) return;
        var t = model.Theme;
        // tinta clara en el tema oscuro y oscura en el claro (como un lápiz sobre el gráfico)
        var bgMid = t.BackgroundTop;
        bool dark = (bgMid.Red + bgMid.Green + bgMid.Blue) / 3 < 128;
        var ink = dark ? new SKColor(255, 255, 255) : new SKColor(27, 28, 40);
        canvas.Save();
        canvas.ClipRect(layout.Main.Rect);
        if (state.InkHold is { } h)
        {
            var c = state.InkHoldAt;
            using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = ink.WithAlpha(30) };
            canvas.DrawCircle(c, 20, ring);
            ring.Color = ink.WithAlpha(200);
            using var arc = new SKPath();
            arc.AddArc(new SKRect(c.X - 20, c.Y - 20, c.X + 20, c.Y + 20), -90, 360 * Math.Clamp(h, 0, 1));
            canvas.DrawPath(arc, ring);
        }

        if (state.InkStroke is { Count: > 0 } pts)
        {
            using var pen = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, Color = ink.WithAlpha(230), StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
            if (pts.Count == 1)
            {
                pen.Style = SKPaintStyle.Fill;
                canvas.DrawCircle(pts[0], 2.2f, pen);
            }
            else
            {
                using var path = new SKPath();
                path.MoveTo(pts[0]);
                for (int i = 1; i < pts.Count; i++) path.LineTo(pts[i]);
                canvas.DrawPath(path, pen);
            }

            // la punta del lápiz
            using var tip = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = ink };
            canvas.DrawCircle(pts[^1], 3, tip);
            tip.Color = ink.WithAlpha(40);
            canvas.DrawCircle(pts[^1], 5, tip);
        }

        canvas.Restore();
    }

    private static int Instrument_Decimals(ChartModel model) => Market.Instrument.DecimalPlaces(model.Series.RowSize);

    private void DrawSubPanel(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout panel, List<AxisLabel> axisLabels)
    {
        var slots = panel.SubPanel!.Slots;
        _series.RenderBands(canvas, layout, panel, slots);
        DrawCustomRendersCore(canvas, model, layout, panel, slots, above: false);
        _series.RenderSeries(canvas, model, layout, panel, slots, axisLabels);
        _series.RenderDrawingObjects(canvas, model, layout, panel, slots);
    }

    private void DrawCustomRenders(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout panel, float width, float height, bool above)
    {
        var slots = panel.IsPrice ? model.Indicators.Where(s => s.Panel == null).ToList() : panel.SubPanel!.Slots;
        DrawCustomRendersCore(canvas, model, layout, panel, slots, above);
    }

    private static bool NeedsDrawnLineCapture(ChartModel model)
    {
        if (!model.LazyDrawnLineCapture || model.HighlightedLine != null || model.CaptureDrawnLinesOnce) return true;
        for (int i = 0; i < model.Alerts.Count; i++)
        {
            var a = model.Alerts[i];
            if (!a.Active) continue;
            if (a.Left.Line != null || a.Right.Line != null || a.Lower?.Line != null) return true;
        }

        return false;
    }

    private void DrawCustomRendersCore(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout panel, IList<IndicatorSlot> slots, bool above)
    {
        bool captureEnabled = panel.IsPrice && NeedsDrawnLineCapture(model);
        var fullRect = new Rectangle(0, 0, (int)layout.Bounds.Width, (int)layout.Bounds.Height);
        foreach (var slot in slots)
        {
            var ind = slot.Indicator;
            if (!slot.Visible || !ind.EnableCustomDrawing || ind.SubscribedLayouts == DrawingLayouts.None)
            {
                if (panel.IsPrice && !above && slot.DrawnLines.Count > 0)
                {
                    slot.DrawnLines = Array.Empty<DrawnLine>();
                    slot.DrawnGeneration++;
                    slot.CapturedStaticVersion = -1;
                }

                continue;
            }

            // en el panel de precio, los que no piden "encima del precio" van antes de las velas
            bool wantAbove = !panel.IsPrice || ind.DrawAbovePrice;
            if (wantAbove != above) continue;

            canvas.Save();
            canvas.ClipRect(new SKRect(panel.Rect.Left, panel.Rect.Top, layout.PriceAxis.Right, panel.Rect.Bottom));
            if (_pooledCtx == null) _pooledCtx = new RenderContext(canvas, fullRect);
            else _pooledCtx.Reset(canvas, fullRect);
            var ctx = _pooledCtx;
            // captura bajo demanda: solo corre si hay alertas activas sobre líneas dibujadas o menú contextual/resaltado
            var capture = captureEnabled ? new DrawnLineCapture(model, layout, panel) : null;
            if (capture != null)
            {
                ctx.LineRecorder = capture.Line;
                ctx.TextRecorder = capture.Text;
                panel.YRecorder = capture.Convert;
            }

            try
            {
                if ((ind.SubscribedLayouts & DrawingLayouts.Historical) != 0) ind.HostRender(ctx, DrawingLayouts.Historical);
                if ((ind.SubscribedLayouts & DrawingLayouts.LatestBar) != 0) ind.HostRender(ctx, DrawingLayouts.LatestBar);
                if ((ind.SubscribedLayouts & DrawingLayouts.Final) != 0) ind.HostRender(ctx, DrawingLayouts.Final);

                ctx.ResetClip();
            }
            catch (Exception ex)
            {
                if (slot.Error == null) this.LogError($"Error dibujando {ind.Name}: {ex.Message}", ex);
                slot.Error = ex.Message;
            }
            finally
            {
                ctx.LineRecorder = null;
                ctx.TextRecorder = null;
                panel.YRecorder = null;
            }

            if (capture != null)
            {
                try
                {
                    slot.DrawnLines = capture.Finish();
                }
                catch (Exception ex)
                {
                    this.LogError($"Líneas de {ind.Name}: {ex.Message}", ex);
                    slot.DrawnLines = Array.Empty<DrawnLine>();
                }

                slot.DrawnGeneration++;
                slot.CapturedStaticVersion = model.StaticRenderVersion;
            }

            canvas.Restore();
        }
    }

    private void DrawSessionLines(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout main)
    {
        var series = model.Series;
        _stroke.Color = model.Theme.NewSession;
        _stroke.PathEffect = Dash4x4;
        for (int i = Math.Max(1, layout.FirstVisible); i <= layout.LastVisible; i++)
        {
            if (!series.Session.IsNewSession(series[i - 1].Time, series[i].Time)) continue;
            float x = MathF.Floor(layout.LeftX(i)) + 0.5f;
            canvas.DrawLine(x, layout.Plot.Top, x, layout.Plot.Bottom, _stroke);
        }

        _stroke.PathEffect = null;
    }

    // =================================================================== grilla y ejes

    private static double NiceStep(double raw)
    {
        if (raw <= 0) return 1;
        double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
            if (mag * m >= raw) return mag * m;
        return mag * 10;
    }

    private static double PriceStepFor(PanelLayout panel, double minPx)
    {
        double perPx = panel.Range / Math.Max(1, panel.Rect.Height);
        double raw = perPx * minPx;
        if (!panel.IsPrice) return NiceStep(raw);
        double row = (double)panel.RowSize;
        double step = NiceStep(raw);
        // múltiplo del tamaño de fila
        if (row > 0) step = Math.Max(row, Math.Ceiling(step / row) * row);
        return step;
    }

    private void DrawGrid(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout panel, List<(float X, string Text, bool Major)> timeTicks)
    {
        _stroke.Color = model.Theme.Grid;
        _stroke.StrokeWidth = 1;
        double step = PriceStepFor(panel, 52);
        double start = Math.Ceiling(panel.Bottom / step) * step;
        for (double v = start; v <= panel.Top; v += step)
        {
            float y = MathF.Floor(panel.Y(v)) + 0.5f;
            canvas.DrawLine(panel.Rect.Left, y, panel.Rect.Right, y, _stroke);
        }

        foreach (var (x, _, _) in timeTicks)
        {
            float xx = MathF.Floor(x) + 0.5f;
            canvas.DrawLine(xx, panel.Rect.Top, xx, panel.Rect.Bottom, _stroke);
        }
    }

    private void DrawPriceAxis(SKCanvas canvas, ChartModel model, ChartLayout layout, List<AxisLabel> extraLabels)
    {
        var t = model.Theme;
        var axis = layout.PriceAxis;
        _fill.Color = t.AxisBackground;
        canvas.DrawRect(new SKRect(axis.Left, 0, layout.Bounds.Right, layout.Bounds.Bottom), _fill);
        _stroke.Color = t.AxisLine;
        canvas.DrawLine(MathF.Floor(axis.Left) + 0.5f, 0, MathF.Floor(axis.Left) + 0.5f, layout.Bounds.Bottom, _stroke);

        var font = RenderContext.GetFont(t.FontFamily, 11, false, false);
        _text.Color = t.AxisText;
        foreach (var panel in layout.Panels)
        {
            double step = PriceStepFor(panel, 52);
            double start = Math.Ceiling(panel.Bottom / step) * step;
            int dec = panel.IsPrice ? Market.Instrument.DecimalPlaces(model.Series.RowSize) : DecimalsForStep(step);
            for (double v = start; v <= panel.Top; v += step)
            {
                float y = panel.Y(v);
                if (y < panel.Rect.Top + 6 || y > panel.Rect.Bottom - 6) continue;
                string s = v.ToString("F" + dec, CultureInfo.InvariantCulture);
                if (!panel.IsPrice && Math.Abs(v) >= 100000) s = VolumeFormat.Compact((decimal)v, 1);
                canvas.DrawUiText(s, axis.Left + 6, y - font.Metrics.Ascent / 2 - font.Metrics.Descent / 2, font, _text);
                _stroke.Color = t.AxisLine;
                canvas.DrawLine(axis.Left, MathF.Floor(y) + 0.5f, axis.Left + 3, MathF.Floor(y) + 0.5f, _stroke);
            }
        }

        // etiquetas de valores actuales de indicadores
        foreach (var l in extraLabels) DrawAxisTag(canvas, layout, l.Y, l.Text, l.Background, l.Foreground, font);

        // último precio
        if (model.Series.Count > 0)
        {
            var last = model.Series[^1];
            var main = layout.Main;
            decimal price = model.Series.TicksToPrice(last.CloseTicks);
            float y = main.Y(price);
            if (y >= main.Rect.Top && y <= main.Rect.Bottom)
            {
                bool up = last.CloseTicks >= last.OpenTicks;
                var bg = up ? t.LastPriceUp : t.LastPriceDown;
                DrawAxisTag(canvas, layout, y, model.Instrument.FormatPrice(price), bg, SKColors.Black, RenderContext.GetFont(t.FontFamily, 11, true, false));
            }
        }
    }

    /// <summary>
    /// Operaciones propias: un triángulo en cada ejecución (verde compra ▲, rojo venta ▼, con la cantidad) y una
    /// línea punteada de la entrada a la salida de cada operación cerrada (verde si ganó, roja si perdió).
    /// </summary>
    private void DrawTradeMarks(SKCanvas canvas, ChartModel model, ChartLayout layout)
    {
        var series = model.Series;
        if (series.Count == 0 || (model.TradeMarks.Count == 0 && model.TradeLinks.Count == 0)) return;
        var t = model.Theme;
        var main = layout.Main;
        var plot = main.Rect;
        var firstTime = series[0].Time;
        float X(DateTime time)
        {
            int bar = time < firstTime ? -1 : series.FindBar(time);
            return bar < 0 ? float.NaN : layout.CenterX(bar);
        }

        canvas.Save();
        canvas.ClipRect(plot);
        TradeLinePaint(model.Settings);
        foreach (var link in model.TradeLinks)
        {
            float x0 = X(link.OpenTime), x1 = X(link.CloseTime);
            if (float.IsNaN(x0) || float.IsNaN(x1) || Math.Max(x0, x1) < plot.Left || Math.Min(x0, x1) > plot.Right) continue;
            _stroke.Color = link.Pnl >= 0 ? t.TradeWin : t.TradeLoss;
            canvas.DrawLine(x0, main.Y(link.OpenPrice), x1, main.Y(link.ClosePrice), _stroke);
        }

        _stroke.PathEffect = null;
        _stroke.StrokeCap = SKStrokeCap.Butt;
        _stroke.StrokeWidth = 1;
        var font = RenderContext.GetFont(t.FontFamily, 9.5f, true, false);
        float size = (float)Math.Clamp(layout.BarWidth * 0.35, 5, 8);
        bool labels = layout.BarWidth >= 14;
        using var path = new SKPath();
        foreach (var m in model.TradeMarks)
        {
            float x = X(m.Time);
            if (float.IsNaN(x) || x < plot.Left - size || x > plot.Right + size) continue;
            float y = main.Y(m.Price);
            if (y < plot.Top - size || y > plot.Bottom + size) continue;
            // la punta toca el precio: compra desde abajo, venta desde arriba
            path.Reset();
            if (m.Buy)
            {
                path.MoveTo(x, y);
                path.LineTo(x - size, y + size * 1.6f);
                path.LineTo(x + size, y + size * 1.6f);
            }
            else
            {
                path.MoveTo(x, y);
                path.LineTo(x - size, y - size * 1.6f);
                path.LineTo(x + size, y - size * 1.6f);
            }

            path.Close();
            _fill.Color = m.Buy ? t.PositionLong : t.PositionShort;
            canvas.DrawPath(path, _fill);
            _stroke.Color = new SKColor(0, 0, 0, 160);
            canvas.DrawPath(path, _stroke);
            if (!labels) continue;
            string q = (m.Buy ? "+" : "−") + m.Quantity.ToString("0.####", CultureInfo.InvariantCulture);
            _text.Color = m.Buy ? t.PositionLong : t.PositionShort;
            float ty = m.Buy ? y + size * 1.6f + font.Spacing : y - size * 1.6f - 3;
            canvas.DrawUiText(q, x - RenderContext.MeasureWidth(font, q) / 2, ty, font, _text);
        }

        canvas.Restore();
    }

    /// <summary>
    /// La operación elegida en una lista: recuadro de la entrada a la salida (verde si ganó, rojo si perdió), el peor y el
    /// mejor precio por el que pasó (MAE / MFE, punteados), flecha en la entrada, cruz en la salida y una etiqueta.
    /// </summary>
    private void DrawFocusTrade(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        var f = model.FocusTrade!;
        var series = model.Series;
        if (series.Count == 0) return;
        int b0 = f.EntryTime < series[0].Time ? -1 : series.FindBar(f.EntryTime);
        int b1 = series.FindBar(f.ExitTime);
        if (b0 < 0 || b1 < 0) return;
        var t = model.Theme;
        var main = layout.Main;
        var plot = main.Rect;
        float half = (float)Math.Max(2, layout.BarWidth / 2);
        float x0 = layout.CenterX(b0) - half, x1 = layout.CenterX(b1) + half;
        if (x1 < plot.Left || x0 > plot.Right) return;

        // peor y mejor precio dentro de la operación (con las velas)
        decimal lo = Math.Min(f.EntryPrice, f.ExitPrice), hi = Math.Max(f.EntryPrice, f.ExitPrice);
        var inst = model.Instrument;
        for (int i = b0; i <= b1 && i < series.Count; i++)
        {
            var c = series[i];
            if (c.Trades == 0) continue;
            lo = Math.Min(lo, inst.FromTicks(c.LowTicks));
            hi = Math.Max(hi, inst.FromTicks(c.HighTicks));
        }

        var win = f.Pnl >= 0 ? t.TradeWin : t.TradeLoss;
        float yEntry = main.Y(f.EntryPrice), yExit = main.Y(f.ExitPrice);
        canvas.Save();
        canvas.ClipRect(plot);
        _fill.Color = win.WithAlpha(38);
        canvas.DrawRect(new SKRect(x0, Math.Min(yEntry, yExit), x1, Math.Max(yEntry, yExit)), _fill);
        _stroke.Color = win.WithAlpha(200);
        _stroke.StrokeWidth = 1.5f;
        _stroke.PathEffect = null;
        canvas.DrawRect(new SKRect(x0, Math.Min(yEntry, yExit), x1, Math.Max(yEntry, yExit)), _stroke);

        // MAE / MFE: el extremo en contra y el extremo a favor
        decimal adverse = f.IsLong ? lo : hi, favorable = f.IsLong ? hi : lo;
        _stroke.StrokeWidth = 1.2f;
        _stroke.PathEffect = Dash3x3;
        var font = RenderContext.GetFont(t.FontFamily, 10f, true, false);
        float yAdverse = main.Y(adverse), yFavorable = main.Y(favorable);
        void Level(float y, float labelY, SKColor color, string label)
        {
            _stroke.Color = color;
            canvas.DrawLine(x0, y, x1, y, _stroke);
            _text.Color = color;
            float w = RenderContext.MeasureWidth(font, label);
            // a la derecha del recuadro si entra; si no (operación pegada al borde), a la izquierda
            float lx = x1 + 4 + w <= plot.Right ? x1 + 4 : Math.Max(plot.Left + 2, x0 - 4 - w);
            canvas.DrawUiText(label, lx, labelY + font.Size / 3, font, _text);
        }

        // si los dos niveles quedan muy cerca, las etiquetas se separan
        float gap = font.Size + 2;
        float la = yAdverse, lf = yFavorable;
        if (Math.Abs(la - lf) < gap)
        {
            float mid = (la + lf) / 2;
            bool adverseBelow = f.IsLong;
            la = adverseBelow ? mid + gap / 2 : mid - gap / 2;
            lf = adverseBelow ? mid - gap / 2 : mid + gap / 2;
        }

        Level(yAdverse, la, t.TradeLoss, "MAE " + model.Instrument.FormatPrice(adverse));
        Level(yFavorable, lf, t.TradeWin, "MFE " + model.Instrument.FormatPrice(favorable));
        _stroke.PathEffect = null;

        // entrada (flecha) y salida (cruz)
        float size = 7;
        using (var path = new SKPath())
        {
            float xe = layout.CenterX(b0);
            float dir = f.IsLong ? 1 : -1;
            path.MoveTo(xe, yEntry + dir * 2);
            path.LineTo(xe - size, yEntry + dir * (size * 1.8f + 2));
            path.LineTo(xe + size, yEntry + dir * (size * 1.8f + 2));
            path.Close();
            _fill.Color = f.IsLong ? t.PositionLong : t.PositionShort;
            canvas.DrawPath(path, _fill);
        }

        float xx = layout.CenterX(b1);
        _stroke.Color = win;
        _stroke.StrokeWidth = 2.2f;
        canvas.DrawLine(xx - 6, yExit - 6, xx + 6, yExit + 6, _stroke);
        canvas.DrawLine(xx - 6, yExit + 6, xx + 6, yExit - 6, _stroke);

        // etiqueta arriba del recuadro, con una ✕ para sacar el resaltado
        var labelFont = RenderContext.GetFont(t.FontFamily, 11f, true, false);
        const float closeW = 20;
        float w = RenderContext.MeasureWidth(labelFont, f.Label) + 14 + closeW;
        float ly = Math.Max(plot.Top + 4, Math.Min(main.Y(hi), Math.Min(yEntry, yExit)) - 26);
        float lx = Math.Clamp(x0, plot.Left + 4, Math.Max(plot.Left + 4, plot.Right - w - 4));
        using var box = new SKRoundRect(new SKRect(lx, ly, lx + w, ly + 20), 5);
        _fill.Color = t.BackgroundBottom.WithAlpha(235);
        canvas.DrawRoundRect(box, _fill);
        _stroke.Color = win;
        _stroke.StrokeWidth = 1;
        canvas.DrawRoundRect(box, _stroke);
        _text.Color = win;
        canvas.DrawUiText(f.Label, lx + 7, ly + 14, labelFont, _text);
        float cx = lx + w - closeW / 2 - 2, cy = ly + 10;
        _stroke.Color = win.WithAlpha(90);
        canvas.DrawLine(lx + w - closeW - 2, ly + 4, lx + w - closeW - 2, ly + 16, _stroke);
        bool over = state.MouseX is { } mx && state.MouseY is { } my && mx >= lx + w - closeW - 2 && mx <= lx + w && my >= ly && my <= ly + 20;
        _stroke.Color = over ? t.TradeLoss : win;
        _stroke.StrokeWidth = over ? 2f : 1.6f;
        canvas.DrawLine(cx - 4, cy - 4, cx + 4, cy + 4, _stroke);
        canvas.DrawLine(cx - 4, cy + 4, cx + 4, cy - 4, _stroke);
        state.FocusTradeClose = new SKRect(lx + w - closeW - 4, ly - 2, lx + w + 2, ly + 22);
        _stroke.StrokeWidth = 1;
        canvas.Restore();
    }

    /// <summary>Grosor y trazo de las líneas entrada → salida (configurables en el gráfico).</summary>
    private void TradeLinePaint(ChartSettings s)
    {
        float w = (float)Math.Clamp(s.TradeLineWidth, 0.5, 8);
        _stroke.StrokeWidth = w;
        _stroke.StrokeCap = s.TradeLineStyle == TradeLineStyle.Dotted ? SKStrokeCap.Round : SKStrokeCap.Butt;
        _stroke.PathEffect = s.TradeLineStyle switch
        {
            TradeLineStyle.Dashed => RenderContext.GetCachedDash(new[] { 4f + w * 2, 3f + w * 1.5f }),
            TradeLineStyle.Dotted => RenderContext.GetCachedDash(new[] { 0.1f, w * 2.5f + 1.5f }),
            _ => null,
        };
    }

    /// <summary>
    /// Operaciones de las estrategias puestas en el gráfico: flecha en la entrada (▲ compra abajo, ▼ venta arriba) con su
    /// nombre, una cruz en la salida con el resultado, y una línea punteada entre las dos (verde si ganó, roja si perdió).
    /// </summary>
    private void DrawStrategySignals(SKCanvas canvas, ChartModel model, ChartLayout layout)
    {
        var series = model.Series;
        if (series.Count == 0) return;
        var t = model.Theme;
        var main = layout.Main;
        var plot = main.Rect;
        var firstTime = series[0].Time;
        float X(DateTime time)
        {
            int bar = time < firstTime ? -1 : series.FindBar(time);
            return bar < 0 ? float.NaN : layout.CenterX(bar);
        }

        canvas.Save();
        canvas.ClipRect(plot);
        var font = RenderContext.GetFont(t.FontFamily, 9.5f, true, false);
        float size = (float)Math.Clamp(layout.BarWidth * 0.45, 6, 10);
        bool labels = layout.BarWidth >= 7;
        using var path = new SKPath();
        foreach (var st in model.Strategies)
        {
            if (!st.Visible) continue;
            if (st.Lines.Count > 0 || st.Shapes.Count > 0) DrawStrategyShapes(canvas, model, layout, st);
            TradeLinePaint(model.Settings);
            foreach (var link in st.Links)
            {
                float x0 = X(link.OpenTime), x1 = X(link.CloseTime);
                if (float.IsNaN(x0) || float.IsNaN(x1) || Math.Max(x0, x1) < plot.Left || Math.Min(x0, x1) > plot.Right) continue;
                _stroke.Color = link.Pnl >= 0 ? t.TradeWin : t.TradeLoss;
                canvas.DrawLine(x0, main.Y(link.OpenPrice), x1, main.Y(link.ClosePrice), _stroke);
            }

            _stroke.PathEffect = null;
            _stroke.StrokeCap = SKStrokeCap.Butt;
            foreach (var sg in st.Signals)
            {
                float x = X(sg.Time);
                if (float.IsNaN(x) || x < plot.Left - size || x > plot.Right + size) continue;
                float y = main.Y(sg.Price);
                if (y < plot.Top - 40 || y > plot.Bottom + 40) continue;
                var color = sg.Buy ? t.PositionLong : t.PositionShort;
                float ty;
                if (sg.Entry)
                {
                    // flecha con la punta en el precio de entrada, del color de la estrategia por dentro
                    path.Reset();
                    float dir = sg.Buy ? 1 : -1;
                    path.MoveTo(x, y + dir * 2);
                    path.LineTo(x - size, y + dir * (size * 1.8f + 2));
                    path.LineTo(x - size * 0.35f, y + dir * (size * 1.8f + 2));
                    path.LineTo(x - size * 0.35f, y + dir * (size * 3f + 2));
                    path.LineTo(x + size * 0.35f, y + dir * (size * 3f + 2));
                    path.LineTo(x + size * 0.35f, y + dir * (size * 1.8f + 2));
                    path.LineTo(x + size, y + dir * (size * 1.8f + 2));
                    path.Close();
                    _fill.Color = st.Color.WithAlpha(230);
                    canvas.DrawPath(path, _fill);
                    _stroke.StrokeWidth = 1.3f;
                    _stroke.Color = color;
                    canvas.DrawPath(path, _stroke);
                    ty = sg.Buy ? y + size * 3f + 2 + font.Spacing : y - size * 3f - 5;
                }
                else
                {
                    // salida: una cruz en el precio
                    _stroke.StrokeWidth = 2f;
                    _stroke.Color = st.Color;
                    float c = size * 0.75f;
                    canvas.DrawLine(x - c, y - c, x + c, y + c, _stroke);
                    canvas.DrawLine(x - c, y + c, x + c, y - c, _stroke);
                    ty = sg.Buy ? y + c + font.Spacing : y - c - 4;
                }

                if (!labels || sg.Label.Length == 0) continue;
                _text.Color = sg.Entry ? st.Color : color;
                canvas.DrawUiText(sg.Label, x - RenderContext.MeasureWidth(font, sg.Label) / 2, ty, font, _text);
            }
        }

        _stroke.StrokeWidth = 1;
        canvas.Restore();
    }

    /// <summary>
    /// Lo que dibuja una estrategia: líneas continuas (vela a vela) y dibujos (rangos, líneas, niveles, marcas, textos).
    /// Solo se miran los que caen en la parte visible.
    /// </summary>
    private void DrawStrategyShapes(SKCanvas canvas, ChartModel model, ChartLayout layout, StrategyOverlay st)
    {
        var series = model.Series;
        var main = layout.Main;
        var plot = main.Rect;
        var t = model.Theme;
        int first = Math.Clamp(layout.FirstVisible, 0, series.Count - 1), last = Math.Clamp(layout.LastVisible, 0, series.Count - 1);
        var firstTime = series[0].Time;
        var fromTime = series[first].Time;
        var toTime = last + 1 < series.Count ? series[last + 1].Time : DateTime.MaxValue;
        float half = (float)Math.Max(1, layout.BarWidth / 2);
        float X(DateTime time)
        {
            if (time == DateTime.MinValue) return plot.Left - 2;
            if (time < firstTime) return layout.CenterX(0) - half * 2;
            int bar = series.FindBar(time);
            return layout.CenterX(Math.Max(0, bar));
        }

        void Dash(int dash, float width) => _stroke.PathEffect = dash switch
        {
            1 => RenderContext.GetCachedDash(new[] { 6f, 4f }, width),
            2 => RenderContext.GetCachedDash(new[] { 1.5f, 3f }, width),
            _ => null,
        };

        // líneas continuas
        using var path = new SKPath();
        foreach (var line in st.Lines)
        {
            var pts = line.Points;
            if (pts.Count == 0) continue;
            int lo = 0, hi = pts.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (pts[mid].Time < fromTime) lo = mid + 1;
                else hi = mid;
            }

            path.Reset();
            bool open = false;
            for (int i = Math.Max(0, lo - 1); i < pts.Count; i++)
            {
                var (time, value) = pts[i];
                if (value is not { } v)
                {
                    open = false;
                    continue;
                }

                float x = X(time), y = main.Y(v);
                if (!open) path.MoveTo(x, y);
                else path.LineTo(x, y);
                open = true;
                if (time > toTime) break;
            }

            _stroke.Color = line.Color;
            _stroke.StrokeWidth = line.Width;
            Dash(line.Dash, line.Width);
            canvas.DrawPath(path, _stroke);
        }

        _stroke.PathEffect = null;
        var font = RenderContext.GetFont(t.FontFamily, 10f, false, false);
        float size = (float)Math.Clamp(layout.BarWidth * 0.4, 5, 9);
        foreach (var sh in st.Shapes)
        {
            var tMin = sh.Time1 < sh.Time2 ? sh.Time1 : sh.Time2;
            var tMax = sh.Time1 < sh.Time2 ? sh.Time2 : sh.Time1;
            if (tMin > toTime) continue;
            if (!sh.ExtendRight && tMax < fromTime && tMax != DateTime.MinValue) continue;
            _stroke.Color = sh.Color;
            _stroke.StrokeWidth = sh.Width;
            switch (sh.Kind)
            {
                case StrategyShapeKind.Box:
                {
                    float x0 = X(tMin) - half, x1 = X(tMax) + half;
                    float y0 = main.Y(Math.Max(sh.Price1, sh.Price2)), y1 = main.Y(Math.Min(sh.Price1, sh.Price2));
                    var r = new SKRect(x0, y0, x1, y1);
                    if (sh.FillAlpha > 0)
                    {
                        _fill.Color = sh.Color.WithAlpha(sh.FillAlpha);
                        canvas.DrawRect(r, _fill);
                    }

                    Dash(sh.Dash, sh.Width);
                    canvas.DrawRect(r, _stroke);
                    _stroke.PathEffect = null;
                    if (sh.Text.Length > 0)
                    {
                        _text.Color = sh.Color;
                        canvas.DrawUiText(sh.Text, x0 + 4, y0 - 4, font, _text);
                    }

                    break;
                }
                case StrategyShapeKind.Line:
                    Dash(sh.Dash, sh.Width);
                    canvas.DrawLine(X(sh.Time1), main.Y(sh.Price1), X(sh.Time2), main.Y(sh.Price2), _stroke);
                    _stroke.PathEffect = null;
                    break;
                case StrategyShapeKind.HorizontalLine:
                {
                    float x0 = Math.Max(plot.Left, X(sh.Time1)), y = MathF.Floor(main.Y(sh.Price1)) + 0.5f;
                    Dash(sh.Dash, sh.Width);
                    canvas.DrawLine(x0, y, plot.Right, y, _stroke);
                    _stroke.PathEffect = null;
                    if (sh.Text.Length > 0)
                    {
                        _text.Color = sh.Color;
                        float w = RenderContext.MeasureWidth(font, sh.Text);
                        canvas.DrawUiText(sh.Text, Math.Max(x0 + 4, plot.Right - w - 6), y - 4, font, _text);
                    }

                    break;
                }
                case StrategyShapeKind.Marker:
                {
                    float x = X(sh.Time1), y = main.Y(sh.Price1);
                    _fill.Color = sh.Color;
                    float ty = y - size - 4;
                    switch (sh.Marker)
                    {
                        case StrategyMarker.ArrowUp:
                            path.Reset();
                            path.MoveTo(x, y + 2);
                            path.LineTo(x - size, y + size * 1.7f + 2);
                            path.LineTo(x + size, y + size * 1.7f + 2);
                            path.Close();
                            canvas.DrawPath(path, _fill);
                            ty = y + size * 1.7f + 4 + font.Spacing;
                            break;
                        case StrategyMarker.ArrowDown:
                            path.Reset();
                            path.MoveTo(x, y - 2);
                            path.LineTo(x - size, y - size * 1.7f - 2);
                            path.LineTo(x + size, y - size * 1.7f - 2);
                            path.Close();
                            canvas.DrawPath(path, _fill);
                            ty = y - size * 1.7f - 6;
                            break;
                        case StrategyMarker.Square:
                            canvas.DrawRect(new SKRect(x - size * 0.7f, y - size * 0.7f, x + size * 0.7f, y + size * 0.7f), _fill);
                            break;
                        case StrategyMarker.Diamond:
                            path.Reset();
                            path.MoveTo(x, y - size);
                            path.LineTo(x + size * 0.8f, y);
                            path.LineTo(x, y + size);
                            path.LineTo(x - size * 0.8f, y);
                            path.Close();
                            canvas.DrawPath(path, _fill);
                            break;
                        case StrategyMarker.Cross:
                            _stroke.StrokeWidth = 2;
                            canvas.DrawLine(x - size * 0.7f, y - size * 0.7f, x + size * 0.7f, y + size * 0.7f, _stroke);
                            canvas.DrawLine(x - size * 0.7f, y + size * 0.7f, x + size * 0.7f, y - size * 0.7f, _stroke);
                            break;
                        default:
                            canvas.DrawCircle(x, y, size * 0.7f, _fill);
                            break;
                    }

                    if (sh.Text.Length > 0 && layout.BarWidth >= 5)
                    {
                        _text.Color = sh.Color;
                        canvas.DrawUiText(sh.Text, x - RenderContext.MeasureWidth(font, sh.Text) / 2, ty, font, _text);
                    }

                    break;
                }
                case StrategyShapeKind.Text:
                {
                    _text.Color = sh.Color;
                    float x = X(sh.Time1), y = main.Y(sh.Price1);
                    canvas.DrawUiText(sh.Text, x - RenderContext.MeasureWidth(font, sh.Text) / 2, y, font, _text);
                    break;
                }
            }
        }

        _stroke.StrokeWidth = 1;
        _stroke.PathEffect = null;
    }

    /// <summary>Órdenes activas y posición de la cuenta del gráfico (líneas + etiquetas).</summary>
    private static readonly SKColor StopColor = new(240, 82, 90);
    private static readonly SKColor TargetColor = new(38, 194, 129);

    private void DrawTrading(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        state.Handles.Clear();
        state.TradingActions.Clear();
        state.OrderPills.Clear();
        var acc = model.Account;
        if (acc == null) return;
        var t = model.Theme;
        var main = layout.Main;
        var inst = model.Instrument;
        var br = model.Brackets;
        var font = RenderContext.GetFont(t.FontFamily, 10.5f, true, false);
        var inv = CultureInfo.InvariantCulture;
        float mx = state.MouseX ?? -1, my = state.MouseY ?? -1;
        canvas.Save();
        canvas.ClipRect(new SKRect(main.Rect.Left, main.Rect.Top, layout.Bounds.Right, main.Rect.Bottom));

        string Qty(decimal q) => q.ToString("0.####", inv);
        string Money(decimal v) => v.ToString("+0.00;-0.00;0.00", inv);
        string DeltaTicks(decimal from, decimal to)
        {
            if (inst.TickSize <= 0 || from == to) return "";
            int dt = (int)Math.Round((to - from) / inst.TickSize);
            return dt == 0 ? "" : $" ({dt:+0;-0}t)";
        }

        // dibuja una línea con su etiqueta y (si corresponde) botón × integrado; devuelve el rectángulo de la etiqueta
        SKRect? Line(decimal price, SKColor color, string label, bool dashed, bool ghost, TradingActionHit? closeAction = null)
        {
            float y = MathF.Floor(main.Y(price)) + 0.5f;
            if (y < main.Rect.Top || y > main.Rect.Bottom) return null;
            var c = ghost ? color.WithAlpha(115) : color;
            _stroke.Color = c;
            _stroke.StrokeWidth = ghost ? 1f : 1.2f;
            _stroke.PathEffect = dashed ? Dash6x4 : null;
            canvas.DrawLine(main.Rect.Left, y, main.Rect.Right, y, _stroke);
            _stroke.PathEffect = null;
            _stroke.StrokeWidth = 1f;

            float h = font.Spacing + 4;
            float closeW = closeAction != null && !ghost ? h : 0;
            float w = RenderContext.MeasureWidth(font, label) + 12;
            float rightEdge = main.Rect.Right - 8;
            var r = new SKRect(rightEdge - closeW - w, y - h / 2, rightEdge - closeW, y + h / 2);

            if (closeW > 0)
            {
                var full = new SKRect(r.Left, r.Top, rightEdge, r.Bottom);
                var closeRect = new SKRect(r.Right, r.Top, rightEdge, r.Bottom);
                bool hoverClose = closeRect.Contains(mx, my);
                _fill.Color = c;
                canvas.DrawRoundRect(full, 3, 3, _fill);
                _fill.Color = hoverClose ? new SKColor(220, 48, 56, 255) : new SKColor(12, 16, 26, 210);
                canvas.DrawRoundRect(closeRect, 3, 3, _fill);
                _stroke.Color = c;
                canvas.DrawLine(r.Right, r.Top + 2, r.Right, r.Bottom - 2, _stroke);
                // cruz ×
                float cx = closeRect.MidX, cy = closeRect.MidY;
                _stroke.Color = hoverClose ? SKColors.White : new SKColor(230, 235, 245);
                _stroke.StrokeWidth = 1.4f;
                canvas.DrawLine(cx - 3.2f, cy - 3.2f, cx + 3.2f, cy + 3.2f, _stroke);
                canvas.DrawLine(cx - 3.2f, cy + 3.2f, cx + 3.2f, cy - 3.2f, _stroke);
                _stroke.StrokeWidth = 1f;
                state.TradingActions.Add(closeAction! with { Rect = closeRect });
            }
            else
            {
                _fill.Color = c;
                canvas.DrawRoundRect(r, 3, 3, _fill);
            }

            _text.Color = SKColors.Black;
            canvas.DrawUiText(label, r.Left + 6, y - font.Metrics.Ascent / 2 - font.Metrics.Descent / 2, font, _text);
            DrawAxisTag(canvas, layout, y, inst.FormatPrice(price), c, SKColors.Black, font);
            return r;
        }

        // botón compacto junto a una etiqueta (SL/TP arrastrables o BE/⇄ clicables)
        float PillButton(float rightX, float top, float bottom, string text, SKColor color, out SKRect rect)
        {
            float w = RenderContext.MeasureWidth(font, text) + 10;
            rect = new SKRect(rightX - w, top, rightX, bottom);
            bool hover = rect.Contains(mx, my);
            _fill.Color = hover ? color.WithAlpha(45) : new SKColor(12, 16, 26, 235);
            canvas.DrawRoundRect(rect, 3, 3, _fill);
            _stroke.Color = color;
            canvas.DrawRoundRect(rect, 3, 3, _stroke);
            _text.Color = hover ? SKColors.White : color;
            canvas.DrawUiText(text, rect.Left + 5, rect.MidY - font.Metrics.Ascent / 2 - font.Metrics.Descent / 2, font, _text);
            return rect.Left - 4;
        }

        // botones "SL" y "TP" a la izquierda de una etiqueta: se arrastran para poner stop u objetivo
        float Buttons(SKRect label, Order? entry)
        {
            float x = label.Left - 4;
            foreach (var (role, text, color) in new[] { (BracketRole.Target, "TP", TargetColor), (BracketRole.StopLoss, "SL", StopColor) })
            {
                x = PillButton(x, label.Top, label.Bottom, text, color, out var r);
                state.Handles.Add(new BracketHandle(r, new BracketDrag(entry, role), true));
            }

            return x;
        }

        void Band(decimal price, BracketDrag drag)
        {
            float y = main.Y(price);
            state.Handles.Add(new BracketHandle(new SKRect(main.Rect.Left, y - 5, main.Rect.Right, y + 5), drag, false));
        }

        // cross trading: la posición y las órdenes son de otro instrumento (mirás ES, ejecutás MES) y se aclara cuál
        string other = acc.Instrument.Key != inst.Key ? acc.Instrument.Symbol + " · " : "";
        var pos = acc.Position;
        bool hasPosition = pos != null && pos.Volume != 0;
        if (hasPosition)
        {
            var label = Line(pos!.AveragePrice, pos.Volume > 0 ? t.PositionLong : t.PositionShort,
                $"{other}{(pos.Volume > 0 ? "LARGO" : "CORTO")} {Qty(Math.Abs(pos.Volume))} · {Money(pos.UnrealizedPnL)}",
                false, false, new TradingActionHit(SKRect.Empty, ChartPillAction.ClosePosition));
            if (label is { } lr && br != null)
            {
                float x = Buttons(lr, null);
                x = PillButton(x, lr.Top, lr.Bottom, "BE", new SKColor(242, 181, 58), out var beRect);
                state.TradingActions.Add(new TradingActionHit(beRect, ChartPillAction.BreakevenPosition));
                PillButton(x, lr.Top, lr.Bottom, "⇄", new SKColor(150, 175, 220), out var revRect);
                state.TradingActions.Add(new TradingActionHit(revRect, ChartPillAction.ReversePosition));
            }
            if (br != null) Band(pos.AveragePrice, new BracketDrag(null, BracketRole.None));
        }

        foreach (var o in acc.ActiveOrders)
        {
            bool dragging = ReferenceEquals(o, state.DragOrder);
            decimal price = o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price;
            var role = br?.RoleOf(o) ?? BracketRole.None;
            SKColor color;
            string BuildOrderLabel(decimal px, bool showDelta)
            {
                string dt = showDelta ? DeltaTicks(price, px) : "";
                if (role == BracketRole.StopLoss)
                {
                    decimal pnl = br!.PnLAt(px, o.Unfilled);
                    string rrText = "";
                    if (showDelta && br.Targets.FirstOrDefault() is { } tpOrder)
                    {
                        decimal reward = Math.Abs(br.PnLAt(BracketManager.PriceOf(tpOrder), o.Unfilled));
                        decimal risk = Math.Abs(pnl);
                        if (risk > 0 && reward > 0) rrText = $" · 1:{(reward / risk).ToString("0.00", inv)}";
                    }

                    return $"{other}SL {Qty(o.Unfilled)} · {Money(pnl)}{dt}{rrText}";
                }

                if (role == BracketRole.Target)
                {
                    int n = br!.TargetNumber(o);
                    decimal pnl = br.PnLAt(px, o.Unfilled);
                    string rrText = "";
                    if (showDelta && br.StopLoss is { } slOrder)
                    {
                        decimal risk = Math.Abs(br.PnLAt(BracketManager.PriceOf(slOrder), o.Unfilled));
                        decimal reward = Math.Abs(pnl);
                        if (risk > 0 && reward > 0) rrText = $" · 1:{(reward / risk).ToString("0.00", inv)}";
                    }

                    return $"{other}TP{(n > 0 ? n.ToString(inv) : "")} {Qty(o.Unfilled)} · {Money(pnl)}{dt}{rrText}";
                }

                string kind = o.Type == OrderTypes.Stop ? "STP" : "LMT";
                return $"{other}{kind} {(o.Direction == OrderDirections.Buy ? "COMPRA" : "VENTA")} {Qty(o.Unfilled)}{dt}";
            }

            color = role switch
            {
                BracketRole.StopLoss => StopColor,
                BracketRole.Target => TargetColor,
                _ => o.Direction == OrderDirections.Buy ? t.BuyOrder : t.SellOrder,
            };

            var lr = Line(price, color, BuildOrderLabel(price, showDelta: false), role == BracketRole.None || dragging, dragging,
                dragging ? null : new TradingActionHit(SKRect.Empty, ChartPillAction.CancelOrder, Order: o));
            if (lr is { } pillRect && !dragging) state.OrderPills.Add(new OrderPillHit(pillRect, o));
            if (dragging && state.DragPrice > 0)
                Line(state.DragPrice, color, BuildOrderLabel(state.DragPrice, showDelta: true), false, false);

            // orden de entrada: botones para adjuntarle stop/objetivo y sus brackets pendientes
            if (role != BracketRole.None || o.ReduceOnly || br == null) continue;
            bool entryLike = !hasPosition || (o.Direction == OrderDirections.Buy) == (pos!.Volume > 0);
            if (!entryLike) continue;
            if (lr is { } r && !dragging) Buttons(r, o);
            if (br.PendingFor(o) is not { } pb) continue;
            decimal entry = dragging && state.DragPrice > 0 ? state.DragPrice : pb.EntryPrice;
            if (pb.StopTicks is int st)
            {
                decimal sp = !dragging && pb.FixedStopPrice is > 0 ? pb.FixedStopPrice.Value : entry - pb.Side * st * inst.TickSize;
                Line(sp, StopColor, $"SL al llenar · {st}t · {Money(br.PnLAt(sp, o.Unfilled, entry, pb.Side))}", true, true,
                    dragging ? null : new TradingActionHit(SKRect.Empty, ChartPillAction.RemovePendingBracket, Pending: pb, PendingIndex: -1));
                Band(sp, new BracketDrag(o, BracketRole.StopLoss, pb, -1));
            }

            for (int i = 0; i < pb.Targets.Count; i++)
            {
                var tg = pb.Targets[i];
                decimal tp = !dragging && pb.Targets.Count == 1 && pb.FixedTargetPrice is > 0 ? pb.FixedTargetPrice.Value : entry + pb.Side * tg.Ticks * inst.TickSize;
                string pct = pb.Targets.Count > 1 ? $" {tg.Percent.ToString("0.#", inv)}%" : "";
                decimal tpQty = o.Unfilled * tg.Percent / 100m;
                Line(tp, TargetColor, $"TP{i + 1}{pct} al llenar · {tg.Ticks}t · {Money(br.PnLAt(tp, tpQty, entry, pb.Side))}", true, true,
                    dragging ? null : new TradingActionHit(SKRect.Empty, ChartPillAction.RemovePendingBracket, Pending: pb, PendingIndex: i));
                Band(tp, new BracketDrag(o, BracketRole.Target, pb, i));
            }
        }

        // stop/objetivo que se está arrastrando
        if (state.BracketDrag is { } d && state.DragPrice > 0 && br != null)
        {
            decimal p = state.DragPrice;
            if (d.Entry == null && hasPosition)
            {
                decimal last = acc.LastPrice > 0 ? acc.LastPrice : pos!.AveragePrice;
                var role = d.Role != BracketRole.None ? d.Role : (p > last) == (pos!.Volume > 0) ? BracketRole.Target : BracketRole.StopLoss;
                bool sl = role == BracketRole.StopLoss;
                int distTicks = inst.TickSize > 0 ? (int)Math.Round(Math.Abs(p - pos!.AveragePrice) / inst.TickSize) : 0;
                decimal pnl = br.PnLAt(p);
                string rrText = "";
                if (sl && br.Targets.FirstOrDefault() is { } tpOrd)
                {
                    decimal rew = Math.Abs(br.PnLAt(BracketManager.PriceOf(tpOrd)));
                    if (Math.Abs(pnl) > 0 && rew > 0) rrText = $" · 1:{(rew / Math.Abs(pnl)).ToString("0.00", inv)}";
                }
                else if (!sl && br.StopLoss is { } slOrd)
                {
                    decimal rsk = Math.Abs(br.PnLAt(BracketManager.PriceOf(slOrd)));
                    if (rsk > 0 && Math.Abs(pnl) > 0) rrText = $" · 1:{(Math.Abs(pnl) / rsk).ToString("0.00", inv)}";
                }

                Line(p, sl ? StopColor : TargetColor, $"{(sl ? "SL" : "TP")} · {distTicks}t · {Money(pnl)}{rrText}", false, false);
            }
            else if (d.Entry != null)
            {
                var pb = d.Pending ?? br.PendingFor(d.Entry);
                decimal entry = pb?.EntryPrice ?? (d.Entry.Type == OrderTypes.Stop ? d.Entry.TriggerPrice : d.Entry.Price);
                int side = d.Entry.Direction == OrderDirections.Buy ? 1 : -1;
                int ticks = inst.TickSize > 0 ? (int)Math.Round((p - entry) / inst.TickSize) * side : 0;
                bool sl = d.Role == BracketRole.StopLoss || (d.Role == BracketRole.None && ticks < 0);
                decimal pnl = br.PnLAt(p, d.Entry.Unfilled, entry, side);
                Line(p, sl ? StopColor : TargetColor, $"{(sl ? "SL" : "TP")} al llenar · {Math.Abs(ticks)}t · {Money(pnl)}", false, false);
            }
        }

        canvas.Restore();
    }

    private static int DecimalsForStep(double step)
    {
        if (step >= 1) return 0;
        return Math.Min(6, (int)Math.Ceiling(-Math.Log10(step)));
    }

    private void DrawAxisTag(SKCanvas canvas, ChartLayout layout, float y, string text, SKColor bg, SKColor fg, SKFont font)
    {
        var axis = layout.PriceAxis;
        float h = font.Spacing + 4;
        var r = new SKRect(axis.Left + 1, y - h / 2, layout.Bounds.Right - 1, y + h / 2);
        _fill.Color = bg;
        canvas.DrawRect(r, _fill);
        _text.Color = fg;
        canvas.DrawUiText(text, axis.Left + 6, y - font.Metrics.Ascent / 2 - font.Metrics.Descent / 2, font, _text);
    }

    private static readonly (TimeSpan Step, string Format)[] TimeSteps =
    {
        (TimeSpan.FromSeconds(1), "HH:mm:ss"), (TimeSpan.FromSeconds(5), "HH:mm:ss"), (TimeSpan.FromSeconds(15), "HH:mm:ss"),
        (TimeSpan.FromSeconds(30), "HH:mm:ss"), (TimeSpan.FromMinutes(1), "HH:mm"), (TimeSpan.FromMinutes(2), "HH:mm"),
        (TimeSpan.FromMinutes(5), "HH:mm"), (TimeSpan.FromMinutes(10), "HH:mm"), (TimeSpan.FromMinutes(15), "HH:mm"),
        (TimeSpan.FromMinutes(30), "HH:mm"), (TimeSpan.FromHours(1), "HH:mm"), (TimeSpan.FromHours(2), "HH:mm"),
        (TimeSpan.FromHours(4), "HH:mm"), (TimeSpan.FromHours(6), "HH:mm"), (TimeSpan.FromHours(12), "HH:mm"),
        (TimeSpan.FromDays(1), "dd MMM"), (TimeSpan.FromDays(2), "dd MMM"), (TimeSpan.FromDays(7), "dd MMM"),
        (TimeSpan.FromDays(14), "dd MMM"), (TimeSpan.FromDays(30), "MMM yyyy"), (TimeSpan.FromDays(90), "MMM yyyy"),
        (TimeSpan.FromDays(365), "yyyy"),
    };

    private static List<(float X, string Text, bool Major)> ComputeTimeTicks(ChartModel model, ChartLayout layout)
    {
        var res = new List<(float, string, bool)>();
        var series = model.Series;
        if (series.Count == 0 || layout.LastVisible < layout.FirstVisible) return res;
        var tz = model.Settings.TimeZone;
        var es = TradingHub.Common.UiCulture.Current;

        // estimación de tiempo por píxel
        int f = layout.FirstVisible, l = layout.LastVisible;
        double spanSec = Math.Max(1, (series[l].Time - series[f].Time).TotalSeconds);
        double px = Math.Max(1, layout.CenterX(l) - layout.CenterX(f));
        double secPerPx = spanSec / px;
        var chosen = TimeSteps[^1];
        foreach (var ts in TimeSteps)
        {
            if (ts.Step.TotalSeconds / secPerPx >= 85)
            {
                chosen = ts;
                break;
            }
        }

        long stepTicks = chosen.Step.Ticks;
        DateTime? prevLocal = null;
        long prevBucket = long.MinValue;
        float lastX = float.MinValue;
        for (int i = f; i <= l; i++)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(series[i].Time, tz);
            long bucket = chosen.Step.TotalDays >= 28
                ? local.Year * 12 + local.Month
                : chosen.Step.TotalDays >= 1
                    ? (long)(local.Date.Ticks / stepTicks)
                    : (local.Ticks / stepTicks);
            if (bucket != prevBucket)
            {
                float x = layout.CenterX(i);
                bool major = prevLocal != null && local.Date != prevLocal.Value.Date;
                string text = major && chosen.Step < TimeSpan.FromDays(1) ? local.ToString("dd MMM", es) : local.ToString(chosen.Format, es);
                if (model.Settings.BlindReplay)
                {
                    // a ciegas: «Día 3» en vez de la fecha; las horas sí se ven
                    int dayN = (int)Math.Floor((series[i].Time - model.Settings.BlindReplayStart).TotalDays) + 1;
                    text = chosen.Step >= TimeSpan.FromDays(1) || major ? $"D{dayN}" : local.ToString("HH:mm", es);
                }

                if (x - lastX >= 60 && prevBucket != long.MinValue)
                {
                    res.Add((x, text, major));
                    lastX = x;
                }

                prevBucket = bucket;
            }

            prevLocal = local;
        }

        return res;
    }

    private void DrawTimeAxis(SKCanvas canvas, ChartModel model, ChartLayout layout, List<(float X, string Text, bool Major)> ticks, ChartRenderState state)
    {
        var t = model.Theme;
        var ax = layout.TimeAxis;
        _fill.Color = t.AxisBackground;
        canvas.DrawRect(ax, _fill);
        _stroke.Color = t.AxisLine;
        canvas.DrawLine(0, MathF.Floor(ax.Top) + 0.5f, layout.Bounds.Right, MathF.Floor(ax.Top) + 0.5f, _stroke);
        var font = RenderContext.GetFont(t.FontFamily, 11, false, false);
        var bold = RenderContext.GetFont(t.FontFamily, 11, true, false);
        foreach (var (x, text, major) in ticks)
        {
            var f = major ? bold : font;
            float w = RenderContext.MeasureWidth(f, text);
            _text.Color = major ? t.Text : t.AxisText;
            canvas.DrawUiText(text, x - w / 2, ax.Top + 16, f, _text);
        }

        // esquina: hora actual y zona horaria del gráfico (clic para cambiarla), como en TradingView
        var tz = model.Settings.TimeZone;
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        var off = tz.GetUtcOffset(DateTime.UtcNow);
        string offText = off == TimeSpan.Zero ? "UTC" : $"UTC{(off < TimeSpan.Zero ? "-" : "+")}{(int)Math.Abs(off.TotalHours)}{(off.Minutes != 0 ? ":" + Math.Abs(off.Minutes).ToString("00") : "")}";
        string label = $"{now:HH:mm} ({offText})";
        float lw = RenderContext.MeasureWidth(font, label);
        var corner = new SKRect(ax.Right + 4, ax.Top + 2, layout.Bounds.Right - 4, ax.Bottom - 2);
        _text.Color = t.AxisText;
        if (corner.Width >= lw + 6)
        {
            canvas.DrawUiText(label, corner.Right - lw - 3, ax.Top + 16, font, _text);
            state.TimeZoneButton = new SKRect(corner.Right - lw - 6, corner.Top, corner.Right, corner.Bottom);
        }
        else state.TimeZoneButton = null;
    }

    // =================================================================== títulos, info y cursor

    private void DrawPanelTitles(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        var t = model.Theme;
        var font = RenderContext.GetFont(t.FontFamily, 11, false, false);
        float mx = state.MouseX ?? -1, my = state.MouseY ?? -1;
        bool names = model.Settings.ShowIndicatorNames;
        foreach (var panel in layout.Panels.Skip(1))
        {
            float x = panel.Rect.Left + 6, y = panel.Rect.Top + 14;
            foreach (var slot in panel.SubPanel!.Slots)
            {
                string name = slot.Indicator.Name;
                float nameW = RenderContext.MeasureWidth(font, name);
                bool hover = new SKRect(x - 4, y - 12, x + nameW + 66, y + 5).Contains(mx, my);
                if (names || hover)
                {
                    if (hover) DrawLegendRowBack(canvas, t, new SKRect(x - 4, y - 12, x + nameW + 62, y + 5));
                    _text.Color = slot.Error != null ? new SKColor(255, 110, 110) : slot.Visible ? t.TextDim : t.TextDim.WithAlpha(110);
                    canvas.DrawUiText(name, x, y, font, _text);
                    state.Legend.Add(new LegendHit(new SKRect(x - 4, y - 12, x + nameW + 4, y + 5), slot, LegendAction.Name));
                    x += nameW + 8;
                    if (hover || !slot.Visible) x = DrawLegendIcons(canvas, state, slot, x, y, hover, t.TextDim) + 6;
                }

                if (slot.Visible)
                {
                    foreach (var s in slot.Indicator.DataSeries.OfType<ValueDataSeries>())
                    {
                        if (!s.Visible || s.VisualType == VisualMode.Hide || s.IsHidden && s.VisualType == VisualMode.OnlyValueOnAxis) continue;
                        int lastBar = Math.Min(s.Count, model.Series.Count) - 1;
                        if (lastBar < 0) continue;
                        string v = SeriesRenderer.FormatValue(model, panel, s[lastBar]);
                        _text.Color = (s.Colors.Has(lastBar) ? s.Colors[lastBar] : s.Color).ToSk();
                        canvas.DrawUiText(v, x, y, font, _text);
                        x += RenderContext.MeasureWidth(font, v) + 8;
                        if (x > panel.Rect.Right - 80) break;
                    }
                }

                if (slot.Error != null)
                {
                    _text.Color = new SKColor(255, 110, 110);
                    canvas.DrawUiText("⚠ " + slot.Error, x, y, font, _text);
                }

                x += 10;
            }
        }
    }

    private void DrawInfo(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        var t = model.Theme;
        var main = layout.Main;
        var series = model.Series;
        var settings = model.Settings;
        var title = RenderContext.GetFont(t.FontFamily, 13, true, false);
        var font = RenderContext.GetFont(t.FontFamily, 11, false, false);
        float x = main.Rect.Left + 8, y = main.Rect.Top + 18;

        if (settings.ShowLegendTitle)
        {
            _text.Color = t.Text;
            string head = settings.BlindReplay ? $"???  ·  {model.Period.DisplayName}" : $"{model.Instrument.Symbol}  ·  {model.Period.DisplayName}  ·  {model.Instrument.Exchange}";
            canvas.DrawUiText(head, x, y, title, _text);
            y += 17;
        }
        else
        {
            y -= 2;
        }

        if (settings.ShowLegendValues && series.Count > 0)
        {
            int bar = series.Count - 1;
            if (state.MouseX is float mx0 && state.MouseY is float my0 && layout.Plot.Contains(mx0, my0))
                bar = Math.Clamp(layout.BarAt(mx0), 0, series.Count - 1);
            var c = series[bar];
            var inst = model.Instrument;
            int vd = FootprintRenderer.ChooseDecimals(c.Volume, inst.VolumeDecimals);
            var parts = new (string Label, string Value, SKColor Color)[]
            {
                ("Ap", inst.FormatPrice(series.TicksToPrice(c.OpenTicks)), t.Text),
                ("Máx", inst.FormatPrice(series.TicksToPrice(c.HighTicks)), t.Text),
                ("Mín", inst.FormatPrice(series.TicksToPrice(c.LowTicks)), t.Text),
                ("Cie", inst.FormatPrice(series.TicksToPrice(c.CloseTicks)), c.CloseTicks >= c.OpenTicks ? t.UpCandle : t.DownCandle),
                ("Vol", VolumeFormat.Compact(c.Volume, vd), t.Text),
                ("Δ", (c.Delta > 0 ? "+" : "") + VolumeFormat.Compact(c.Delta, vd), c.Delta >= 0 ? t.Ask : t.Bid),
                ("Ops", c.Trades.ToString(CultureInfo.InvariantCulture), t.Text),
            };
            float total = parts.Sum(pt => RenderContext.MeasureWidth(font, pt.Label) + 4 + RenderContext.MeasureWidth(font, pt.Value) + 12);
            using (var back = new SKPaint { IsAntialias = true, Color = t.BackgroundTop.WithAlpha(215) })
                canvas.DrawRoundRect(new SKRect(x - 4, y - 12, x + total - 6, y + 5), 4, 4, back);
            foreach (var (label, value, color) in parts)
            {
                _text.Color = t.TextDim;
                canvas.DrawUiText(label, x, y, font, _text);
                x += RenderContext.MeasureWidth(font, label) + 4;
                _text.Color = color;
                canvas.DrawUiText(value, x, y, font, _text);
                x += RenderContext.MeasureWidth(font, value) + 12;
            }

            y += 16;
        }

        // indicadores superpuestos: uno por línea; al pasar el mouse aparecen ojo, ajustes y quitar (como TradingView)
        var overlay = model.Indicators.Where(s => s.Panel == null).ToList();
        if (overlay.Count == 0 && model.Strategies.Count == 0) return;
        x = main.Rect.Left + 8;
        float mx = state.MouseX ?? -1, my = state.MouseY ?? -1;
        var arrow = new SKRect(x - 2, y - 10, x + 9, y + 2);
        DrawLegendArrow(canvas, arrow.MidX, arrow.MidY, settings.ShowIndicatorNames, t.TextDim);
        state.Legend.Add(new LegendHit(Inflate(arrow, 4), null, LegendAction.Collapse));
        float nx = x + 14;
        if (!settings.ShowIndicatorNames)
        {
            _text.Color = t.TextDim.WithAlpha(150);
            int total = overlay.Count + model.Strategies.Count;
            string n = total == 1 ? "1 indicador" : $"{total} indicadores";
            canvas.DrawUiText(n, nx, y, font, _text);
            state.Legend.Add(new LegendHit(new SKRect(nx - 2, y - 11, nx + RenderContext.MeasureWidth(font, n) + 2, y + 4), null, LegendAction.Collapse));
            return;
        }

        foreach (var slot in overlay)
        {
            if (y > main.Rect.Bottom - 12) break;
            string name = slot.Indicator.Name + (slot.Error != null ? " ⚠" : "");
            float w = RenderContext.MeasureWidth(font, name);
            var row = new SKRect(nx - 4, y - 12, nx + w + 66, y + 5);
            bool hover = row.Contains(mx, my);
            if (hover) DrawLegendRowBack(canvas, t, new SKRect(nx - 4, y - 12, nx + w + 62, y + 5));
            _text.Color = slot.Error != null ? new SKColor(255, 110, 110) : slot.Visible ? t.TextDim : t.TextDim.WithAlpha(110);
            canvas.DrawUiText(name, nx, y, font, _text);
            state.Legend.Add(new LegendHit(new SKRect(nx - 4, y - 12, nx + w + 4, y + 5), slot, LegendAction.Name));
            if (hover || !slot.Visible) DrawLegendIcons(canvas, state, slot, nx + w + 8, y, hover, t.TextDim);
            y += 16;
        }

        // estrategias: como un indicador más, con su estado (visual o en vivo y en qué cuenta)
        foreach (var st in model.Strategies)
        {
            if (y > main.Rect.Bottom - 12) break;
            // (el ▶ no está en la fuente del gráfico: se dibuja el triángulo)
            string name = st.Name + (st.Status.Length > 0 ? " · " + st.Status : "") + (st.Error != null ? " (!)" : "");
            float w = RenderContext.MeasureWidth(font, name) + 12;
            var row = new SKRect(nx - 4, y - 12, nx + w + 66, y + 5);
            bool hover = row.Contains(mx, my);
            if (hover) DrawLegendRowBack(canvas, t, new SKRect(nx - 4, y - 12, nx + w + 62, y + 5));
            _text.Color = st.Error != null ? new SKColor(255, 110, 110) : st.Visible ? (st.Live ? st.Color : t.TextDim) : t.TextDim.WithAlpha(110);
            using (var tri = new SKPath())
            {
                tri.MoveTo(nx, y - 8.5f);
                tri.LineTo(nx + 7, y - 4.5f);
                tri.LineTo(nx, y - 0.5f);
                tri.Close();
                _fill.Color = st.Visible ? st.Color : st.Color.WithAlpha(110);
                canvas.DrawPath(tri, _fill);
            }

            canvas.DrawUiText(name, nx + 12, y, font, _text);
            state.Legend.Add(new LegendHit(new SKRect(nx - 4, y - 12, nx + w + 4, y + 5), null, LegendAction.Name, st));
            if (hover || !st.Visible) DrawLegendIcons(canvas, state, null, nx + w + 8, y, hover, t.TextDim, st);
            y += 16;
        }
    }

    private static SKRect Inflate(SKRect r, float d) => new(r.Left - d, r.Top - d, r.Right + d, r.Bottom + d);

    private static void DrawLegendRowBack(SKCanvas canvas, ChartTheme t, SKRect r)
    {
        using var p = new SKPaint { IsAntialias = true, Color = t.CrosshairLabelBack.WithAlpha(150) };
        canvas.DrawRoundRect(r, 4, 4, p);
    }

    /// <summary>Ojo (ocultar/mostrar) y, con el mouse encima, ajustes y quitar. Devuelve dónde terminan.</summary>
    private static float DrawLegendIcons(SKCanvas canvas, ChartRenderState state, IndicatorSlot? slot, float x, float y, bool hover, SKColor color, StrategyOverlay? strategy = null)
    {
        bool visible = slot?.Visible ?? strategy?.Visible ?? true;
        float cy = y - 4;
        using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f, Color = color, StrokeCap = SKStrokeCap.Round };
        // ojo
        float ex = x + 7;
        using (var path = new SKPath())
        {
            path.MoveTo(ex - 6, cy);
            path.QuadTo(ex, cy - 6.5f, ex + 6, cy);
            path.QuadTo(ex, cy + 6.5f, ex - 6, cy);
            canvas.DrawPath(path, p);
        }

        p.Style = SKPaintStyle.Fill;
        canvas.DrawCircle(ex, cy, 1.9f, p);
        p.Style = SKPaintStyle.Stroke;
        if (!visible) canvas.DrawLine(ex - 5.5f, cy + 5, ex + 5.5f, cy - 5, p);
        state.Legend.Add(new LegendHit(new SKRect(x - 2, cy - 8, x + 16, cy + 8), slot, LegendAction.ToggleVisible, strategy));
        if (!hover) return x + 16;

        // ajustes (engranaje)
        float gx = x + 25;
        canvas.DrawCircle(gx, cy, 3.3f, p);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            canvas.DrawLine(gx + (float)Math.Cos(a) * 4.4f, cy + (float)Math.Sin(a) * 4.4f, gx + (float)Math.Cos(a) * 6.1f, cy + (float)Math.Sin(a) * 6.1f, p);
        }

        state.Legend.Add(new LegendHit(new SKRect(gx - 8, cy - 8, gx + 8, cy + 8), slot, LegendAction.Settings, strategy));

        // quitar
        float cx = x + 43;
        canvas.DrawLine(cx - 4, cy - 4, cx + 4, cy + 4, p);
        canvas.DrawLine(cx - 4, cy + 4, cx + 4, cy - 4, p);
        state.Legend.Add(new LegendHit(new SKRect(cx - 8, cy - 8, cx + 8, cy + 8), slot, LegendAction.Remove, strategy));
        return cx + 8;
    }

    private static void DrawLegendArrow(SKCanvas canvas, float cx, float cy, bool expanded, SKColor color)
    {
        using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = color };
        using var path = new SKPath();
        if (expanded)
        {
            path.MoveTo(cx - 4, cy - 2);
            path.LineTo(cx + 4, cy - 2);
            path.LineTo(cx, cy + 3);
        }
        else
        {
            path.MoveTo(cx - 2, cy - 4);
            path.LineTo(cx + 3, cy);
            path.LineTo(cx - 2, cy + 4);
        }

        path.Close();
        canvas.DrawPath(path, p);
    }

    /// <summary>«A» abajo del eje de precios: prendida = escala automática; apagada (gris) = escala manual, clic para volver.</summary>
    private static void DrawAutoScale(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        state.AutoScaleButton = null;
        if (model.Series.Count == 0) return;
        var t = model.Theme;
        var axis = layout.PriceAxis;
        var r = new SKRect(axis.Left + 6, layout.Plot.Bottom - 24, axis.Left + 26, layout.Plot.Bottom - 6);
        bool on = model.Viewport.AutoScale;
        bool hover = state.MouseX is float mx && state.MouseY is float my && r.Contains(mx, my);
        using var back = new SKPaint { IsAntialias = true, Color = on ? t.CrosshairLabelBack.WithAlpha(hover ? (byte)255 : (byte)190) : t.CrosshairLabelBack.WithAlpha(hover ? (byte)150 : (byte)70) };
        canvas.DrawRoundRect(r, 4, 4, back);
        using var txt = new SKPaint { IsAntialias = true, Color = on ? t.CrosshairLabelText : t.CrosshairLabelText.WithAlpha(120) };
        using var font = new SKFont(SKTypeface.Default, 11) { Embolden = true };
        float w = font.MeasureUiText("A");
        canvas.DrawUiText("A", r.MidX - w / 2, r.MidY + 4, font, txt);
        state.AutoScaleButton = r;
    }

    /// <summary>Botón chiquito abajo a la derecha para volver a lo último cuando el gráfico está corrido hacia atrás.</summary>
    private static void DrawGoLatest(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        if (model.Viewport.ScrollBars < 2 || model.Series.Count == 0) return;
        var t = model.Theme;
        float bottom = layout.Plot.Bottom;
        var r = new SKRect(layout.Plot.Right - 40, bottom - 34, layout.Plot.Right - 12, bottom - 12);
        bool hover = state.MouseX is float mx && state.MouseY is float my && r.Contains(mx, my);
        using var back = new SKPaint { IsAntialias = true, Color = t.CrosshairLabelBack.WithAlpha(hover ? (byte)255 : (byte)205) };
        canvas.DrawRoundRect(r, 6, 6, back);
        using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.7f, Color = t.CrosshairLabelText, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        float cx = r.MidX, cy = r.MidY;
        using (var path = new SKPath())
        {
            path.MoveTo(cx - 7, cy - 4);
            path.LineTo(cx - 3, cy);
            path.LineTo(cx - 7, cy + 4);
            path.MoveTo(cx - 2, cy - 4);
            path.LineTo(cx + 2, cy);
            path.LineTo(cx - 2, cy + 4);
            canvas.DrawPath(path, p);
        }

        canvas.DrawLine(cx + 6, cy - 5, cx + 6, cy + 5, p);
        state.GoLatestButton = r;
    }

    /// <summary>La línea de indicador elegida con el clic derecho (para una alerta): resaltada como un dibujo elegido.</summary>
    private void DrawHighlightedLine(SKCanvas canvas, ChartModel model, ChartLayout layout)
    {
        if (model.HighlightedLine is { Line: not null })
        {
            DrawHighlightedPath(canvas, ChartAlertEngine.PixelsOf(model, layout, model.HighlightedLine), layout.Main);
            return;
        }

        if (ChartAlertEngine.LevelOf(model, model.HighlightedLine!) is not { } lv) return;
        var main = layout.Main;
        float y = ((TradingHub.Indicators.IChartContainer)main).GetYByPrice(lv.Price, false);
        if (y < main.Rect.Top || y > main.Rect.Bottom) return;
        float x0 = Math.Max(main.Rect.Left, layout.CenterX(Math.Max(0, lv.FromBar)) - (float)(model.Viewport.BarWidth / 2));
        float x1 = lv.ToBar == int.MaxValue ? main.Rect.Right : Math.Min(main.Rect.Right, layout.CenterX(lv.ToBar) + (float)(model.Viewport.BarWidth / 2));
        if (x1 <= x0) return;
        using var glow = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 6, Color = new SKColor(242, 181, 58, 90) };
        using var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = new SKColor(242, 181, 58, 255) };
        canvas.DrawLine(x0, y, x1, y, glow);
        canvas.DrawLine(x0, y, x1, y, line);
        using var dot = new SKPaint { IsAntialias = true, Color = new SKColor(242, 181, 58) };
        canvas.DrawCircle(x0, y, 3.5f, dot);
        canvas.DrawCircle(x1 - 1, y, 3.5f, dot);
    }

    /// <summary>Resalta una línea capturada de un indicador (cualquier forma: horizontal, inclinada o curva).</summary>
    private static void DrawHighlightedPath(SKCanvas canvas, PointF[] pts, PanelLayout main)
    {
        if (pts.Length < 2) return;
        canvas.Save();
        canvas.ClipRect(main.Rect);
        using var path = new SKPath();
        path.MoveTo(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Length; i++) path.LineTo(pts[i].X, pts[i].Y);
        using var glow = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 6, Color = new SKColor(242, 181, 58, 90) };
        using var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = new SKColor(242, 181, 58, 255) };
        canvas.DrawPath(path, glow);
        canvas.DrawPath(path, line);
        using var dot = new SKPaint { IsAntialias = true, Color = new SKColor(242, 181, 58) };
        canvas.DrawCircle(pts[0].X, pts[0].Y, 3.5f, dot);
        canvas.DrawCircle(pts[^1].X, pts[^1].Y, 3.5f, dot);
        canvas.Restore();
    }

    private void DrawCrosshair(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        if (state.MouseX is not float mx || state.MouseY is not float my)
        {
            DrawLinkedCrosshair(canvas, model, layout, state);
            return;
        }

        if (!layout.Plot.Contains(mx, my)) return;
        var t = model.Theme;
        var panel = layout.PanelAt(my);
        if (panel == null) return;

        int bar = layout.BarAt(mx);
        float cx = bar >= 0 && bar < model.Series.Count ? layout.CenterX(bar) : mx;
        _stroke.Color = t.Crosshair;
        _stroke.PathEffect = Dash4x3;
        canvas.DrawLine(MathF.Floor(cx) + 0.5f, layout.Plot.Top, MathF.Floor(cx) + 0.5f, layout.Plot.Bottom, _stroke);
        canvas.DrawLine(panel.Rect.Left, MathF.Floor(my) + 0.5f, panel.Rect.Right, MathF.Floor(my) + 0.5f, _stroke);
        _stroke.PathEffect = null;

        var font = RenderContext.GetFont(t.FontFamily, 11, true, false);
        double v = panel.ValueAt(my);
        decimal snappedPrice = panel.IsPrice
            ? (model.Settings.Style == ChartStyle.Footprint
                ? FootprintRowPrice(model, layout, (decimal)v)
                : model.Instrument.RoundPrice((decimal)v))
            : 0m;
        string label = panel.IsPrice
            ? model.Instrument.FormatPrice(snappedPrice)
            : SeriesRenderer.FormatValue(model, panel, (decimal)v);

        SKColor axisBg = t.CrosshairLabelBack;
        SKColor axisFg = t.CrosshairLabelText;

        // orden directa / por riesgo sobre el gráfico (previsualización en vivo + botón «+» junto al eje de precios)
        if (panel.IsPrice && model.Account != null && state.DragOrder == null && state.BracketDrag == null && snappedPrice > 0)
        {
            var main = layout.Main;
            var inst = model.Instrument;
            var inv = CultureInfo.InvariantCulture;
            var smallFont = RenderContext.GetFont(t.FontFamily, 10.5f, true, false);
            bool directPreview = state.OrderMode != ChartOrderMode.Off || (state.CurrentModifiers & InputModifiers.Alt) != 0;

            if (directPreview)
            {
                decimal last = model.Account.LastPrice > 0 ? model.Account.LastPrice : model.Data.LastPrice;
                bool isRiskLong = state.OrderMode == ChartOrderMode.RiskLong;
                bool isRiskShort = state.OrderMode == ChartOrderMode.RiskShort;
                bool stop = (state.CurrentModifiers & InputModifiers.Shift) != 0;
                OrderDirections dir = isRiskLong ? OrderDirections.Buy
                    : isRiskShort ? OrderDirections.Sell
                    : stop ? (snappedPrice >= last ? OrderDirections.Buy : OrderDirections.Sell)
                    : (snappedPrice <= last ? OrderDirections.Buy : OrderDirections.Sell);
                var previewCol = dir == OrderDirections.Buy ? t.BuyOrder : t.SellOrder;
                axisBg = previewCol;
                axisFg = SKColors.Black;

                float py = MathF.Floor(main.Y(snappedPrice)) + 0.5f;
                if (py >= main.Rect.Top && py <= main.Rect.Bottom)
                {
                    _stroke.Color = previewCol;
                    _stroke.StrokeWidth = 1.4f;
                    _stroke.PathEffect = Dash6x4;
                    canvas.DrawLine(main.Rect.Left, py, main.Rect.Right, py, _stroke);
                    _stroke.PathEffect = null;
                    _stroke.StrokeWidth = 1f;

                    string tag;
                    if (isRiskLong || isRiskShort)
                    {
                        string rAmt = state.DirectOrderRiskAmount is > 0 ? $" · Riesgo {state.DirectOrderRiskAmount.Value.ToString("0.##", inv)}" : "";
                        tag = $"{(isRiskLong ? "Largo por riesgo" : "Corto por riesgo")}{rAmt} · clic";
                    }
                    else
                    {
                        string kind = stop ? "STP" : "LMT";
                        string qtyTxt = state.DirectOrderQty > 0 ? $" {state.DirectOrderQty.ToString("0.####", inv)}" : "";
                        string hint = state.OrderMode == ChartOrderMode.DirectOrder && !stop ? " · Shift=STP" : "";
                        tag = $"{kind} {(dir == OrderDirections.Buy ? "COMPRA" : "VENTA")}{qtyTxt}{hint}";
                    }

                    float pw = RenderContext.MeasureWidth(smallFont, tag) + 12;
                    float ph = smallFont.Spacing + 4;
                    var pr = new SKRect(main.Rect.Right - pw - 26, py - ph / 2, main.Rect.Right - 26, py + ph / 2);
                    _fill.Color = previewCol;
                    canvas.DrawRoundRect(pr, 3, 3, _fill);
                    _text.Color = SKColors.Black;
                    canvas.DrawUiText(tag, pr.Left + 6, py - smallFont.Metrics.Ascent / 2 - smallFont.Metrics.Descent / 2, smallFont, _text);

                    // vista previa de SL y TP1 si la plantilla automática está encendida (en modo orden directa)
                    if (!isRiskLong && !isRiskShort && model.Brackets is { Template.Enabled: true } br)
                    {
                        int side = dir == OrderDirections.Buy ? 1 : -1;
                        if (br.Template.StopTicks > 0)
                        {
                            decimal sp = inst.RoundPrice(snappedPrice - side * br.Template.StopTicks * inst.TickSize);
                            float sy = MathF.Floor(main.Y(sp)) + 0.5f;
                            if (sy >= main.Rect.Top && sy <= main.Rect.Bottom)
                            {
                                _stroke.Color = StopColor.WithAlpha(150);
                                _stroke.PathEffect = Dash4x4;
                                canvas.DrawLine(main.Rect.Left, sy, main.Rect.Right, sy, _stroke);
                                _stroke.PathEffect = null;
                                decimal slPnl = state.DirectOrderQty > 0 ? br.PnLAt(sp, state.DirectOrderQty, snappedPrice, side) : 0;
                                string slTxt = state.DirectOrderQty > 0 ? $"SL {br.Template.StopTicks}t · {slPnl.ToString("+0.00;-0.00;0.00", inv)}" : $"SL {br.Template.StopTicks}t";
                                float sw = RenderContext.MeasureWidth(smallFont, slTxt) + 10;
                                var sr = new SKRect(main.Rect.Right - sw - 26, sy - ph / 2, main.Rect.Right - 26, sy + ph / 2);
                                _fill.Color = StopColor.WithAlpha(185);
                                canvas.DrawRoundRect(sr, 3, 3, _fill);
                                _text.Color = SKColors.Black;
                                canvas.DrawUiText(slTxt, sr.Left + 5, sy - smallFont.Metrics.Ascent / 2 - smallFont.Metrics.Descent / 2, smallFont, _text);
                            }
                        }

                        if (br.Template.Targets.FirstOrDefault(tg => tg.Ticks > 0) is { } tp1)
                        {
                            decimal tp = inst.RoundPrice(snappedPrice + side * tp1.Ticks * inst.TickSize);
                            float ty = MathF.Floor(main.Y(tp)) + 0.5f;
                            if (ty >= main.Rect.Top && ty <= main.Rect.Bottom)
                            {
                                _stroke.Color = TargetColor.WithAlpha(150);
                                _stroke.PathEffect = Dash4x4;
                                canvas.DrawLine(main.Rect.Left, ty, main.Rect.Right, ty, _stroke);
                                _stroke.PathEffect = null;
                                decimal tpPnl = state.DirectOrderQty > 0 ? br.PnLAt(tp, state.DirectOrderQty, snappedPrice, side) : 0;
                                string tpTxt = state.DirectOrderQty > 0 ? $"TP {tp1.Ticks}t · {tpPnl.ToString("+0.00;-0.00;0.00", inv)}" : $"TP {tp1.Ticks}t";
                                float tw = RenderContext.MeasureWidth(smallFont, tpTxt) + 10;
                                var tr = new SKRect(main.Rect.Right - tw - 26, ty - ph / 2, main.Rect.Right - 26, ty + ph / 2);
                                _fill.Color = TargetColor.WithAlpha(185);
                                canvas.DrawRoundRect(tr, 3, 3, _fill);
                                _text.Color = SKColors.Black;
                                canvas.DrawUiText(tpTxt, tr.Left + 5, ty - smallFont.Metrics.Ascent / 2 - smallFont.Metrics.Descent / 2, smallFont, _text);
                            }
                        }
                    }
                }
            }

            // botón «+» estilo TradingView en el borde derecho del panel principal (evita superponerse con un botón × existente)
            var plusRect = new SKRect(layout.PriceAxis.Left - 21, my - 9, layout.PriceAxis.Left - 3, my + 9);
            bool overlapsAction = state.TradingActions.Any(a => a.Rect.IntersectsWith(plusRect));
            if (!overlapsAction && plusRect.Top >= main.Rect.Top + 2 && plusRect.Bottom <= main.Rect.Bottom - 2)
            {
                bool hoverPlus = plusRect.Contains(mx, my);
                _fill.Color = hoverPlus ? new SKColor(61, 139, 253, 245) : t.CrosshairLabelBack.WithAlpha(235);
                canvas.DrawRoundRect(plusRect, 4, 4, _fill);
                _stroke.Color = hoverPlus ? SKColors.White : t.Crosshair;
                canvas.DrawRoundRect(plusRect, 4, 4, _stroke);
                float pcx = plusRect.MidX, pcy = plusRect.MidY;
                _stroke.Color = hoverPlus ? SKColors.White : t.CrosshairLabelText;
                _stroke.StrokeWidth = 1.6f;
                canvas.DrawLine(pcx - 4, pcy, pcx + 4, pcy, _stroke);
                canvas.DrawLine(pcx, pcy - 4, pcx, pcy + 4, _stroke);
                _stroke.StrokeWidth = 1f;
                state.QuickOrderPlusButton = plusRect;
                state.QuickOrderPlusPrice = snappedPrice;
            }
        }

        DrawAxisTag(canvas, layout, my, label, axisBg, axisFg, font);

        if (bar >= 0 && bar < model.Series.Count)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(model.Series[bar].Time, model.Settings.TimeZone);
            string ts = local.ToString(model.Period.IsTimeBased && model.Period.ApproxDuration >= TimeSpan.FromDays(1) ? "ddd dd MMM yyyy" : "ddd dd MMM  HH:mm:ss", TradingHub.Common.UiCulture.Current);
            float w = RenderContext.MeasureWidth(font, ts) + 12;
            var r = new SKRect(cx - w / 2, layout.TimeAxis.Top + 1, cx + w / 2, layout.TimeAxis.Bottom - 1);
            _fill.Color = t.CrosshairLabelBack;
            canvas.DrawRect(r, _fill);
            _text.Color = t.CrosshairLabelText;
            canvas.DrawUiText(ts, r.Left + 6, r.Top + 16, font, _text);
        }
    }

    /// <summary>Cruz que viene de otro gráfico del mismo grupo de color (más tenue).</summary>
    private void DrawLinkedCrosshair(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        if (state.LinkedTime is not { } time || model.Series.Count == 0) return;
        var t = model.Theme;
        float x = ChartDrawing.XOf(layout, model.Series, time);
        int bar = layout.BarAt(x);
        if (bar >= 0 && bar < model.Series.Count && time <= model.Series[^1].Time.Add(model.Period.ApproxDuration)) x = layout.CenterX(bar);
        var font = RenderContext.GetFont(t.FontFamily, 11, true, false);
        _stroke.Color = t.Crosshair.WithAlpha((byte)(t.Crosshair.Alpha * 0.8));
        _stroke.PathEffect = Dash2x3;
        if (x >= layout.Plot.Left && x <= layout.Plot.Right)
            canvas.DrawLine(MathF.Floor(x) + 0.5f, layout.Plot.Top, MathF.Floor(x) + 0.5f, layout.Plot.Bottom, _stroke);
        float? y = null;
        if (state.LinkedPrice is { } price)
        {
            float py = layout.Main.Y(price);
            if (py >= layout.Main.Rect.Top && py <= layout.Main.Rect.Bottom)
            {
                y = py;
                canvas.DrawLine(layout.Main.Rect.Left, MathF.Floor(py) + 0.5f, layout.Main.Rect.Right, MathF.Floor(py) + 0.5f, _stroke);
            }
        }

        _stroke.PathEffect = null;
        if (y is float yy)
        {
            string label = model.Instrument.FormatPrice(model.Instrument.RoundPrice((decimal)state.LinkedPrice!.Value));
            DrawAxisTag(canvas, layout, yy, label, t.CrosshairLabelBack, t.CrosshairLabelText, font);
        }

        if (x >= layout.Plot.Left && x <= layout.Plot.Right)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(time, model.Settings.TimeZone);
            string ts = local.ToString(model.Period.IsTimeBased && model.Period.ApproxDuration >= TimeSpan.FromDays(1) ? "ddd dd MMM yyyy" : "ddd dd MMM  HH:mm", TradingHub.Common.UiCulture.Current);
            float w = RenderContext.MeasureWidth(font, ts) + 12;
            var r = new SKRect(x - w / 2, layout.TimeAxis.Top + 1, x + w / 2, layout.TimeAxis.Bottom - 1);
            _fill.Color = t.CrosshairLabelBack;
            canvas.DrawRect(r, _fill);
            _text.Color = t.CrosshairLabelText;
            canvas.DrawUiText(ts, r.Left + 6, r.Top + 16, font, _text);
        }
    }

    private static decimal FootprintRowPrice(ChartModel model, ChartLayout layout, decimal price)
    {
        long step = (long)model.Series.PriceStep * Math.Max(1, layout.FootprintRowFactor);
        long ticks = model.Instrument.ToTicks(price);
        return Data.CandleSeries.FloorDiv(ticks, step) * step * model.Instrument.TickSize;
    }

    private void DrawOverlay(SKCanvas canvas, ChartModel model, ChartLayout layout, ChartRenderState state)
    {
        string? msg = state.Message;
        if (msg == null)
        {
            if (model.Data.IsLoadingHistory) msg = $"Cargando historia…  {model.Data.HistoryProgress * 100:0}%";
            else if (model.Series.Count == 0) msg = model.Data.HistoryError != null ? "Error: " + model.Data.HistoryError : "Esperando datos…";
        }

        if (msg == null) return;
        var t = model.Theme;
        var font = RenderContext.GetFont(t.FontFamily, 15, true, false);
        float w = RenderContext.MeasureWidth(font, msg) + 36;
        var main = layout.Main.Rect;
        var r = new SKRect(main.MidX - w / 2, main.MidY - 22, main.MidX + w / 2, main.MidY + 22);
        using var p = new SKPaint { IsAntialias = true, Color = new SKColor(8, 14, 26, 235) };
        canvas.DrawRoundRect(r, 8, 8, p);
        using var b = new SKPaint { IsAntialias = true, Color = t.PanelSeparator, Style = SKPaintStyle.Stroke };
        canvas.DrawRoundRect(r, 8, 8, b);
        _text.Color = t.Text;
        canvas.DrawUiText(msg, r.Left + 18, r.MidY + 5, font, _text);
    }
}
