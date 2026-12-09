using System.ComponentModel;

namespace TradingHub.Strategies;

/// <summary>Condición del mercado según la eficiencia de la tendencia de las últimas 24 horas.</summary>
public enum MarketRegime
{
    [Description("Sin datos")] Unknown,
    [Description("Rango")] Range,
    [Description("Mixto")] Mixed,
    [Description("Tendencia")] Trend,
}

/// <summary>
/// En qué condiciones de mercado puede abrir operaciones una estrategia (filtro de contexto): cualquier combinación de
/// rango, mixto, tendencia alcista y tendencia bajista. Los valores nuevos van siempre al final (se guardan como número).
/// </summary>
public enum RegimeFilter
{
    [Description("Todas")] All,
    [Description("Solo en rango")] RangeOnly,
    [Description("Sin tendencia (rango o mixto)")] NoTrend,
    [Description("Solo en tendencia")] TrendOnly,
    [Description("Sin rango (mixto o tendencia)")] NoRange,
    [Description("Solo en tendencia alcista")] UpTrendOnly,
    [Description("Solo en tendencia bajista")] DownTrendOnly,
    [Description("Solo en mixto")] MixedOnly,
    [Description("Rango o tendencia alcista")] RangeOrUpTrend,
    [Description("Rango o tendencia bajista")] RangeOrDownTrend,
    [Description("Mixto o tendencia alcista")] MixedOrUpTrend,
    [Description("Mixto o tendencia bajista")] MixedOrDownTrend,
    [Description("Todo menos tendencia bajista")] NoDownTrend,
    [Description("Todo menos tendencia alcista")] NoUpTrend,
    [Description("Rango o tendencia (sin mixto)")] NoMixed,
}

/// <summary>Las cuatro condiciones de mercado, combinables.</summary>
[Flags]
public enum RegimeSet
{
    None = 0,
    Range = 1,
    Mixed = 2,
    UpTrend = 4,
    DownTrend = 8,
    All = Range | Mixed | UpTrend | DownTrend,
}

/// <summary>
/// Contexto del mercado para las estrategias y sus filtros, con las velas ya cerradas (sin mirar el futuro):
/// <list type="bullet">
/// <item>Tendencia: eficiencia de los cierres por hora de las últimas 24 horas, |movimiento neto| / recorrido (0 = rango
/// puro, 1 = tendencia limpia; una caminata al azar da ~0,2). Rango hasta 0,15, tendencia desde 0,35.</item>
/// <item>Dirección: si en esas 24 horas subió o bajó (una tendencia es alcista o bajista según eso).</item>
/// <item>Volatilidad: desvío de los retornos por hora de esas 24 horas, en %.</item>
/// <item>Percentil de volatilidad: dónde está esa volatilidad entre las de los últimos 30 días (0 = la más baja).</item>
/// </list>
/// Con velas de una hora o más se usan las últimas 25 velas en su propia escala. Se actualiza vela a vela.
/// </summary>
public sealed class MarketContextTracker
{
    public const double RangeLimit = 0.15, TrendLimit = 0.35;

    /// <summary>Percentiles de volatilidad (del último mes) hasta el que es baja y desde el que es alta.</summary>
    public const double LowVolatility = 33, HighVolatility = 67;
    private const int RankHours = 30 * 24;
    private const int CloseWindow = 25;

    private readonly bool _coarse;
    private readonly decimal[] _closes = new decimal[CloseWindow]; // búfer circular de cierres por hora (cero RemoveAt(0))
    private int _closeHead, _closeCount;
    private readonly double[] _history = new double[RankHours]; // búfer circular de volatilidades (30 días)
    private int _histHead, _histCount;
    private long _hour = long.MinValue;

    public MarketContextTracker(bool coarse = false) => _coarse = coarse;

    /// <summary>Eficiencia de la tendencia (null si todavía no hay 7 cierres).</summary>
    public double? Trend { get; private set; }

    /// <summary>Hacia dónde se movió en esas 24 horas: 1 subió, -1 bajó, 0 quedó igual (null sin datos).</summary>
    public int? Direction { get; private set; }

    /// <summary>Movimiento neto de esas 24 horas, en % (null sin datos).</summary>
    public double? Change { get; private set; }

    /// <summary>Volatilidad de las últimas 24 horas en % (null si todavía no hay datos).</summary>
    public double? Volatility { get; private set; }

    /// <summary>Percentil de la volatilidad actual entre la de los últimos 30 días (null con menos de un día de historia).</summary>
    public double? VolatilityRank { get; private set; }

    public MarketRegime Regime => Trend is not { } t ? MarketRegime.Unknown : t <= RangeLimit ? MarketRegime.Range : t >= TrendLimit ? MarketRegime.Trend : MarketRegime.Mixed;

    /// <summary>«Tendencia alcista», «Rango», «Mixto»… para mostrar.</summary>
    public string RegimeLabel => Label(Regime, Direction);

    public static string Label(MarketRegime regime, int? direction) => regime switch
    {
        MarketRegime.Range => "Rango",
        MarketRegime.Mixed => "Mixto",
        MarketRegime.Trend => direction > 0 ? "Tendencia alcista" : direction < 0 ? "Tendencia bajista" : "Tendencia",
        _ => "Sin datos",
    };

    /// <summary>Volatilidad baja (hasta el percentil 33 del último mes), normal o alta (desde el 67).</summary>
    public static string VolatilityLabel(double? rank) => rank is not { } r ? "sin datos" : r <= LowVolatility ? "baja" : r >= HighVolatility ? "alta" : "normal";

    /// <summary>
    /// Suma historia previa por hora (para arrancar en vivo con las 24 horas y el mes de volatilidad completos, como en un
    /// backtest largo). Con velas de una hora o más se agrupa en velas de <paramref name="barPeriod"/>.
    /// </summary>
    public void AddHistory(IEnumerable<(DateTime Time, decimal Close)> hourly, TimeSpan barPeriod)
    {
        if (!_coarse)
        {
            foreach (var (t, c) in hourly) Add(t, c);
            return;
        }

        long size = Math.Max(TimeSpan.TicksPerHour, barPeriod.Ticks), bucket = long.MinValue;
        decimal close = 0;
        foreach (var (t, c) in hourly)
        {
            long b = t.Ticks - t.Ticks % size;
            if (b != bucket && bucket != long.MinValue) Add(new DateTime(bucket, DateTimeKind.Utc), close);
            bucket = b;
            close = c;
        }

        if (bucket != long.MinValue) Add(new DateTime(bucket, DateTimeKind.Utc), close);
    }

    private void PushClose(decimal close)
    {
        if (_closeCount < CloseWindow)
        {
            _closes[(_closeHead + _closeCount) % CloseWindow] = close;
            _closeCount++;
        }
        else
        {
            _closes[_closeHead] = close;
            _closeHead = (_closeHead + 1) % CloseWindow;
        }
    }

    private decimal CloseAt(int idx) => _closes[(_closeHead + idx) % CloseWindow];

    /// <summary>Suma una vela cerrada.</summary>
    public void Add(DateTime time, decimal close)
    {
        if (_coarse)
        {
            PushClose(close);
            Recompute(sample: true);
            return;
        }

        long hour = time.Ticks / TimeSpan.TicksPerHour;
        if (hour != _hour)
        {
            // hora nueva: la anterior quedó cerrada (se guarda su volatilidad para el percentil)
            bool sample = _hour != long.MinValue;
            PushClose(close);
            _hour = hour;
            Recompute(sample);
        }
        else if (_closeCount > 0)
        {
            _closes[(_closeHead + _closeCount - 1) % CloseWindow] = close; // la última vela de la hora es su cierre
            Recompute(sample: false);
        }
    }

    private void Recompute(bool sample)
    {
        if (_closeCount < 7)
        {
            Trend = Volatility = VolatilityRank = Change = null;
            Direction = null;
            return;
        }

        decimal path = 0;
        double sum = 0, sumSq = 0;
        int n = 0;
        decimal prev = CloseAt(0);
        decimal first = prev;
        for (int i = 1; i < _closeCount; i++)
        {
            decimal cur = CloseAt(i);
            path += Math.Abs(cur - prev);
            if (prev > 0)
            {
                double r = (double)((cur - prev) / prev);
                sum += r;
                sumSq += r * r;
                n++;
            }

            prev = cur;
        }

        decimal last = prev;
        Trend = path > 0 ? Math.Round((double)(Math.Abs(last - first) / path), 4) : 0;
        Direction = Math.Sign(last - first);
        Change = first > 0 ? Math.Round((double)((last - first) / first) * 100, 3) : null;
        double vol = n > 1 ? Math.Sqrt(Math.Max(0, (sumSq - sum * sum / n) / (n - 1))) * 100 : 0;
        Volatility = Math.Round(vol, 5);
        if (sample)
        {
            if (_histCount < RankHours)
            {
                _history[(_histHead + _histCount) % RankHours] = vol;
                _histCount++;
            }
            else
            {
                _history[_histHead] = vol;
                _histHead = (_histHead + 1) % RankHours;
            }
        }

        if (_histCount < 24)
        {
            VolatilityRank = null;
            return;
        }

        int below = 0;
        for (int i = 0; i < _histCount; i++)
            if (_history[i] < vol)
                below++;
        VolatilityRank = Math.Round(100.0 * below / _histCount, 1);
    }

    /// <summary>¿El filtro deja abrir una operación con este contexto? Sin datos para juzgar, no bloquea.</summary>
    public bool Allows(RegimeFilter filter, double minRank, double maxRank)
    {
        bool regimeOk = Regime == MarketRegime.Unknown || RegimeAllows(filter, Regime, Direction);
        bool volOk = VolatilityRank is not { } rank || (rank >= minRank && rank <= maxRank);
        return regimeOk && volOk;
    }

    /// <summary>¿El filtro de régimen deja entrar en esa condición de mercado (sin mirar la volatilidad)?</summary>
    public static bool RegimeAllows(RegimeFilter filter, MarketRegime regime, int? direction)
    {
        var now = SetOf(regime, direction);
        return now == RegimeSet.None || (SetOf(filter) & now) != 0;
    }

    /// <summary>Las condiciones en que deja entrar un filtro.</summary>
    public static RegimeSet SetOf(RegimeFilter filter) => filter switch
    {
        RegimeFilter.RangeOnly => RegimeSet.Range,
        RegimeFilter.NoTrend => RegimeSet.Range | RegimeSet.Mixed,
        RegimeFilter.TrendOnly => RegimeSet.UpTrend | RegimeSet.DownTrend,
        RegimeFilter.NoRange => RegimeSet.Mixed | RegimeSet.UpTrend | RegimeSet.DownTrend,
        RegimeFilter.UpTrendOnly => RegimeSet.UpTrend,
        RegimeFilter.DownTrendOnly => RegimeSet.DownTrend,
        RegimeFilter.MixedOnly => RegimeSet.Mixed,
        RegimeFilter.RangeOrUpTrend => RegimeSet.Range | RegimeSet.UpTrend,
        RegimeFilter.RangeOrDownTrend => RegimeSet.Range | RegimeSet.DownTrend,
        RegimeFilter.MixedOrUpTrend => RegimeSet.Mixed | RegimeSet.UpTrend,
        RegimeFilter.MixedOrDownTrend => RegimeSet.Mixed | RegimeSet.DownTrend,
        RegimeFilter.NoDownTrend => RegimeSet.Range | RegimeSet.Mixed | RegimeSet.UpTrend,
        RegimeFilter.NoUpTrend => RegimeSet.Range | RegimeSet.Mixed | RegimeSet.DownTrend,
        RegimeFilter.NoMixed => RegimeSet.Range | RegimeSet.UpTrend | RegimeSet.DownTrend,
        _ => RegimeSet.All,
    };

    /// <summary>El filtro que deja entrar justo en esas condiciones (sin ninguna, o con todas: sin filtro).</summary>
    public static RegimeFilter FilterOf(RegimeSet set)
    {
        if (set == RegimeSet.None) return RegimeFilter.All;
        foreach (var f in Enum.GetValues<RegimeFilter>())
            if (SetOf(f) == set)
                return f;
        return RegimeFilter.All;
    }

    /// <summary>La condición de un momento: rango, mixto o tendencia alcista o bajista (una tendencia sin dirección cuenta como las dos).</summary>
    public static RegimeSet SetOf(MarketRegime regime, int? direction) => regime switch
    {
        MarketRegime.Range => RegimeSet.Range,
        MarketRegime.Mixed => RegimeSet.Mixed,
        MarketRegime.Trend => direction > 0 ? RegimeSet.UpTrend : direction < 0 ? RegimeSet.DownTrend : RegimeSet.UpTrend | RegimeSet.DownTrend,
        _ => RegimeSet.None,
    };

    /// <summary>La condición según la eficiencia de la tendencia y su dirección (las que guarda cada operación).</summary>
    public static RegimeSet SetOf(double trend, int? direction) =>
        SetOf(trend <= RangeLimit ? MarketRegime.Range : trend >= TrendLimit ? MarketRegime.Trend : MarketRegime.Mixed, direction);

    /// <summary>Junta dos series de cierres por hora (la segunda pisa a la primera en las horas que se repiten), en orden.</summary>
    public static List<(DateTime Time, decimal Close)> Merge(IEnumerable<(DateTime Time, decimal Close)>? first, IEnumerable<(DateTime Time, decimal Close)> second)
    {
        var map = new SortedDictionary<DateTime, decimal>();
        if (first != null)
            foreach (var (t, c) in first)
                map[t] = c;
        foreach (var (t, c) in second) map[t] = c;
        return map.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>Cierres por hora de unos datos (el último precio de cada hora), para darle historia al contexto.</summary>
    public static List<(DateTime Time, decimal Close)> HourlyCloses(TickData data)
    {
        var list = new List<(DateTime, decimal)>();
        long hour = long.MinValue;
        for (int i = data.Start; i < data.End; i++)
        {
            long t = data.TimeTicks(i);
            long h = t - t % TimeSpan.TicksPerHour;
            decimal price = data.Instrument.FromTicks(data.PriceTicks(i));
            if (h != hour)
            {
                list.Add((new DateTime(h, DateTimeKind.Utc), price));
                hour = h;
            }
            else list[^1] = (list[^1].Item1, price);
        }

        return list;
    }

    /// <summary>Texto corto del contexto: «tendencia alcista (0.42) · volatilidad percentil 28».</summary>
    public string Describe() =>
        Trend is not { } t ? "sin datos de contexto todavía"
        : $"{RegimeLabel.ToLowerInvariant()} ({t.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)})" +
          (VolatilityRank is { } r ? $" · volatilidad percentil {r:0}" : "");
}
