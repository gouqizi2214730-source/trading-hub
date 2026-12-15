using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.InteractiveBrokers;

/// <summary>Cómo se conecta KVP a Interactive Brokers.</summary>
public enum IbMode
{
    /// <summary>Client Portal API local (puerto 5000 por defecto): cotizaciones, velas históricas y órdenes.</summary>
    ClientPortal,

    /// <summary>TWS / IB Gateway: solo prueba TCP del puerto de la API (sin datos ni órdenes).</summary>
    TwsProbe,
}

/// <summary>Configuración para Interactive Brokers Client Portal Gateway.</summary>
public sealed class IbSettings
{
    public static readonly string[] DefaultSymbols =
    {
        "AAPL", "MSFT", "NVDA", "SPY", "QQQ", "TSLA", "AMZN", "META", "GOOGL", "AMD", "IWM", "DIA",
    };

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5000;
    public string AccountId { get; set; } = "";
    public bool Paper { get; set; } = true;
    public bool AllowInsecureLocalTls { get; set; } = true;
    public List<string> Symbols { get; set; } = new(DefaultSymbols);
    public string? BaseUrl { get; set; }

    public string EffectiveBase => !string.IsNullOrWhiteSpace(BaseUrl)
        ? BaseUrl!.Trim().TrimEnd('/')
        : $"https://{(string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim())}:{(Port > 0 ? Port : 5000)}/v1/api";

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string h = host.Trim();
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip);
    }
}

/// <summary>Cliente HTTP compartido para IBKR Client Portal API (acepta TLS autofirmado solo en loopback local).</summary>
internal sealed class IbHttp : IDisposable
{
    private readonly IbSettings _s;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, long> _conids = new(StringComparer.OrdinalIgnoreCase);
    private string? _account;
    private DateTime _lastTickle = DateTime.MinValue;

    public IbHttp(IbSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        if (handler != null)
        {
            _http = new HttpClient(handler);
        }
        else
        {
            bool allowLocal = settings.AllowInsecureLocalTls && Uri.TryCreate(settings.EffectiveBase, UriKind.Absolute, out var u) && IbSettings.IsLoopbackHost(u.Host);
            var h = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
                    errors == SslPolicyErrors.None || allowLocal,
            };
            _http = new HttpClient(h);
        }

        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public IbSettings Settings => _s;

    public async Task<JsonDocument?> SendAsync(HttpMethod method, string relative, JsonNode? body, CancellationToken ct, bool allowNotFound = false)
    {
        using var req = new HttpRequestMessage(method, _s.EffectiveBase + relative);
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound) return null;
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException($"IBKR Client Portal no tiene sesión activa. Inicia sesión en https://{_s.Host}:{(_s.Port > 0 ? _s.Port : 5000)} desde tu navegador.");
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"IBKR respondió {(int)resp.StatusCode}: {text}");
        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
    }

    public async Task TickleIfDueAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastTickle < TimeSpan.FromSeconds(45)) return;
        _lastTickle = DateTime.UtcNow;
        try
        {
            using var _ = await SendAsync(HttpMethod.Post, "/tickle", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // el keepalive se reintenta en la siguiente vuelta
        }
    }

    public async Task<long> ResolveConidAsync(string symbol, CancellationToken ct)
    {
        string key = symbol.Trim().ToUpperInvariant();
        if (_conids.TryGetValue(key, out var cached) && cached > 0) return cached;
        using var doc = await SendAsync(HttpMethod.Get, $"/iserver/secdef/search?symbol={Uri.EscapeDataString(key)}", null, ct).ConfigureAwait(false);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"IBKR no encontró el contrato para {key}.");

        long fallback = 0;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            long cid = (long)RestJson.Dec(item, "conid");
            if (cid <= 0) continue;
            if (fallback == 0) fallback = cid;
            bool isStk = false;
            if (item.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
            {
                foreach (var sec in secs.EnumerateArray())
                    if (RestJson.Str(sec, "secType").Equals("STK", StringComparison.OrdinalIgnoreCase)) isStk = true;
            }

            if (isStk && RestJson.Str(item, "symbol").Equals(key, StringComparison.OrdinalIgnoreCase))
                return _conids[key] = cid;
        }

        if (fallback > 0) return _conids[key] = fallback;
        throw new InvalidOperationException($"IBKR no devolvió conid válido para {key}.");
    }

    public async Task<string> ResolveAccountAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_account)) return _account;
        if (!string.IsNullOrWhiteSpace(_s.AccountId)) return _account = _s.AccountId.Trim();
        using var doc = await SendAsync(HttpMethod.Get, "/iserver/accounts", null, ct).ConfigureAwait(false);
        if (doc != null)
        {
            string sel = RestJson.Str(doc.RootElement, "selectedAccount");
            if (sel.Length > 0) return _account = sel;
            if (doc.RootElement.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                string first = arr[0].GetString() ?? "";
                if (first.Length > 0) return _account = first;
            }
        }

        throw new InvalidOperationException("IBKR Client Portal no devolvió cuentas activas.");
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, "/iserver/auth/status", null, ct).ConfigureAwait(false);
            if (doc == null) return (false, "IBKR Client Portal devolvió una respuesta vacía.");
            bool auth = RestJson.Bool(doc.RootElement, "authenticated");
            if (!auth)
                return (false, $"IBKR Client Portal responde en {_s.Host}:{_s.Port}, pero falta iniciar sesión en el navegador.");
            string acc = await ResolveAccountAsync(ct).ConfigureAwait(false);
            string mode = _s.Paper ? "paper" : "REAL";
            return (true, $"IBKR Client Portal ({mode}) OK · cuenta {acc} autenticada.");
        }
        catch (Exception ex)
        {
            return (false, $"No se pudo conectar a IBKR Client Portal ({_s.EffectiveBase}): {ex.Message}");
        }
    }

    public static decimal ParseField(JsonElement obj, string field)
    {
        string raw = RestJson.Str(obj, field).Trim();
        if (raw.Length == 0) return 0m;
        int i = 0;
        while (i < raw.Length && !char.IsDigit(raw[i]) && raw[i] != '-' && raw[i] != '.') i++;
        return i < raw.Length && decimal.TryParse(raw[i..].Replace(",", ""), NumberStyles.Float, RestJson.Inv, out var v) ? v : 0m;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Feed de mercado de Interactive Brokers por Client Portal API (cotizaciones snapshot y velas históricas).</summary>
public sealed class IbClientPortalFeed : IMarketDataFeed, IKlineHistory
{
    public const string FeedId = "ibkr";
    private readonly IbHttp _api;
    private readonly string _id;
    private long _liveId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    public IbClientPortalFeed(IbSettings settings, string? feedId = null, HttpMessageHandler? handler = null)
    {
        _api = new IbHttp(settings, handler);
        _id = string.IsNullOrWhiteSpace(feedId) ? FeedId : feedId;
    }

    public string Id => _id;
    public string DisplayName => "Interactive Brokers";
    public bool SupportsHistory => true;
    public bool IsLive => true;
    public bool RecentTradesOnly => true;

    public Task<IReadOnlyList<Instrument>> GetInstrumentsAsync(CancellationToken ct)
    {
        IEnumerable<string> raw = _api.Settings.Symbols?.Count > 0 ? _api.Settings.Symbols : IbSettings.DefaultSymbols;
        var syms = raw
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => new Instrument
            {
                Symbol = s,
                FeedId = _id,
                Exchange = "IBKR",
                TickSize = 0.01m,
                VolumeStep = 1m,
                PointValue = 1m,
                BaseAsset = s,
                QuoteAsset = "USD",
                Description = $"{s} · Interactive Brokers",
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
        Task.FromResult<DateTime?>(DateTime.UtcNow.AddYears(-1));

    public async Task LoadKlinesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, int minutes, decimal endPrice,
        Func<IReadOnlyList<Kline>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        if (toUtc <= fromUtc) { progress?.Report(1); return; }
        long conid = await _api.ResolveConidAsync(instrument.Symbol, ct).ConfigureAwait(false);
        string bar = minutes >= 60 ? "1h" : minutes >= 15 ? "15min" : minutes >= 5 ? "5min" : "1min";
        double days = Math.Max(1, (toUtc - fromUtc).TotalDays + 1);
        string period = days <= 1 ? "1d" : days <= 7 ? "7d" : days <= 30 ? "1m" : days <= 90 ? "3m" : "1y";
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/iserver/marketdata/history?conid={conid}&period={period}&bar={bar}&outsideRth=true", null, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            long fromMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            long toMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            var list = new List<Kline>();
            foreach (var c in data.EnumerateArray())
            {
                long ms = (long)RestJson.Dec(c, "t");
                if (ms < fromMs || ms > toMs) continue;
                list.Add(new Kline(ms, RestJson.Dec(c, "o"), RestJson.Dec(c, "h"), RestJson.Dec(c, "l"), RestJson.Dec(c, "c"), Math.Max(0m, RestJson.Dec(c, "v")), 0m, false));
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
            long conid = 0;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (conid <= 0) conid = await _api.ResolveConidAsync(instrument.Symbol, ct).ConfigureAwait(false);
                    await _api.TickleIfDueAsync(ct).ConfigureAwait(false);
                    using var doc = await _api.SendAsync(HttpMethod.Get, $"/iserver/marketdata/snapshot?conids={conid}&fields=31,84,86,88,85", null, ct).ConfigureAwait(false);
                    if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        var r = doc.RootElement[0];
                        decimal last = IbHttp.ParseField(r, "31");
                        decimal bid = IbHttp.ParseField(r, "84");
                        decimal ask = IbHttp.ParseField(r, "86");
                        decimal bidSz = Math.Max(1m, IbHttp.ParseField(r, "88"));
                        decimal askSz = Math.Max(1m, IbHttp.ParseField(r, "85"));
                        decimal px = last > 0 ? last : (bid > 0 && ask > 0 ? (bid + ask) / 2m : Math.Max(bid, ask));
                        if (px > 0)
                        {
                            failures = 0;
                            live.SetChannel("precios", FeedStatus.Connected, null);
                            px = instrument.RoundPrice(px);
                            if (px != lastPx || bid != lastBid || ask != lastAsk)
                            {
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
                                    book.Set(BookSide.Bid, instrument.ToTicks(bid), bidSz);
                                    book.Set(BookSide.Ask, instrument.ToTicks(ask), askSz);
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

    public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct) => _api.TestAsync(ct);

    public void Dispose() => _api.Dispose();
}

/// <summary>Adaptador REST de trading de Interactive Brokers vía Client Portal API (con confirmación de avisos /iserver/reply).</summary>
public sealed class IbAccountClient : IRestBrokerAdapter
{
    private readonly IbHttp _api;

    public IbAccountClient(IbSettings settings, HttpMessageHandler? handler = null) =>
        _api = new IbHttp(settings, handler);

    public string BrokerTag => "IBKR";
    public bool IsReal => !_api.Settings.Paper;

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        await _api.TickleIfDueAsync(ct).ConfigureAwait(false);
        string acc = await _api.ResolveAccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/portfolio/{Uri.EscapeDataString(acc)}/summary", null, ct).ConfigureAwait(false);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        decimal Amt(string key) => doc.RootElement.TryGetProperty(key, out var o) ? RestJson.Dec(o, "amount") : 0m;
        return new BrokerWallet(Amt("netliquidation"), Amt("availablefunds"), 0m, Amt("totalcashvalue"));
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        string acc = await _api.ResolveAccountAsync(ct).ConfigureAwait(false);
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/portfolio/{Uri.EscapeDataString(acc)}/positions/0", null, ct).ConfigureAwait(false);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var p in doc.RootElement.EnumerateArray())
        {
            string ticker = RestJson.Str(p, "ticker");
            if (!ticker.Equals(symbol, StringComparison.OrdinalIgnoreCase) && !RestJson.Str(p, "contractDesc").Equals(symbol, StringComparison.OrdinalIgnoreCase)) continue;
            decimal qty = RestJson.Dec(p, "position");
            if (qty == 0) return null;
            decimal avg = RestJson.Dec(p, "avgPrice");
            if (avg <= 0) avg = RestJson.Dec(p, "avgCost");
            return new BrokerPosition(symbol, qty, avg, RestJson.Dec(p, "unrealizedPnl"));
        }

        return null;
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        using var doc = await _api.SendAsync(HttpMethod.Get, "/iserver/account/orders?filters=submitted,presubmitted", null, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (doc == null || !doc.RootElement.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in orders.EnumerateArray())
        {
            if (!RestJson.Str(o, "ticker").Equals(symbol, StringComparison.OrdinalIgnoreCase)) continue;
            string st = RestJson.Str(o, "status");
            if (st is not ("Submitted" or "PreSubmitted" or "PendingSubmit")) continue;
            string t = RestJson.Str(o, "orderType");
            var kind = t is "STP" or "STP LMT" ? OrderTypes.Stop : t == "LMT" ? OrderTypes.Limit : OrderTypes.Market;
            decimal px = RestJson.Dec(o, "price");
            decimal aux = RestJson.Dec(o, "auxPrice");
            decimal filled = RestJson.Dec(o, "filledQuantity");
            decimal total = RestJson.Dec(o, "totalSize");
            if (total <= 0) total = filled + RestJson.Dec(o, "remainingQuantity");
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "orderId"),
                RestJson.Str(o, "order_ref"),
                symbol,
                RestJson.Str(o, "side").Equals("BUY", StringComparison.OrdinalIgnoreCase),
                kind,
                kind == OrderTypes.Stop && aux > 0 ? aux : px,
                aux,
                total,
                filled,
                false));
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/iserver/account/order/status/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var r = doc.RootElement;
        string st = RestJson.Str(r, "order_status") switch
        {
            "Filled" => "Filled",
            "Cancelled" or "ApiCancelled" or "Inactive" => "Canceled",
            _ => "",
        };
        return new BrokerOrderResult(st, RestJson.Dec(r, "cum_fill"), RestJson.Dec(r, "average_price"));
    }

    private async Task<string> ConfirmRepliesAsync(JsonDocument? initial, CancellationToken ct)
    {
        var current = initial;
        try
        {
            for (int step = 0; step < 5 && current != null; step++)
            {
                if (current.RootElement.ValueKind != JsonValueKind.Array || current.RootElement.GetArrayLength() == 0)
                    break;
                var first = current.RootElement[0];
                string oid = RestJson.Str(first, "order_id");
                if (oid.Length > 0) return oid;
                string replyId = RestJson.Str(first, "id");
                if (replyId.Length == 0)
                {
                    string err = RestJson.Str(first, "error");
                    if (err.Length > 0) throw new InvalidOperationException($"IBKR rechazó la orden: {err}");
                    break;
                }

                var next = await _api.SendAsync(HttpMethod.Post, $"/iserver/reply/{Uri.EscapeDataString(replyId)}", new JsonObject { ["confirmed"] = true }, ct).ConfigureAwait(false);
                current.Dispose();
                current = next;
            }
        }
        finally
        {
            current?.Dispose();
        }

        return "";
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty,
        decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        string acc = await _api.ResolveAccountAsync(ct).ConfigureAwait(false);
        long conid = await _api.ResolveConidAsync(instrument.Symbol, ct).ConfigureAwait(false);
        var o = new JsonObject
        {
            ["acctId"] = acc,
            ["conid"] = conid,
            ["orderType"] = type == OrderTypes.Market ? "MKT" : type == OrderTypes.Stop ? "STP" : "LMT",
            ["side"] = dir == OrderDirections.Buy ? "BUY" : "SELL",
            ["quantity"] = qty,
            ["tif"] = type == OrderTypes.Market ? "DAY" : "GTC",
        };
        if (type == OrderTypes.Limit) o["price"] = price;
        else if (type == OrderTypes.Stop) o["auxPrice"] = price;
        if (!string.IsNullOrWhiteSpace(clientId)) o["cOID"] = clientId;

        var doc = await _api.SendAsync(HttpMethod.Post, $"/iserver/account/{Uri.EscapeDataString(acc)}/orders", new JsonObject { ["orders"] = new JsonArray(o) }, ct).ConfigureAwait(false);
        return await ConfirmRepliesAsync(doc, ct).ConfigureAwait(false);
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        string acc = await _api.ResolveAccountAsync(ct).ConfigureAwait(false);
        long conid = await _api.ResolveConidAsync(instrument.Symbol, ct).ConfigureAwait(false);
        var o = new JsonObject
        {
            ["acctId"] = acc,
            ["conid"] = conid,
            ["orderType"] = order.Type == OrderTypes.Stop ? "STP" : "LMT",
            ["side"] = order.Direction == OrderDirections.Buy ? "BUY" : "SELL",
            ["quantity"] = newQuantity,
            ["tif"] = "GTC",
        };
        if (order.Type == OrderTypes.Stop) o["auxPrice"] = newPrice;
        else o["price"] = newPrice;

        var doc = await _api.SendAsync(HttpMethod.Post, $"/iserver/account/{Uri.EscapeDataString(acc)}/order/{Uri.EscapeDataString(order.ExchangeOrderId)}", o, ct).ConfigureAwait(false);
        return await ConfirmRepliesAsync(doc, ct).ConfigureAwait(false);
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        string acc = await _api.ResolveAccountAsync(ct).ConfigureAwait(false);
        using var _ = await _api.SendAsync(HttpMethod.Delete, $"/iserver/account/{Uri.EscapeDataString(acc)}/order/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        var open = await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false);
        foreach (var o in open)
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct) => _api.TestAsync(ct);

    public void Dispose() => _api.Dispose();
}
