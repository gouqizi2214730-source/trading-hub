using System.Text.Json;
using TradingHub.Feeds;
using TradingHub.Market;

namespace TradingHub.App.Services;

/// <summary>
/// Lista de instrumentos de cada conexión guardada en disco: sin red (o con el exchange caído) igual se abren los gráficos
/// de lo que ya se conocía, con la historia que está bajada.
/// </summary>
public static class InstrumentCatalog
{
    private sealed record Row(string Symbol, string FeedId, string Exchange, decimal TickSize, decimal VolumeStep, decimal PointValue, string BaseAsset, string QuoteAsset, string Description);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<Instrument>> MemoryCache = new(StringComparer.Ordinal);

    private static string Dir => Path.Combine(AppPaths.Root, "Instrumentos");

    private static string FileFor(string profileId)
    {
        var name = string.Concat(profileId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(Dir, name + ".json");
    }

    /// <summary>Pide la lista al feed; si no se puede (sin red), la última que se guardó.</summary>
    public static async Task<IReadOnlyList<Instrument>> LoadAsync(IMarketDataFeed feed, string profileId, CancellationToken ct)
    {
        try
        {
            var list = await feed.GetInstrumentsAsync(ct).ConfigureAwait(false);
            if (list.Count > 0) Save(profileId, list);
            return list;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var cached = Read(profileId);
            if (cached.Count > 0) return cached;
            var disk = SynthesizeFromDisk(feed, profileId);
            if (disk.Count > 0) return disk;
            throw;
        }
    }

    private static IReadOnlyList<Instrument> SynthesizeFromDisk(IMarketDataFeed feed, string profileId)
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var res = new List<Instrument>();
        string feedId = feed.Id;
        foreach (var root in new[] { AppPaths.Ticks, AppPaths.Klines })
        {
            var dir = Path.Combine(root, feedId);
            if (Directory.Exists(dir))
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                    symbols.Add(Path.GetFileName(d));
            }
        }

        if (feedId is "binance-futures" or "binance-spot" or "bybit-linear" or "bybit-spot")
        {
            foreach (var p in new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT", "DOGEUSDT" })
                symbols.Add(p);
        }

        foreach (var sym in symbols.OrderBy(s => s))
        {
            decimal tick = TradingHub.Data.HistorySources.StoredTickSize(AppPaths.Ticks, feedId, sym) ?? 0.01m;
            res.Add(new Instrument
            {
                Symbol = sym,
                FeedId = feedId,
                Exchange = feed.DisplayName,
                TickSize = tick,
                VolumeStep = 0.001m,
                PointValue = 1m,
                BaseAsset = sym.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) ? sym[..^4] : sym,
                QuoteAsset = sym.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) ? "USDT" : "",
                Description = $"{sym} ({feed.DisplayName})",
            });
        }

        return res;
    }

    private static void Save(string profileId, IReadOnlyList<Instrument> list)
    {
        MemoryCache[profileId] = list;
        try
        {
            var rows = list.Select(i => new Row(i.Symbol, i.FeedId, i.Exchange, i.TickSize, i.VolumeStep, i.PointValue, i.BaseAsset, i.QuoteAsset, i.Description)).ToList();
            TradingHub.Common.AtomicFile.WriteAllText(FileFor(profileId), JsonSerializer.Serialize(rows));
        }
        catch
        {
            // sin caché: la próxima vez se pide de nuevo
        }
    }

    public static IReadOnlyList<Instrument> Read(string profileId)
    {
        if (MemoryCache.TryGetValue(profileId, out var cached)) return cached;
        try
        {
            var path = FileFor(profileId);
            if (!File.Exists(path)) return Array.Empty<Instrument>();
            var rows = JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(path)) ?? new List<Row>();
            var list = rows.Select(r => new Instrument
            {
                Symbol = r.Symbol, FeedId = r.FeedId, Exchange = r.Exchange, TickSize = r.TickSize, VolumeStep = r.VolumeStep, PointValue = r.PointValue,
                BaseAsset = r.BaseAsset, QuoteAsset = r.QuoteAsset, Description = r.Description,
            }).ToList();
            MemoryCache[profileId] = list;
            return list;
        }
        catch
        {
            return Array.Empty<Instrument>();
        }
    }
}
