using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using TradingHub.Rendering;

namespace TradingHub.Indicators.Native.Flow;

/// <summary>
/// Detector de órdenes divididas TWAP / VWAP (inspirado en domain/src/order_split_detection.rs):
/// reconstruye patrones estadísticos de ejecución institucional dividida midiendo la regularidad de tamaño (CV de cantidad),
/// la concentración direccional, la cantidad mínima de sub-órdenes (≥ 6) y el nocional acumulado (≥ umbral USD),
/// otorgando un puntaje de patrón de 0 a 100 (confirmado ≥ 58).
/// </summary>
[DisplayName("Detector de órdenes divididas (TWAP / VWAP)")]
[Category(IndicatorCategories.OrderFlow)]
[Description("Detecta patrones de órdenes institucionales divididas (TWAP / VWAP) evaluando regularidad de sub-órdenes, sesgo direccional y nocional mínimo (puntaje 58–100).")]
public class OrderSplitDetector : Indicator
{
    public enum SplitViewMode
    {
        [Display(Name = "Nocional dividido con signo (USD)")] SignedNotionalUsd,
        [Display(Name = "Puntaje del patrón (0 – 100)")] PatternScore,
    }

    private readonly ValueDataSeries _splitFlow = new("SPLIT", "Flujo dividido TWAP/VWAP")
    {
        VisualType = VisualMode.Histogram,
        Width = 3,
        ShowZeroValue = false,
    };

    private readonly ValueDataSeries _scoreLine = new("SCORE", "Puntaje TWAP/VWAP")
    {
        VisualType = VisualMode.Line,
        Color = Color.FromArgb(255, 245, 189, 85),
        Width = 2,
        ShowZeroValue = false,
    };

    private SplitViewMode _view = SplitViewMode.SignedNotionalUsd;
    private int _minScore = 58;
    private decimal _minNotionalUsd = 25_000m;
    private int _minSlices = 6;

    private static readonly Color ColTwapBuy = Color.FromArgb(235, 38, 194, 129);
    private static readonly Color ColTwapSell = Color.FromArgb(235, 240, 82, 90);
    private static readonly Color ColMuted = Color.FromArgb(90, 148, 163, 184);

    public OrderSplitDetector() : base(true)
    {
        Panel = IndicatorDataProvider.NewPanel;
        DataSeries[0] = _splitFlow;
        DataSeries.Add(_scoreLine);
        LineSeries.Add(new LineSeries("Zero", "Cero") { Value = 0, Color = Color.FromArgb(120, 140, 140, 150), LineDashStyle = LineDashStyle.Dash });
    }

    [Display(Name = "Vista principal", GroupName = "Visualización", Order = 10)]
    public SplitViewMode ViewMode { get => _view; set { _view = value; RecalculateValues(); } }

    [Display(Name = "Puntaje mínimo de confirmación (58 – 100)", GroupName = "Filtro", Order = 20)]
    [Range(50, 100)]
    public int MinScore { get => _minScore; set { _minScore = Math.Clamp(value, 50, 100); RecalculateValues(); } }

    [Display(Name = "Nocional mínimo acumulado (USD)", GroupName = "Filtro", Order = 21)]
    [Range(1000, 10_000_000)]
    public decimal MinNotionalUsd { get => _minNotionalUsd; set { _minNotionalUsd = Math.Max(500m, value); RecalculateValues(); } }

    [Display(Name = "Sub-órdenes / niveles mínimos", GroupName = "Filtro", Order = 22)]
    [Range(3, 50)]
    public int MinSlices { get => _minSlices; set { _minSlices = Math.Clamp(value, 3, 50); RecalculateValues(); } }

    private struct SideStats
    {
        public int Count;
        public double SumQty;
        public double QtyMean, QtyM2;
        public decimal Notional;
        public long LastTicks;
        public int DtCount;
        public double DtMean, DtM2;

        public void Reset()
        {
            Count = 0;
            SumQty = 0;
            QtyMean = QtyM2 = 0;
            Notional = 0m;
            LastTicks = long.MinValue;
            DtCount = 0;
            DtMean = DtM2 = 0;
        }

        public void Add(double qty, decimal notional, long timeTicks)
        {
            Count++;
            SumQty += qty;
            double dq = qty - QtyMean;
            QtyMean += dq / Count;
            QtyM2 += dq * (qty - QtyMean);
            Notional += notional;
            if (LastTicks != long.MinValue)
            {
                long dt = timeTicks - LastTicks;
                if (dt > 0)
                {
                    DtCount++;
                    double ddt = dt - DtMean;
                    DtMean += ddt / DtCount;
                    DtM2 += ddt * (dt - DtMean);
                }
            }

            LastTicks = timeTicks;
        }
    }

    private int _liveBar = -1;
    private long _liveBarTimeTicks;
    private int _liveOffset;
    private bool _liveAnyTrade;
    private SideStats _liveBuy, _liveSell;
    private Action<BarTrade>? _tradeVisitor;

    private void AccumulateTrade(BarTrade tr)
    {
        if (tr.Id < 0 || tr.Volume <= 0) return;
        _liveAnyTrade = true;
        double q = (double)tr.Volume;
        decimal notional = tr.Volume * tr.Price;
        if (tr.IsBuy) _liveBuy.Add(q, notional, tr.Time.Ticks);
        else _liveSell.Add(q, notional, tr.Time.Ticks);
    }

    protected override void OnRecalculate()
    {
        _liveBar = -1;
        _liveBarTimeTicks = 0;
        _liveOffset = 0;
        _liveAnyTrade = false;
        _liveBuy.Reset();
        _liveSell.Reset();
    }

    private static (int Score, decimal SignedNotionalUsd, bool IsBuy) ScoreFromStats(
        in SideStats buy,
        in SideStats sell,
        int minSlices,
        decimal minNotionalUsd)
    {
        bool isBuy = buy.Notional >= sell.Notional;
        ref readonly var dom = ref (isBuy ? ref buy : ref sell);
        double totalQty = buy.SumQty + sell.SumQty;
        if (dom.Count < minSlices || totalQty <= 0 || dom.Notional < minNotionalUsd)
            return (0, 0m, isBuy);

        // 1. Regularidad de tamaño (CV = std / mean) mediante Welford O(1)
        double cv = dom.QtyMean > 1e-12 ? Math.Sqrt(Math.Max(0.0, dom.QtyM2) / dom.Count) / dom.QtyMean : 2.0;
        double sizeScore = Math.Clamp(1.0 - (cv / 1.6), 0.0, 1.0) * 35.0;

        // 2. Dominancia direccional
        double dirRatio = dom.SumQty / totalQty;
        double dirScore = Math.Clamp((dirRatio - 0.5) * 2.0, 0.0, 1.0) * 30.0;

        // 3. Regularidad temporal entre sub-órdenes (intervalos Δt > 0 consistentes = firma TWAP)
        double timeScore = 0;
        if (dom.DtCount >= Math.Max(2, minSlices / 2))
        {
            double dtCv = dom.DtMean > 1e-9 ? Math.Sqrt(Math.Max(0.0, dom.DtM2) / dom.DtCount) / dom.DtMean : 2.0;
            timeScore = Math.Clamp(1.0 - (dtCv / 1.8), 0.0, 1.0) * 20.0;
        }

        // 4. Densidad de sub-órdenes
        double sliceScore = Math.Clamp((double)dom.Count / (minSlices * 2.0), 0.0, 1.0) * 15.0;

        int totalScore = (int)Math.Round(Math.Clamp(sizeScore + dirScore + timeScore + sliceScore, 0.0, 100.0));
        decimal signedNotional = isBuy ? dom.Notional : -dom.Notional;
        return (totalScore, signedNotional, isBuy);
    }

    /// <summary>
    /// Analiza operaciones individuales reales (tamaño, dominancia direccional y regularidad de intervalo temporal Δt)
    /// para detectar ejecución algorítmica TWAP/VWAP; en velas sintéticas sin ticks cae a niveles del footprint.
    /// </summary>
    public static (int Score, decimal SignedNotionalUsd, bool IsBuy) EvaluateBarOrderSplit(
        IEnumerable<BarTrade> trades,
        IndicatorCandle candle,
        int minSlices,
        decimal minNotionalUsd)
    {
        var buy = default(SideStats);
        var sell = default(SideStats);
        buy.Reset();
        sell.Reset();
        bool anyTrade = false;

        foreach (var tr in trades)
        {
            if (tr.Id < 0 || tr.Volume <= 0) continue;
            anyTrade = true;
            double q = (double)tr.Volume;
            decimal notional = tr.Volume * tr.Price;
            if (tr.IsBuy) buy.Add(q, notional, tr.Time.Ticks);
            else sell.Add(q, notional, tr.Time.Ticks);
        }

        if (!anyTrade) return EvaluateBarOrderSplit(candle, minSlices, minNotionalUsd);
        return ScoreFromStats(in buy, in sell, minSlices, minNotionalUsd);
    }

    public static (int Score, decimal SignedNotionalUsd, bool IsBuy) EvaluateBarOrderSplit(
        IndicatorCandle candle,
        int minSlices,
        decimal minNotionalUsd)
    {
        decimal refPx = candle.Close > 0 ? candle.Close : candle.Open > 0 ? candle.Open : 1m;
        var levels = candle.GetAllPriceLevels().ToList();
        if (levels.Count < minSlices)
            return (0, 0m, true);

        var buySlices = new List<double>();
        var sellSlices = new List<double>();
        double buySumQty = 0, sellSumQty = 0;

        foreach (var lv in levels)
        {
            if (lv.Ask > 0)
            {
                double q = (double)lv.Ask;
                buySlices.Add(q);
                buySumQty += q;
            }

            if (lv.Bid > 0)
            {
                double q = (double)lv.Bid;
                sellSlices.Add(q);
                sellSumQty += q;
            }
        }

        bool isBuy = buySumQty >= sellSumQty;
        var dominant = isBuy ? buySlices : sellSlices;
        double domQty = isBuy ? buySumQty : sellSumQty;
        double totalQty = buySumQty + sellSumQty;
        if (dominant.Count < minSlices || totalQty <= 0)
            return (0, 0m, isBuy);

        decimal domNotional = (decimal)domQty * refPx;
        if (domNotional < minNotionalUsd)
            return (0, 0m, isBuy);

        // 1. Regularidad de tamaño (Size CV = std / mean): cuanto más uniforme el lote (TWAP) o más ajustado a la curva (VWAP), mayor puntaje
        double mean = domQty / dominant.Count;
        double sq = 0;
        foreach (double q in dominant)
        {
            double d = q - mean;
            sq += d * d;
        }

        double cv = mean > 1e-12 ? Math.Sqrt(sq / dominant.Count) / mean : 2.0;
        double sizeScore = Math.Clamp(1.0 - (cv / 1.6), 0.0, 1.0) * 45.0;

        // 2. Dominancia direccional (agresión consistente de un lado)
        double dirRatio = domQty / totalQty;
        double dirScore = Math.Clamp((dirRatio - 0.5) * 2.0, 0.0, 1.0) * 35.0;

        // 3. Densidad de sub-órdenes / barrido continuo de niveles
        double sliceScore = Math.Clamp((double)dominant.Count / (minSlices * 2.0), 0.0, 1.0) * 20.0;

        int totalScore = (int)Math.Round(Math.Clamp(sizeScore + dirScore + sliceScore, 0.0, 100.0));
        decimal signedNotional = isBuy ? domNotional : -domNotional;
        return (totalScore, signedNotional, isBuy);
    }

    protected override void OnCalculate(int bar, decimal value)
    {
        var c = GetCandle(bar);
        if (bar != _liveBar || c.Time.Ticks != _liveBarTimeTicks)
        {
            _liveBar = bar;
            _liveBarTimeTicks = c.Time.Ticks;
            _liveOffset = 0;
            _liveAnyTrade = false;
            _liveBuy.Reset();
            _liveSell.Reset();
        }

        _tradeVisitor ??= AccumulateTrade;
        _liveOffset = VisitTrades(bar, _liveOffset, _tradeVisitor);
        var (score, signedNotional, isBuy) = _liveAnyTrade
            ? ScoreFromStats(in _liveBuy, in _liveSell, _minSlices, _minNotionalUsd)
            : EvaluateBarOrderSplit(c, _minSlices, _minNotionalUsd);
        bool confirmed = score >= _minScore;

        if (_view == SplitViewMode.PatternScore)
        {
            _splitFlow[bar] = score;
            _splitFlow.Colors[bar] = confirmed ? (isBuy ? ColTwapBuy : ColTwapSell) : ColMuted;
            _scoreLine[bar] = confirmed ? score : 0;
        }
        else
        {
            _splitFlow[bar] = confirmed ? signedNotional : 0m;
            _splitFlow.Colors[bar] = isBuy ? ColTwapBuy : ColTwapSell;
            _scoreLine[bar] = score;
        }
    }
}
