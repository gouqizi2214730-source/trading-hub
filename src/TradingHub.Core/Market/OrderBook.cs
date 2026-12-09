namespace TradingHub.Market;

public enum BookSide : byte
{
    Bid = 0,
    Ask = 1,
}

/// <summary>Un nivel del libro: precio (en ticks) y tamaño.</summary>
public readonly record struct BookLevel(long PriceTicks, decimal Size);

/// <summary>Cambio de un nivel del libro (tamaño absoluto; 0 = nivel eliminado).</summary>
public readonly record struct BookChange(BookSide Side, long PriceTicks, decimal Size);

/// <summary>
/// Foto inmutable del libro de órdenes. Los feeds la generan en su hilo y la UI la consume
/// sin locks. Bids ordenados de mayor a menor precio, asks de menor a mayor.
/// </summary>
public sealed class DepthSnapshot
{
    public static readonly DepthSnapshot Empty = new(Array.Empty<BookLevel>(), Array.Empty<BookLevel>(), DateTime.MinValue);

    public BookLevel[] Bids { get; }
    public BookLevel[] Asks { get; }
    public DateTime Time { get; }

    public DepthSnapshot(BookLevel[] bids, BookLevel[] asks, DateTime time)
    {
        Bids = bids;
        Asks = asks;
        Time = time;
    }

    public bool HasBid => Bids.Length > 0;
    public bool HasAsk => Asks.Length > 0;
    public long BestBidTicks => Bids.Length > 0 ? Bids[0].PriceTicks : long.MinValue;
    public long BestAskTicks => Asks.Length > 0 ? Asks[0].PriceTicks : long.MaxValue;
    public decimal BestBidSize => Bids.Length > 0 ? Bids[0].Size : 0;
    public decimal BestAskSize => Asks.Length > 0 ? Asks[0].Size : 0;

    /// <summary>Tamaño en un precio exacto (búsqueda binaria).</summary>
    public decimal GetSize(BookSide side, long priceTicks)
    {
        var arr = side == BookSide.Bid ? Bids : Asks;
        int lo = 0, hi = arr.Length - 1;
        bool descending = side == BookSide.Bid;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            long p = arr[mid].PriceTicks;
            if (p == priceTicks) return arr[mid].Size;
            bool goRight = descending ? p > priceTicks : p < priceTicks;
            if (goRight) lo = mid + 1; else hi = mid - 1;
        }
        return 0;
    }

    /// <summary>Suma de tamaños en el rango [fromTicks, toTicks] (inclusive) de un lado (búsqueda binaria O(log N + K)).</summary>
    public decimal SumRange(BookSide side, long fromTicks, long toTicks)
    {
        if (fromTicks > toTicks) (fromTicks, toTicks) = (toTicks, fromTicks);
        var arr = side == BookSide.Bid ? Bids : Asks;
        int n = arr.Length;
        if (n == 0) return 0;
        decimal sum = 0;
        if (side == BookSide.Bid)
        {
            // descending: find first index with PriceTicks <= toTicks
            int lo = 0, hi = n;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (arr[mid].PriceTicks > toTicks) lo = mid + 1; else hi = mid;
            }

            for (int i = lo; i < n && arr[i].PriceTicks >= fromTicks; i++) sum += arr[i].Size;
        }
        else
        {
            // ascending: find first index with PriceTicks >= fromTicks
            int lo = 0, hi = n;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (arr[mid].PriceTicks < fromTicks) lo = mid + 1; else hi = mid;
            }

            for (int i = lo; i < n && arr[i].PriceTicks <= toTicks; i++) sum += arr[i].Size;
        }

        return sum;
    }
}

/// <summary>Una actualización de profundidad: la foto completa más los cambios que la produjeron.</summary>
public sealed class DepthUpdate
{
    public required DepthSnapshot Snapshot { get; init; }
    public IReadOnlyList<BookChange> Changes { get; init; } = Array.Empty<BookChange>();
    public bool IsFullRefresh { get; init; }
}

/// <summary>
/// Libro mutable que mantienen los feeds (un solo hilo). Genera <see cref="DepthSnapshot"/>.
/// </summary>
public sealed class OrderBookBuilder
{
    private readonly SortedDictionary<long, decimal> _bids = new(Comparer<long>.Create((a, b) => b.CompareTo(a)));
    private readonly SortedDictionary<long, decimal> _asks = new();
    private readonly List<BookChange> _pending = new();
    private readonly List<long> _uncrossScratch = new();

    public int BidCount => _bids.Count;
    public int AskCount => _asks.Count;

    public void Clear()
    {
        _bids.Clear();
        _asks.Clear();
        _pending.Clear();
    }

    public void Set(BookSide side, long priceTicks, decimal size)
    {
        var dict = side == BookSide.Bid ? _bids : _asks;
        if (size <= 0)
        {
            if (dict.Remove(priceTicks)) _pending.Add(new BookChange(side, priceTicks, 0));
        }
        else
        {
            if (!dict.TryGetValue(priceTicks, out var old) || old != size)
            {
                dict[priceTicks] = size;
                _pending.Add(new BookChange(side, priceTicks, size));
            }
        }
    }

    /// <summary>Elimina niveles cruzados (puede pasar con feeds que mandan bid/ask por separado).</summary>
    public void Uncross(BookSide aggressorSideUpdated)
    {
        if (_bids.Count == 0 || _asks.Count == 0) return;
        long bestBid = 0, bestAsk = 0;
        foreach (var k in _bids.Keys) { bestBid = k; break; }
        foreach (var k in _asks.Keys) { bestAsk = k; break; }
        if (bestBid < bestAsk) return;
        _uncrossScratch.Clear();
        if (aggressorSideUpdated == BookSide.Bid)
        {
            foreach (var k in _asks.Keys)
            {
                if (k > bestBid) break;
                _uncrossScratch.Add(k);
            }

            for (int i = 0; i < _uncrossScratch.Count; i++) Set(BookSide.Ask, _uncrossScratch[i], 0);
        }
        else
        {
            foreach (var k in _bids.Keys)
            {
                if (k < bestAsk) break;
                _uncrossScratch.Add(k);
            }

            for (int i = 0; i < _uncrossScratch.Count; i++) Set(BookSide.Bid, _uncrossScratch[i], 0);
        }
    }

    public DepthUpdate BuildUpdate(DateTime time, int maxLevelsPerSide = 1000, bool fullRefresh = false)
    {
        var bids = new BookLevel[Math.Min(maxLevelsPerSide, _bids.Count)];
        int i = 0;
        foreach (var kv in _bids)
        {
            if (i >= bids.Length) break;
            bids[i++] = new BookLevel(kv.Key, kv.Value);
        }

        var asks = new BookLevel[Math.Min(maxLevelsPerSide, _asks.Count)];
        i = 0;
        foreach (var kv in _asks)
        {
            if (i >= asks.Length) break;
            asks[i++] = new BookLevel(kv.Key, kv.Value);
        }

        var changes = _pending.ToArray();
        _pending.Clear();
        return new DepthUpdate { Snapshot = new DepthSnapshot(bids, asks, time), Changes = changes, IsFullRefresh = fullRefresh };
    }
}
