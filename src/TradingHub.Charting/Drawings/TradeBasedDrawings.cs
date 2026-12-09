using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;
using TradingHub.Data;
using TradingHub.Market;
using TradingHub.Rendering;
using TradingHub.Rendering.Context;

namespace TradingHub.Charting.Drawings;

/// <summary>
/// Cálculo de los dibujos que se arman con las operaciones (no con las velas del gráfico): VWAP anclado y perfil de rango
/// fijo. Como salen del almacén de operaciones al tick, dan exactamente lo mismo en cualquier período y con cualquier
/// zoom o paso de precio. Lo calculado se guarda en el dibujo y solo se rehace si cambian los puntos, los ajustes o
/// llegan operaciones nuevas (y entonces, de forma incremental).
/// </summary>
public sealed class TradeDrawingCalc
{
    // ------------------------------------------------------------------ VWAP anclado

    private sealed class VwapState
    {
        public string Key = "";
        public long Generation = -1;
        public int Processed;          // operaciones ya sumadas
        public decimal Pv, V, P2v;     // acumulados desde el ancla
        public int AnchorIndex;
        // por vela del gráfico: VWAP y desvío al cierre de la vela (índice = barra − primera barra)
        public int FirstBar;
        public readonly List<(float Vwap, float Sd)> Bars = new();
        public string SeriesKey = "";
    }

    private readonly VwapState _vwap = new();

    /// <summary>VWAP y desvío al cierre de cada vela desde el ancla (null donde todavía no hay datos).</summary>
    public (int FirstBar, IReadOnlyList<(float Vwap, float Sd)> Bars) AnchoredVwap(TradeStore store, CandleSeries series, DateTime anchorUtc)
    {
        var s = _vwap;
        string key = anchorUtc.Ticks.ToString();
        string seriesKey = series.Period.Code + "|" + series.PriceStep;
        if (s.Key != key || s.Generation != store.Generation || s.SeriesKey != seriesKey || series.Count == 0 || s.Processed > store.Count)
        {
            s.Key = key;
            s.Generation = store.Generation;
            s.SeriesKey = seriesKey;
            s.AnchorIndex = store.LowerBound(anchorUtc);
            s.Processed = s.AnchorIndex;
            s.Pv = s.V = s.P2v = 0;
            s.Bars.Clear();
            s.FirstBar = series.FindBar(anchorUtc);
            if (s.FirstBar < 0) s.FirstBar = 0;
        }

        if (series.Count == 0) return (0, s.Bars);
        // sigue desde la última vela que se calculó (la que estaba en curso se vuelve a hacer)
        int bar = s.FirstBar + Math.Max(0, s.Bars.Count - 1);
        while (bar < series.Count)
        {
            var c = series[bar];
            int end = bar < series.Count - 1 ? Math.Min(c.LastTradeIndex, store.Count - 1) : store.Count - 1;
            if (bar < series.Count - 1 && c.LastTradeIndex < 0) end = s.Processed - 1; // vela sin operaciones
            if (end >= s.Processed)
            {
                var inst = series.Instrument;
                for (int i = s.Processed; i <= end; i++)
                {
                    store.ReadAt(i, out _, out _, out long pt, out decimal v, out _);
                    decimal p = inst.FromTicks(pt);
                    s.Pv += p * v;
                    s.V += v;
                    s.P2v += p * p * v;
                }

                s.Processed = end + 1;
            }

            float vwap = s.V > 0 ? (float)(s.Pv / s.V) : float.NaN;
            float sd = s.V > 0 ? (float)Math.Sqrt((double)Math.Max(0, s.P2v / s.V - (s.Pv / s.V) * (s.Pv / s.V))) : 0;
            // la vela en curso ya tiene su entrada (se actualiza en cada llamada); al cerrarse queda como está
            if (s.Bars.Count > bar - s.FirstBar) s.Bars[bar - s.FirstBar] = (vwap, sd);
            else s.Bars.Add((vwap, sd));
            if (bar == series.Count - 1) break;
            bar++;
        }

        return (s.FirstBar, s.Bars);
    }

    // ------------------------------------------------------------------ perfil de rango fijo

    public sealed class ProfileResult
    {
        public decimal RowSize;
        public decimal Low, High;
        public SortedDictionary<decimal, (decimal Bid, decimal Ask)> Rows = new();
        public decimal Poc, Vah, Val, Total, MaxVolume;
        public int Trades;
        public DateTime From, To;
    }

    private string _profileKey = "";
    private long _profileGeneration = -1;
    private int _profileStart;
    private int _profileEnd;
    private int _profileCount;
    private bool _profileOpen;
    private long _profileLo = long.MaxValue, _profileHi = long.MinValue;
    private Dictionary<long, (decimal Bid, decimal Ask)>? _profileTicks;
    private ProfileResult? _profile;

    /// <summary>Perfil de las operaciones entre dos instantes (actualización incremental O(Δ) en cola viva).</summary>
    public ProfileResult? FixedRangeProfile(TradeStore store, Instrument instrument, DateTime fromUtc, DateTime toUtc, int rows, int valueAreaPercent)
    {
        if (toUtc < fromUtc) (fromUtc, toUtc) = (toUtc, fromUtc);
        bool open = toUtc >= store.LastTime; // sigue creciendo con cada operación
        string key = string.Join("|", fromUtc.Ticks, toUtc.Ticks, rows, valueAreaPercent, instrument.TickSize);
        if (_profile != null && _profileKey == key && _profileGeneration == store.Generation && ((!open && !_profileOpen) || _profileCount == store.Count)) return _profile;

        bool canIncrement = _profileOpen && _profileTicks != null && _profileKey == key && _profileGeneration == store.Generation && _profileCount <= store.Count;
        int a = canIncrement ? _profileStart : store.LowerBound(fromUtc);
        int b = store.LowerBound(toUtc);
        if (b <= a)
        {
            _profileKey = key;
            _profileGeneration = store.Generation;
            _profileCount = store.Count;
            _profileOpen = open;
            _profileTicks = null;
            return _profile = null;
        }

        if (canIncrement && b >= _profileEnd)
        {
            for (int i = _profileEnd; i < b; i++)
            {
                store.ReadAt(i, out _, out _, out long pt, out decimal v, out var side);
                if (pt < _profileLo) _profileLo = pt;
                if (pt > _profileHi) _profileHi = pt;
                ref var acc = ref CollectionsMarshal.GetValueRefOrAddDefault(_profileTicks!, pt, out _);
                if (side == TradeSide.Buy) acc.Ask += v;
                else if (side == TradeSide.Sell) acc.Bid += v;
                else { decimal half = v / 2; acc.Bid += half; acc.Ask += half; }
            }

            _profileEnd = b;
            _profileCount = store.Count;
            _profileOpen = open;
        }
        else
        {
            _profileKey = key;
            _profileGeneration = store.Generation;
            _profileStart = a;
            _profileEnd = b;
            _profileCount = store.Count;
            _profileOpen = open;
            _profileTicks = new Dictionary<long, (decimal Bid, decimal Ask)>(512);
            _profileLo = long.MaxValue;
            _profileHi = long.MinValue;

            // agrupado inicial por precio en la GPU/CPU rápida (millones de operaciones), o disperso si el rango excede el tope denso
            var bins = TradingHub.Compute.GpuCompute.BinByPrice(store, a, b);
            if (bins != null)
            {
                _profileLo = bins.Low;
                _profileHi = bins.High;
                long binSpan = bins.High - bins.Low + 1;
                for (long i = 0; i < binSpan; i++)
                {
                    double bidV = bins.Bid[i], askV = bins.Ask[i];
                    if (bidV == 0 && askV == 0) continue;
                    _profileTicks[bins.Low + i] = ((decimal)bidV, (decimal)askV);
                }
            }
            else
            {
                for (int i = a; i < b; i++)
                {
                    store.ReadAt(i, out _, out _, out long pt, out decimal v, out var side);
                    if (pt < _profileLo) _profileLo = pt;
                    if (pt > _profileHi) _profileHi = pt;
                    ref var acc = ref CollectionsMarshal.GetValueRefOrAddDefault(_profileTicks, pt, out _);
                    if (side == TradeSide.Buy) acc.Ask += v;
                    else if (side == TradeSide.Sell) acc.Bid += v;
                    else { decimal half = v / 2; acc.Bid += half; acc.Ask += half; }
                }
            }
        }

        if (_profileTicks == null || _profileTicks.Count == 0 || _profileLo > _profileHi) return _profile = null;
        long lo = _profileLo, hi = _profileHi;
        decimal tick = instrument.TickSize;
        long span = hi - lo + 1;
        long ticksPerRow = rows <= 0 ? 1 : Math.Max(1, (long)Math.Ceiling(span / (double)rows));
        var result = new ProfileResult { RowSize = tick * ticksPerRow, Low = instrument.FromTicks(lo), High = instrument.FromTicks(hi), Trades = b - a, From = fromUtc, To = toUtc };
        foreach (var (pt, v) in _profileTicks)
        {
            long offset = pt - lo;
            decimal row = instrument.FromTicks(lo + offset / ticksPerRow * ticksPerRow);
            result.Rows.TryGetValue(row, out var r);
            result.Rows[row] = (r.Bid + v.Bid, r.Ask + v.Ask);
        }

        decimal max = -1, poc = 0, total = 0;
        foreach (var (row, v) in result.Rows)
        {
            decimal vol = v.Bid + v.Ask;
            total += vol;
            if (vol > max)
            {
                max = vol;
                poc = row;
            }
        }

        result.Poc = poc;
        result.Total = total;
        result.MaxVolume = max;
        int n = result.Rows.Count;
        var prices = new decimal[n];
        var vols = new decimal[n];
        int idx = 0, pi = 0;
        foreach (var (row, v) in result.Rows)
        {
            prices[idx] = row;
            vols[idx] = v.Bid + v.Ask;
            if (row == poc) pi = idx;
            idx++;
        }

        int up = pi, dn = pi;
        decimal accVol = max, target = total * valueAreaPercent / 100m;
        while (accVol < target && (up < n - 1 || dn > 0))
        {
            decimal vu = up < n - 1 ? vols[up + 1] : -1, vd = dn > 0 ? vols[dn - 1] : -1;
            if (vu >= vd) accVol += vols[++up];
            else accVol += vols[--dn];
        }

        result.Vah = prices[up] + result.RowSize - tick;
        result.Val = prices[dn];
        return _profile = result;
    }
}
