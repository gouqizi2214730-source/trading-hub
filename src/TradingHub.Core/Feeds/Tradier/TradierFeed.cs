using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.Tradier;

/// <summary>Configuración de Tradier (acciones y ETFs de EE.UU.; Sandbox gratis o cuenta real con Bearer token).</summary>
public sealed class TradierSettings
{
    public static readonly string[] DefaultSymbols =
    {
        "AAPL", "MSFT", "NVDA", "SPY", "QQQ", "TSLA", "AMZN", "META", "GOOGL", "AMD", "IWM", "DIA",
    };

    public bool Sandbox { get; set; } = true;
    public string Token { get; set; } = "";
    public string AccountId { get; set; } = "";
    public List<string> Symbols { get; set; } = new(DefaultSymbols);
    public string? BaseUrl { get; set; }

    public string Rest => (!string.IsNullOrWhiteSpace(BaseUrl)
        ? BaseUrl!
        : (Sandbox ? "https://sandbox.tradier.com/v1" : "https://api.tradier.com/v1")).Trim().TrimEnd('/');
}

/// <summary>Tradier devuelve un objeto cuando hay un elemento, un array cuando hay varios, o "null"/null cuando no hay ninguno.</summary>
public static class TradierJson
{
    public static IEnumerable<JsonElement> OneOrMany(JsonElement parent, string property)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var el))
            yield break;
        if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    yield return item;
        }
    }
}

internal sealed class TradierHttp : IDisposable
{
    private readonly TradierSettings _s;
    private readonly HttpClient _http;
    private string? _account;

    public TradierHttp(TradierSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public TradierSettings Settings => _s;

    public async Task<JsonDocument?> SendAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct, bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(_s.Token))
            throw new InvalidOperationException("Falta el token de Tradier en Conexiones.");

        using var req = new HttpRequestMessage(method, _s.Rest + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _s.Token.Trim());
        if (form != null) req.Content = new FormUrlEncodedContent(form);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound) return null;
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Tradier respondió {(int)resp.StatusCode}: {text}");
        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
    }

    public async Task<string> AccountAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_account)) return _account;
        if (!string.IsNullOrWhiteSpace(_s.AccountId)) return _account = _s.AccountId.Trim();
        using var doc = await SendAsync(HttpMethod.Get, "/user/profile", null, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("profile", out var profile))
        {
            foreach (var acc in TradierJson.OneOrMany(profile, "account"))
            {
                string num = RestJson.Str(acc, "account_number");
                if (num.Length > 0) return _account = num;
            }
        }

        throw new InvalidOperationException("El token de Tradier no tiene cuentas asociadas.");
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Feed de mercado de Tradier (acciones y ETFs de EE.UU.: cotizaciones y velas intradía timesales).</summary>
public sealed class TradierFeed : IMarketDataFeed, IKlineHistory
{
    public const string FeedId = "tradier";
    private readonly TradierHttp _api;
    private long _liveId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
    private static readonly TimeZoneInfo Eastern = ResolveEastern();

    public TradierFeed(TradierSettings settings, HttpMessageHandler? handler = null) =>
        _api = new TradierHttp(settings, handler);

    private static TimeZoneInfo ResolveEastern()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); } catch { }
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); } catch { }
        return TimeZoneInfo.Utc;
    }

    public string Id => FeedId;
    public string DisplayName => "Tradier";
    public bool SupportsHistory => true;
    public bool IsLive => true;
    public bool RecentTradesOnly => true;

    public Task<IReadOnlyList<Instrument>> GetInstrumentsAsync(CancellationToken ct)
    {
        IEnumerable<string> raw = _api.Settings.Symbols?.Count > 0 ? _api.Settings.Symbols : TradierSettings.DefaultSymbols;
        var syms = raw
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => new Instrument
            {
                Symbol = s,
                FeedId = FeedId,
                Exchange = "Tradier",
                TickSize = 0.01m,
                VolumeStep = 1m,
                PointValue = 1m,
                BaseAsset = s,
                QuoteAsset = "USD",
                Description = $"{s} · Tradier",
            })
            .ToList();
        return Task.FromResult<IReadOnlyList<Instrument>>(syms);
    }

    public Task LoadTradesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, long? fromId,
        Func<IReadOnlyList<Trade>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        progress?.Report(1);
        return Task.CompletedTask;
    }

    public Task<DateTime?> FirstAvailableAsync(Instrument instrument, CancellationToken ct) =>
        Task.FromResult<DateTime?>(DateTime.UtcNow.AddDays(-30));

    public async Task LoadKlinesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, int minutes, decimal endPrice,
        Func<IReadOnlyList<Kline>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        if (toUtc <= fromUtc) { progress?.Report(1); return; }
        string iv = minutes >= 15 ? "15min" : minutes >= 5 ? "5min" : "1min";
        var sEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), Eastern);
        var eEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc), Eastern);
        string url = $"/markets/timesales?symbol={Uri.EscapeDataString(instrument.Symbol.ToUpperInvariant())}&interval={iv}&start={Uri.EscapeDataString(sEt.ToString("yyyy-MM-dd HH:mm", RestJson.Inv))}&end={Uri.EscapeDataString(eEt.ToString("yyyy-MM-dd HH:mm", RestJson.Inv))}&session_filter=all";
        using var doc = await _api.SendAsync(HttpMethod.Get, url, null, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("series", out var series))
        {
            var list = new List<Kline>();
            foreach (var c in TradierJson.OneOrMany(series, "data"))
            {
                long ts = (long)RestJson.Dec(c, "timestamp");
                long ms = ts > 0 ? ts * 1000L : new DateTimeOffset(RestJson.ParseUtc(RestJson.Str(c, "time"), DateTime.UtcNow), TimeSpan.Zero).ToUnixTimeMilliseconds();
                list.Add(new Kline(ms, RestJson.Dec(c, "open"), RestJson.Dec(c, "high"), RestJson.Dec(c, "low"), RestJson.Dec(c, "close"), Math.Max(0m, RestJson.Dec(c, "volume")), 0m, false));
            }

            list.Sort((a, b) => a.OpenTimeMs.CompareTo(b.OpenTimeMs));
            if (list.Count > 0) onBatch(list);
        }

        progress?.Report(1);
    }

    public IDisposable Subscribe(Instrument instrument, IMarketDataSink sink) =>
        LiveSubscription.Start(instrument, sink, async (live, ct) =>
        {
            var book = new OrderBookBuilder();
            decimal lastPx = 0m, lastBid = 0m, lastAsk = 0m;
            var lastSide = TradeSide.Buy;
            int failures = 0;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var doc = await _api.SendAsync(HttpMethod.Get, $"/markets/quotes?symbols={Uri.EscapeDataString(instrument.Symbol.ToUpperInvariant())}&greeks=false", null, ct).ConfigureAwait(false);
                    if (doc != null && doc.RootElement.TryGetProperty("quotes", out var quotes))
                    {
                        var q = TradierJson.OneOrMany(quotes, "quote").FirstOrDefault();
                        if (q.ValueKind == JsonValueKind.Object)
                        {
                            decimal last = RestJson.Dec(q, "last");
                            decimal bid = RestJson.Dec(q, "bid");
                            decimal ask = RestJson.Dec(q, "ask");
                            decimal px = last > 0 ? last : (bid > 0 && ask > 0 ? (bid + ask) / 2m : Math.Max(bid, ask));
                            if (px > 0)
                            {
                                failures = 0;
                                live.SetChannel("precios", FeedStatus.Connected, null);
                                px = instrument.RoundPrice(px);
                                var now = DateTime.UtcNow;
                                if (px != lastPx)
                                {
                                    var side = HistoryBuilder.TickRule(px, ref lastPx, ref lastSide);
                                    sink.OnTrades(instrument, new[] { new Trade(Interlocked.Increment(ref _liveId), now, px, 1m, side) });
                                }

                                if (bid > 0 && ask > 0 && (bid != lastBid || ask != lastAsk))
                                {
                                    lastBid = bid;
                                    lastAsk = ask;
                                    book.Clear();
                                    book.Set(BookSide.Bid, instrument.ToTicks(bid), Math.Max(1m, RestJson.Dec(q, "bidsize")));
                                    book.Set(BookSide.Ask, instrument.ToTicks(ask), Math.Max(1m, RestJson.Dec(q, "asksize")));
                                    sink.OnDepth(instrument, book.BuildUpdate(now, 2, true));
                                }
                            }
                        }
                    }

                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failures++;
                    var wait = LiveSubscription.Backoff(failures);
                    live.SetChannel("precios", FeedStatus.Reconnecting, $"Reconectando en {wait.TotalSeconds:0} s ({ex.Message})");
                    await Task.Delay(wait, ct).ContinueWith(_ => { }).ConfigureAwait(false);
                }
            }

            live.SetChannel("precios", FeedStatus.Disconnected, null);
        });

    public void Dispose() => _api.Dispose();
}

/// <summary>Adaptador REST de trading de Tradier v1 (acciones y ETFs de EE.UU.; Sandbox y Live).</summary>
public sealed class TradierAccountClient : IRestBrokerAdapter
{
    private readonly TradierHttp _api;

    public TradierAccountClient(TradierSettings settings, HttpMessageHandler? handler = null) =>
        _api = new TradierHttp(settings, handler);

    public string BrokerTag => "Tradier";
    public bool IsReal => !_api.Settings.Sandbox;

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/accounts/{Uri.EscapeDataString(acc)}/balances", null, ct).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("balances", out var b) || b.ValueKind != JsonValueKind.Object) return null;
        decimal eq = RestJson.Dec(b, "total_equity");
        decimal cash = RestJson.Dec(b, "total_cash");
        decimal avail = b.TryGetProperty("margin", out var m) && RestJson.Dec(m, "stock_buying_power") is > 0 and var bp ? bp
            : b.TryGetProperty("cash", out var c) && RestJson.Dec(c, "cash_available") is > 0 and var ca ? ca
            : cash;
        return new BrokerWallet(eq, avail, RestJson.Dec(b, "open_pl"), cash);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/accounts/{Uri.EscapeDataString(acc)}/positions", null, ct).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("positions", out var positions)) return null;
        foreach (var p in TradierJson.OneOrMany(positions, "position"))
        {
            if (!RestJson.Str(p, "symbol").Equals(symbol, StringComparison.OrdinalIgnoreCase)) continue;
            decimal qty = RestJson.Dec(p, "quantity");
            if (qty == 0) return null;
            decimal cost = RestJson.Dec(p, "cost_basis");
            decimal avg = Math.Abs(cost) / Math.Abs(qty);
            return new BrokerPosition(symbol, qty, avg, 0m);
        }

        return null;
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/accounts/{Uri.EscapeDataString(acc)}/orders?includeTags=true", null, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (doc == null || !doc.RootElement.TryGetProperty("orders", out var orders)) return list;
        foreach (var o in TradierJson.OneOrMany(orders, "order"))
        {
            if (!RestJson.Str(o, "symbol").Equals(symbol, StringComparison.OrdinalIgnoreCase)) continue;
            string st = RestJson.Str(o, "status").ToLowerInvariant();
            if (st is not ("open" or "pending" or "partially_filled" or "submitted")) continue;
            string side = RestJson.Str(o, "side").ToLowerInvariant();
            bool buy = side is "buy" or "buy_to_cover";
            string t = RestJson.Str(o, "type").ToLowerInvariant();
            var kind = t is "stop" or "stop_limit" ? OrderTypes.Stop : t == "limit" ? OrderTypes.Limit : OrderTypes.Market;
            decimal px = RestJson.Dec(o, "price");
            decimal stp = RestJson.Dec(o, "stop_price");
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "id"),
                RestJson.Str(o, "tag"),
                symbol,
                buy,
                kind,
                kind == OrderTypes.Stop ? stp : px,
                stp,
                RestJson.Dec(o, "quantity"),
                RestJson.Dec(o, "exec_quantity"),
                side is "buy_to_cover" or "sell"));
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("order", out var o) || o.ValueKind != JsonValueKind.Object) return null;
        string st = RestJson.Str(o, "status").ToLowerInvariant() switch
        {
            "filled" => "Filled",
            "canceled" or "expired" => "Canceled",
            "rejected" => "Rejected",
            _ => "",
        };
        return new BrokerOrderResult(st, RestJson.Dec(o, "exec_quantity"), RestJson.Dec(o, "avg_fill_price"));
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty,
        decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        var pos = await GetPositionAsync(instrument.Symbol, ct).ConfigureAwait(false);
        decimal cur = pos?.Size ?? 0m;
        string side = dir == OrderDirections.Buy
            ? ((reduceOnly || cur < 0) ? "buy_to_cover" : "buy")
            : ((reduceOnly || cur > 0) ? "sell" : "sell_short");

        var form = new List<KeyValuePair<string, string>>
        {
            new("class", "equity"),
            new("symbol", instrument.Symbol.ToUpperInvariant()),
            new("side", side),
            new("quantity", RestJson.Fmt(qty)),
            new("type", type == OrderTypes.Market ? "market" : type == OrderTypes.Stop ? "stop" : "limit"),
            new("duration", type == OrderTypes.Market ? "day" : "gtc"),
        };
        if (type == OrderTypes.Limit) form.Add(new("price", RestJson.Fmt(price)));
        else if (type == OrderTypes.Stop) form.Add(new("stop", RestJson.Fmt(price)));
        if (!string.IsNullOrWhiteSpace(clientId)) form.Add(new("tag", clientId.Length > 255 ? clientId[..255] : clientId));

        using var doc = await _api.SendAsync(HttpMethod.Post, $"/accounts/{Uri.EscapeDataString(acc)}/orders", form, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("order", out var o)) return RestJson.Str(o, "id");
        return "";
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        // Tradier no permite cambiar la cantidad con PUT /orders/{id}: se cancela y se reemplaza.
        if (quantityChanged)
        {
            await CancelOrderAsync(instrument.Symbol, order.ExchangeOrderId, ct).ConfigureAwait(false);
            return await PlaceOrderAsync(instrument, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, "", 0m, ct).ConfigureAwait(false);
        }

        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        var form = new List<KeyValuePair<string, string>>
        {
            new("type", order.Type == OrderTypes.Stop ? "stop" : "limit"),
            new("duration", "gtc"),
        };
        if (order.Type == OrderTypes.Stop) form.Add(new("stop", RestJson.Fmt(newPrice)));
        else form.Add(new("price", RestJson.Fmt(newPrice)));

        using var doc = await _api.SendAsync(HttpMethod.Put, $"/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(order.ExchangeOrderId)}", form, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("order", out var o)) return RestJson.Str(o, "id");
        return null;
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
        using var _ = await _api.SendAsync(HttpMethod.Delete, $"/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        var open = await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false);
        foreach (var o in open)
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        try
        {
            string acc = await _api.AccountAsync(ct).ConfigureAwait(false);
            var w = await GetWalletAsync(ct).ConfigureAwait(false);
            string mode = _api.Settings.Sandbox ? "sandbox" : "REAL";
            return (true, $"Tradier ({mode}) OK · cuenta {acc}, patrimonio {(w?.Equity ?? 0m).ToString("N2", RestJson.Inv)} USD.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public void Dispose() => _api.Dispose();
}
