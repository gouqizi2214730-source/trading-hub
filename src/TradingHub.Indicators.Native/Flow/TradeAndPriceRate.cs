using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using TradingHub.Rendering;

namespace TradingHub.Indicators.Native.Flow;

/// <summary>
/// Velocidad de ejecución y ruta de ticks por segundo (inspirado en rate.ind y px-rate.ind):
/// mide Volumen/s, Delta/s, Operaciones/s, Ruta de ticks/s (Path ticks/s) o Desplazamiento neto de ticks/s (Net ticks/s),
/// con normalización opcional por Z-Score o Percentil sobre una ventana móvil y resaltado automático de barras anómalas (outliers).
/// </summary>
[DisplayName("Velocidad de ejecución y ruta de ticks (Z-Score)")]
[Category(IndicatorCategories.OrderFlow)]
[Description("Mide Volumen/s, Delta/s, Operaciones/s o Ticks/s (ruta total o desplazamiento neto) con normalización Z-Score / Percentil y resaltado de aceleraciones.")]
public class TradeAndPriceRate : Indicator
{
    public enum RateMetric
    {
        [Display(Name = "Volumen por segundo (Volume/s)")] VolumePerSec,
        [Display(Name = "Delta por segundo (Delta/s)")] DeltaPerSec,
        [Display(Name = "Operaciones por segundo (Trades/s)")] TradesPerSec,
        [Display(Name = "Ruta de ticks por segundo (Path ticks/s)")] PathTicksPerSec,
        [Display(Name = "Ticks netos por segundo (Net ticks/s)")] NetTicksPerSec,
    }

    public enum RateNormalization
    {
        [Display(Name = "Valor crudo (Raw)")] Raw,
        [Display(Name = "Desvío estándar (Z-Score)")] ZScore,
        [Display(Name = "Percentil (0 – 100)")] Percentile,
    }

    public enum VolumeUnitMode
    {
        [Display(Name = "Dólares (USD)")] QuoteUsd,
        [Display(Name = "Monedas / contratos")] BaseCoin,
    }

    private readonly ValueDataSeries _hist = new("RATE", "Velocidad")
    {
        VisualType = VisualMode.Histogram,
        Width = 3,
        ShowZeroValue = true,
    };

    private readonly ValueDataSeries _upperThresh = new("UTH", "Umbral +")
    {
        VisualType = VisualMode.Line,
        Color = Color.FromArgb(200, 245, 189, 85),
        Width = 1,
        ShowZeroValue = false,
    };

    private readonly ValueDataSeries _lowerThresh = new("LTH", "Umbral −")
    {
        VisualType = VisualMode.Line,
        Color = Color.FromArgb(200, 245, 189, 85),
        Width = 1,
        ShowZeroValue = false,
    };

    private readonly List<double> _rawValues = new();
    private RateMetric _metric = RateMetric.VolumePerSec;
    private RateNormalization _norm = RateNormalization.ZScore;
    private VolumeUnitMode _unit = VolumeUnitMode.QuoteUsd;
    private int _rollingWindow = 100;
    private double _outlierThreshold = 2.0;

    private static readonly Color ColPos = Color.FromArgb(220, 38, 194, 129);
    private static readonly Color ColNeg = Color.FromArgb(220, 240, 82, 90);
    private static readonly Color ColOutlier = Color.FromArgb(255, 255, 193, 7);

    public TradeAndPriceRate() : base(true)
    {
        Panel = IndicatorDataProvider.NewPanel;
        DataSeries[0] = _hist;
        DataSeries.Add(_upperThresh);
        DataSeries.Add(_lowerThresh);
        LineSeries.Add(new LineSeries("Zero", "Cero") { Value = 0, Color = Color.FromArgb(120, 140, 140, 150), LineDashStyle = LineDashStyle.Dash });
    }

    [Display(Name = "Métrica de velocidad", GroupName = "Cálculo", Order = 10)]
    public RateMetric Metric { get => _metric; set { _metric = value; RecalculateValues(); } }

    [Display(Name = "Normalización", GroupName = "Cálculo", Order = 11)]
    public RateNormalization Normalization { get => _norm; set { _norm = value; RecalculateValues(); } }

    [Display(Name = "Unidad de volumen", GroupName = "Cálculo", Order = 12)]
    public VolumeUnitMode Unit { get => _unit; set { _unit = value; RecalculateValues(); } }

    [Display(Name = "Ventana móvil (velas)", GroupName = "Normalización", Order = 20)]
    [Range(10, 2000)]
    public int RollingWindow { get => _rollingWindow; set { _rollingWindow = Math.Clamp(value, 10, 2000); RecalculateValues(); } }

    [Display(Name = "Umbral de anomalía (σ o percentil)", GroupName = "Normalización", Order = 21)]
    [Range(0.0, 100.0)]
    public double OutlierThreshold { get => _outlierThreshold; set { _outlierThreshold = Math.Clamp(value, 0.0, 100.0); RecalculateValues(); } }

    protected override void OnRecalculate()
    {
        _rawValues.Clear();
        bool showThresh = _norm != RateNormalization.Raw && _outlierThreshold > 0;
        bool signed = _metric is RateMetric.DeltaPerSec or RateMetric.NetTicksPerSec or RateMetric.VolumePerSec && _norm == RateNormalization.ZScore;
        _upperThresh.VisualType = showThresh ? VisualMode.Line : VisualMode.Hide;
        _lowerThresh.VisualType = showThresh && signed ? VisualMode.Line : VisualMode.Hide;
    }

    public static double ComputeRawRate(
        IndicatorCandle candle,
        double durationSeconds,
        decimal tickSize,
        RateMetric metric,
        bool inQuoteUsd)
    {
        double secs = Math.Max(0.25, durationSeconds);
        decimal px = candle.Close > 0 ? candle.Close : candle.Open > 0 ? candle.Open : 1m;
        decimal tick = tickSize > 0 ? tickSize : 0.01m;

        return metric switch
        {
            RateMetric.VolumePerSec => (double)(inQuoteUsd ? candle.Volume * px : candle.Volume) / secs,
            RateMetric.DeltaPerSec => (double)(inQuoteUsd ? candle.Delta * px : candle.Delta) / secs,
            RateMetric.TradesPerSec => (candle.Ticks > 0 ? (double)candle.Ticks : Math.Max(1.0, (double)candle.GetAllPriceLevels().Count())) / secs,
            RateMetric.PathTicksPerSec => (double)((2m * (candle.High - candle.Low) - Math.Abs(candle.Close - candle.Open)) / tick) / secs,
            RateMetric.NetTicksPerSec => (double)((candle.Close - candle.Open) / tick) / secs,
            _ => 0.0,
        };
    }

    public static double NormalizeValue(IReadOnlyList<double> history, int index, int window, RateNormalization mode)
    {
        double cur = history[index];
        if (mode == RateNormalization.Raw || window < 2) return cur;

        int start = Math.Max(0, index - window + 1);
        int count = index - start + 1;
        if (count < 2) return 0.0;

        if (mode == RateNormalization.Percentile)
        {
            int belowOrEqual = 0;
            for (int i = start; i <= index; i++)
            {
                if (history[i] <= cur) belowOrEqual++;
            }

            return (double)belowOrEqual / count * 100.0;
        }

        double sum = 0;
        for (int i = start; i <= index; i++) sum += history[i];
        double mean = sum / count;
        double sq = 0;
        for (int i = start; i <= index; i++)
        {
            double d = history[i] - mean;
            sq += d * d;
        }

        double std = Math.Sqrt(sq / count);
        return std > 1e-12 ? (cur - mean) / std : 0.0;
    }

    protected override void OnCalculate(int bar, decimal value)
    {
        var c = GetCandle(bar);
        double tfSecs = ChartInfo != null ? ChartInfo.GetTimeFrameTypeChartPeriod().TotalSeconds : 0.0;
        double durSecs = tfSecs > 0 ? tfSecs : 60.0;
        if (tfSecs > 0)
        {
            // En vela en formación usar el tiempo real transcurrido (acotado entre 0,25 s y el marco temporal)
            if (bar == CurrentBar - 1 && !c.IsCandleFinished)
            {
                double elapsed = c.LastTime > c.Time ? (c.LastTime - c.Time).TotalSeconds : 0.25;
                durSecs = Math.Clamp(elapsed, 0.25, tfSecs);
            }
        }
        else if (c.LastTime > c.Time)
        {
            double span = (c.LastTime - c.Time).TotalSeconds;
            if (span >= 0.25 && span < 86400 * 3) durSecs = span;
        }
        else if (bar > 0)
        {
            double diff = (c.Time - GetCandle(bar - 1).Time).TotalSeconds;
            if (diff > 0 && diff < 86400 * 3) durSecs = diff;
        }

        decimal tick = InstrumentInfo is { InstrumentTickSize: > 0 } ii ? ii.InstrumentTickSize
            : InstrumentInfo is { TickSize: > 0 } i2 ? i2.TickSize : 0.01m;
        double raw = ComputeRawRate(c, durSecs, tick, _metric, _unit == VolumeUnitMode.QuoteUsd);

        while (_rawValues.Count <= bar) _rawValues.Add(0.0);
        _rawValues[bar] = raw;

        double val = NormalizeValue(_rawValues, bar, _rollingWindow, _norm);
        _hist[bar] = (decimal)val;

        bool isPos = _metric is RateMetric.DeltaPerSec or RateMetric.NetTicksPerSec
            ? val >= 0
            : c.Delta != 0 ? c.Delta >= 0 : c.Close >= c.Open;
        bool isOutlier = _norm != RateNormalization.Raw && _outlierThreshold > 0 && Math.Abs(val) >= _outlierThreshold;

        _hist.Colors[bar] = isOutlier ? ColOutlier : isPos ? ColPos : ColNeg;

        if (_norm != RateNormalization.Raw && _outlierThreshold > 0)
        {
            _upperThresh[bar] = (decimal)_outlierThreshold;
            _lowerThresh[bar] = (decimal)(-_outlierThreshold);
        }
        else
        {
            _upperThresh[bar] = 0;
            _lowerThresh[bar] = 0;
        }
    }
}
