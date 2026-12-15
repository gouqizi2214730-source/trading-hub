using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.Exness;

/// <summary>Cómo se conecta KVP a una cuenta de Exness (MT5 / MT4).</summary>
public enum ExnessMode
{
    /// <summary>Puente local oficial de MetaTrader 5 (Windows, sin costo: kvp_mt5_bridge.py → terminal MT5).</summary>
    LocalMt5Bridge,

    /// <summary>MetaApi en la nube (funciona en Windows/macOS/Linux sin abrir MT5 local; soporta MT4 y MT5).</summary>
    MetaApi,
}

/// <summary>Configuración de conexión para Exness (MT5 local o MetaApi).</summary>
public sealed class ExnessSettings
{
    public const string DefaultBridgeUrl = "http://127.0.0.1:18555";
    public static readonly string[] MetaApiRegions = { "new-york", "london", "singapore", "vint-hill" };
    public static readonly string[] CommonServers =
    {
        "Exness-MT5Trial", "Exness-MT5Trial2", "Exness-MT5Trial3", "Exness-MT5Trial4", "Exness-MT5Trial5",
        "Exness-MT5Real", "Exness-MT5Real2", "Exness-MT5Real3", "Exness-MT5Real5", "Exness-MT5Real7", "Exness-MT5Real8",
        "Exness-MT5Real9", "Exness-MT5Real10", "Exness-MT5Real11", "Exness-MT5Real12",
    };

    public ExnessMode Mode { get; set; } = ExnessMode.LocalMt5Bridge;

    /// <summary>URL del puente local MT5 (o de tu VPS con kvp_mt5_bridge.py).</summary>
    public string BridgeUrl { get; set; } = DefaultBridgeUrl;

    /// <summary>Región de MetaApi (new-york, london, singapore, vint-hill).</summary>
    public string MetaApiRegion { get; set; } = "new-york";

    /// <summary>URL base propia para MetaApi (opcional / pruebas).</summary>
    public string? MetaApiBaseUrl { get; set; }

    /// <summary>ID de la cuenta aprovisionada en MetaApi (GUID).</summary>
    public string MetaApiAccountId { get; set; } = "";

    /// <summary>Token Bearer opcional del puente local o auth-token de MetaApi (guardado en el llavero).</summary>
    public string Token { get; set; } = "";

    /// <summary>Datos opcionales de inicio de sesión para lanzar el puente local MT5.</summary>
    public string Mt5Login { get; set; } = "";
    public string Mt5Server { get; set; } = "Exness-MT5Trial";

    public bool IsReal { get; set; }

    public string MetaApiBase => !string.IsNullOrWhiteSpace(MetaApiBaseUrl)
        ? MetaApiBaseUrl!.Trim().TrimEnd('/')
        : $"https://mt-client-api-v1.{(string.IsNullOrWhiteSpace(MetaApiRegion) ? "new-york" : MetaApiRegion.Trim())}.agiliumtrade.ai";

    public string MetaApiMarketDataBase => !string.IsNullOrWhiteSpace(MetaApiBaseUrl)
        ? MetaApiBaseUrl!.Trim().TrimEnd('/')
        : $"https://mt-market-data-client-api-v1.{(string.IsNullOrWhiteSpace(MetaApiRegion) ? "new-york" : MetaApiRegion.Trim())}.agiliumtrade.ai";

    public string EffectiveBridgeUrl => (string.IsNullOrWhiteSpace(BridgeUrl) ? DefaultBridgeUrl : BridgeUrl).Trim().TrimEnd('/');
}

/// <summary>Cliente HTTP compartido para Exness vía puente local MT5 o MetaApi REST.</summary>
internal sealed class ExnessHttp : IDisposable
{
    private readonly ExnessSettings _s;
    private readonly HttpClient _http;

    public ExnessHttp(ExnessSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public ExnessSettings Settings => _s;

    public string Url(string relative)
    {
        if (_s.Mode == ExnessMode.MetaApi)
        {
            if (string.IsNullOrWhiteSpace(_s.MetaApiAccountId))
                throw new InvalidOperationException("Falta el Account ID de MetaApi en Conexiones.");
            string host = relative.StartsWith("/historical-market-data/", StringComparison.Ordinal)
                ? _s.MetaApiMarketDataBase
                : _s.MetaApiBase;
            return $"{host}/users/current/accounts/{Uri.EscapeDataString(_s.MetaApiAccountId.Trim())}{relative}";
        }

        return _s.EffectiveBridgeUrl + relative;
    }

    public async Task<JsonDocument> SendAsync(HttpMethod method, string relative, JsonNode? body, CancellationToken ct)
    {
        if (_s.Mode == ExnessMode.MetaApi && string.IsNullOrWhiteSpace(_s.Token))
            throw new InvalidOperationException("Falta el auth-token de MetaApi en Conexiones.");

        using var req = new HttpRequestMessage(method, Url(relative));
        if (!string.IsNullOrWhiteSpace(_s.Token))
        {
            if (_s.Mode == ExnessMode.MetaApi) req.Headers.TryAddWithoutValidation("auth-token", _s.Token.Trim());
            else req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _s.Token.Trim());
        }

        if (body != null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text;
            try
            {
                using var err = JsonDocument.Parse(text);
                if (err.RootElement.TryGetProperty("error", out var e)) msg = e.GetString() ?? text;
                else if (err.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? text;
            }
            catch (JsonException) { }

            throw new InvalidOperationException($"Exness respondió {(int)resp.StatusCode}: {msg}");
        }

        return string.IsNullOrWhiteSpace(text) ? JsonDocument.Parse("{}") : JsonDocument.Parse(text);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Datos de mercado de Exness (forex, oro XAUUSD, petróleo, índices y cripto CFD) vía puente local oficial MT5
/// o MetaApi en la nube: instrumentos, cotizaciones bid/ask en vivo, ticks históricos y velas (1m/5m/15m).
/// </summary>
public sealed class ExnessFeed : IMarketDataFeed, IKlineHistory
{
    public const string FeedId = "exness";
    private readonly ExnessHttp _api;
    private readonly string _id;
    private long _liveId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly string[] PopularRoots =
    {
        "XAUUSD", "EURUSD", "GBPUSD", "USDJPY", "US30", "USTEC", "US500", "USOIL", "BTCUSD", "ETHUSD", "XAGUSD", "AUDUSD", "USDCAD", "DE30",
    };

    public ExnessFeed(ExnessSettings settings, string? feedId = null, HttpMessageHandler? handler = null)
    {
        _api = new ExnessHttp(settings, handler);
        _id = string.IsNullOrWhiteSpace(feedId) ? FeedId : feedId;
    }

    public string Id => _id;
    public string DisplayName => "Exness (MT5)";
    public bool SupportsHistory => true;
    public bool IsLive => true;

    private static int PopularRank(string symbol)
    {
        string upper = symbol.ToUpperInvariant().TrimEnd('M', 'C', 'R');
        int idx = Array.IndexOf(PopularRoots, upper);
        return idx >= 0 ? idx : 999;
    }

    public async Task<IReadOnlyList<Instrument>> GetInstrumentsAsync(CancellationToken ct)
    {
        using var doc = await _api.SendAsync(HttpMethod.Get, "/symbols", null, ct).ConfigureAwait(false);
        var list = new List<Instrument>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            foreach (var s in doc.RootElement.EnumerateArray())
            {
                string sym = RestJson.Str(s, "symbol");
                if (sym.Length == 0) continue;
                int digits = (int)RestJson.Dec(s, "digits");
                decimal tick = RestJson.Dec(s, "tickSize");
                if (tick <= 0) tick = RestJson.Dec(s, "point");
                if (tick <= 0) tick = RestJson.Pow10(-Math.Clamp(digits, 0, 6));
                decimal step = RestJson.Dec(s, "volumeStep");
                if (step <= 0) step = 0.01m;
                decimal contract = RestJson.Dec(s, "contractSize");
                list.Add(new Instrument
                {
                    Symbol = sym,
                    FeedId = _id,
                    Exchange = "Exness",
                    TickSize = tick / 1.0000000000000000000000000000m,
                    VolumeStep = step / 1.0000000000000000000000000000m,
                    PointValue = contract > 0 ? contract : 1m,
                    BaseAsset = RestJson.Str(s, "currencyBase"),
                    QuoteAsset = RestJson.Str(s, "currencyProfit"),
                    Description = RestJson.Str(s, "description"),
                });
            }
        }
        else
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string sym = el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : RestJson.Str(el, "symbol");
                if (sym.Length == 0) continue;
                list.Add(DefaultExnessInstrument(sym, _id));
            }
        }

        return list.OrderBy(i => PopularRank(i.Symbol)).ThenBy(i => i.Symbol, StringComparer.Ordinal).ToList();
    }

    internal static Instrument DefaultExnessInstrument(string sym, string feedId)
    {
        string u = sym.ToUpperInvariant().TrimEnd('M', 'C', 'R');
        decimal tick = u.Contains("JPY") ? 0.001m : u.StartsWith("XAU") || u.StartsWith("US") || u.StartsWith("DE") || u.StartsWith("BTC") ? 0.01m : 0.00001m;
        decimal pv = u.StartsWith("XAU") ? 100m : u.StartsWith("XAG") ? 5000m : u.StartsWith("USOIL") ? 1000m : u.Length == 6 && !u.StartsWith("BTC") && !u.StartsWith("ETH") && !u.StartsWith("US") ? 100_000m : 1m;
        return new Instrument
        {
            Symbol = sym,
            FeedId = feedId,
            Exchange = "Exness",
            TickSize = tick,
            VolumeStep = 0.01m,
            PointValue = pv,
            BaseAsset = u.Length >= 3 ? u[..3] : u,
            QuoteAsset = u.Length >= 6 ? u[3..6] : "USD",
            Description = $"{sym} · Exness CFD",
        };
    }

    public async Task LoadTradesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, long? fromId,
        Func<IReadOnlyList<Trade>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        if (toUtc <= fromUtc) { progress?.Report(1); return; }
        long fromMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        long toMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        decimal lastPx = 0m;
        var lastSide = TradeSide.Buy;

        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            using var doc = await _api.SendAsync(HttpMethod.Get,
                $"/ticks?symbol={Uri.EscapeDataString(instrument.Symbol)}&from={fromMs}&to={toMs}&limit=50000", null, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var batch = new List<Trade>();
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    long ms = (long)RestJson.Dec(t, "timeMs");
                    decimal bid = RestJson.Dec(t, "bid"), ask = RestJson.Dec(t, "ask"), last = RestJson.Dec(t, "last");
                    decimal px = last > 0 ? last : (bid > 0 && ask > 0 ? (bid + ask) / 2m : Math.Max(bid, ask));
                    if (px <= 0) continue;
                    px = instrument.RoundPrice(px);
                    decimal vol = RestJson.Dec(t, "volume");
                    if (vol <= 0) vol = 1m;
                    int flags = (int)RestJson.Dec(t, "flags");
                    var side = (flags & 32) != 0 ? TradeSide.Buy : (flags & 64) != 0 ? TradeSide.Sell : HistoryBuilder.TickRule(px, ref lastPx, ref lastSide);
                    batch.Add(new Trade(Interlocked.Increment(ref _liveId), DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, px, vol, side));
                }

                if (batch.Count > 0) onBatch(batch);
            }
        }
        else
        {
            string startIso = Uri.EscapeDataString(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Inv));
            using var doc = await _api.SendAsync(HttpMethod.Get,
                $"/historical-market-data/symbols/{Uri.EscapeDataString(instrument.Symbol)}/ticks?startTime={startIso}&limit=1000", null, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var batch = new List<Trade>();
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    var tm = RestJson.ParseUtc(RestJson.Str(t, "time"), DateTime.UtcNow);
                    if (tm > toUtc) break;
                    decimal bid = RestJson.Dec(t, "bid"), ask = RestJson.Dec(t, "ask");
                    decimal px = bid > 0 && ask > 0 ? (bid + ask) / 2m : Math.Max(bid, ask);
                    if (px <= 0) continue;
                    px = instrument.RoundPrice(px);
                    batch.Add(new Trade(Interlocked.Increment(ref _liveId), tm, px, 1m, HistoryBuilder.TickRule(px, ref lastPx, ref lastSide)));
                }

                if (batch.Count > 0) onBatch(batch);
            }
        }

        progress?.Report(1);
    }

    public Task<DateTime?> FirstAvailableAsync(Instrument instrument, CancellationToken ct) =>
        Task.FromResult<DateTime?>(DateTime.UtcNow.AddYears(-5));

    public async Task LoadKlinesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, int minutes, decimal endPrice,
        Func<IReadOnlyList<Kline>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        if (toUtc <= fromUtc) { progress?.Report(1); return; }
        string tf = minutes >= 60 ? "1h" : minutes >= 15 ? "15m" : minutes >= 5 ? "5m" : "1m";
        var list = new List<Kline>();

        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            long fromMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            long toMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            using var doc = await _api.SendAsync(HttpMethod.Get,
                $"/candles?symbol={Uri.EscapeDataString(instrument.Symbol)}&tf={tf}&from={fromMs}&to={toMs}", null, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in doc.RootElement.EnumerateArray())
                {
                    list.Add(new Kline(
                        (long)RestJson.Dec(c, "timeMs"),
                        RestJson.Dec(c, "open"),
                        RestJson.Dec(c, "high"),
                        RestJson.Dec(c, "low"),
                        RestJson.Dec(c, "close"),
                        Math.Max(1m, RestJson.Dec(c, "volume")),
                        0m,
                        false));
                }
            }
        }
        else
        {
            string endIso = Uri.EscapeDataString(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Inv));
            using var doc = await _api.SendAsync(HttpMethod.Get,
                $"/historical-market-data/symbols/{Uri.EscapeDataString(instrument.Symbol)}/timeframes/{tf}/candles?startTime={endIso}&limit=1000", null, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in doc.RootElement.EnumerateArray())
                {
                    var tm = RestJson.ParseUtc(RestJson.Str(c, "time"), DateTime.MinValue);
                    if (tm < fromUtc || tm > toUtc) continue;
                    long ms = new DateTimeOffset(tm, TimeSpan.Zero).ToUnixTimeMilliseconds();
                    list.Add(new Kline(
                        ms,
                        RestJson.Dec(c, "open"),
                        RestJson.Dec(c, "high"),
                        RestJson.Dec(c, "low"),
                        RestJson.Dec(c, "close"),
                        Math.Max(1m, RestJson.Dec(c, "tickVolume") is > 0 and var tv ? tv : RestJson.Dec(c, "volume")),
                        0m,
                        false));
                }

                list.Sort((a, b) => a.OpenTimeMs.CompareTo(b.OpenTimeMs));
            }
        }

        if (list.Count > 0) onBatch(list);
        progress?.Report(1);
    }

    public IDisposable Subscribe(Instrument instrument, IMarketDataSink sink) =>
        LiveSubscription.Start(instrument, sink, async (live, ct) =>
        {
            var book = new OrderBookBuilder();
            decimal lastBid = 0m, lastAsk = 0m, lastMid = 0m;
            long lastMs = 0;
            var lastSide = TradeSide.Buy;
            int failures = 0;
            TimeSpan interval = _api.Settings.Mode == ExnessMode.LocalMt5Bridge ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromMilliseconds(900);
            string rel = _api.Settings.Mode == ExnessMode.LocalMt5Bridge
                ? $"/quote?symbol={Uri.EscapeDataString(instrument.Symbol)}"
                : $"/symbols/{Uri.EscapeDataString(instrument.Symbol)}/current-price?keepSubscription=true";

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var doc = await _api.SendAsync(HttpMethod.Get, rel, null, ct).ConfigureAwait(false);
                    var r = doc.RootElement;
                    decimal bid = RestJson.Dec(r, "bid"), ask = RestJson.Dec(r, "ask");
                    long ms = _api.Settings.Mode == ExnessMode.LocalMt5Bridge
                        ? (long)RestJson.Dec(r, "timeMs")
                        : new DateTimeOffset(RestJson.ParseUtc(RestJson.Str(r, "time"), DateTime.UtcNow), TimeSpan.Zero).ToUnixTimeMilliseconds();
                    if (bid > 0 && ask > 0)
                    {
                        failures = 0;
                        live.SetChannel("precios", FeedStatus.Connected, null);
                        if (bid != lastBid || ask != lastAsk || ms != lastMs)
                        {
                            lastBid = bid;
                            lastAsk = ask;
                            lastMs = ms;
                            var tm = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : DateTime.UtcNow;
                            decimal mid = instrument.RoundPrice((bid + ask) / 2m);
                            var side = HistoryBuilder.TickRule(mid, ref lastMid, ref lastSide);
                            sink.OnTrades(instrument, new[] { new Trade(Interlocked.Increment(ref _liveId), tm, mid, 1m, side) });
                            book.Clear();
                            book.Set(BookSide.Bid, instrument.ToTicks(bid), 1m);
                            book.Set(BookSide.Ask, instrument.ToTicks(ask), 1m);
                            sink.OnDepth(instrument, book.BuildUpdate(tm, 2, true));
                        }
                    }

                    await Task.Delay(interval, ct).ConfigureAwait(false);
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

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        using var client = new ExnessAccountClient(_api.Settings);
        return await client.TestAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => _api.Dispose();
}

/// <summary>Adaptador REST de trading para Exness (MT5 local o MetaApi en la nube).</summary>
public sealed class ExnessAccountClient : IRestBrokerAdapter
{
    private readonly ExnessHttp _api;

    public ExnessAccountClient(ExnessSettings settings, HttpMessageHandler? handler = null) =>
        _api = new ExnessHttp(settings, handler);

    public string BrokerTag => "Exness";
    public bool IsReal => _api.Settings.IsReal;

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        string rel = _api.Settings.Mode == ExnessMode.LocalMt5Bridge ? "/account" : "/account-information";
        using var doc = await _api.SendAsync(HttpMethod.Get, rel, null, ct).ConfigureAwait(false);
        var r = doc.RootElement;
        decimal eq = RestJson.Dec(r, "equity");
        decimal bal = RestJson.Dec(r, "balance");
        decimal avail = RestJson.Dec(r, "marginFree") is > 0 and var mf ? mf : RestJson.Dec(r, "freeMargin");
        decimal pnl = RestJson.Dec(r, "profit");
        if (pnl == 0 && eq > 0 && bal > 0) pnl = eq - bal;
        return new BrokerWallet(eq > 0 ? eq : bal, avail > 0 ? avail : bal, pnl, bal);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        string rel = _api.Settings.Mode == ExnessMode.LocalMt5Bridge
            ? $"/positions?symbol={Uri.EscapeDataString(symbol)}"
            : "/positions";
        using var doc = await _api.SendAsync(HttpMethod.Get, rel, null, ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            foreach (var p in doc.RootElement.EnumerateArray())
            {
                if (!string.Equals(RestJson.Str(p, "symbol"), symbol, StringComparison.OrdinalIgnoreCase)) continue;
                return new BrokerPosition(symbol, RestJson.Dec(p, "size"), RestJson.Dec(p, "avgPrice"), RestJson.Dec(p, "profit"));
            }

            return null;
        }

        decimal net = 0m, absVol = 0m, notional = 0m, profit = 0m;
        foreach (var p in doc.RootElement.EnumerateArray())
        {
            if (!string.Equals(RestJson.Str(p, "symbol"), symbol, StringComparison.OrdinalIgnoreCase)) continue;
            decimal vol = RestJson.Dec(p, "volume");
            bool buy = RestJson.Str(p, "type").Contains("BUY", StringComparison.OrdinalIgnoreCase);
            net += buy ? vol : -vol;
            absVol += vol;
            notional += RestJson.Dec(p, "openPrice") * vol;
            profit += RestJson.Dec(p, "profit") + RestJson.Dec(p, "swap");
        }

        return absVol > 0 && net != 0 ? new BrokerPosition(symbol, net, notional / absVol, profit) : null;
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        string rel = _api.Settings.Mode == ExnessMode.LocalMt5Bridge
            ? $"/orders?symbol={Uri.EscapeDataString(symbol)}"
            : "/orders";
        using var doc = await _api.SendAsync(HttpMethod.Get, rel, null, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var o in doc.RootElement.EnumerateArray())
        {
            string sym = RestJson.Str(o, "symbol");
            if (!string.Equals(sym, symbol, StringComparison.OrdinalIgnoreCase)) continue;
            if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
            {
                bool buy = RestJson.Bool(o, "buy");
                var kind = RestJson.Str(o, "type") == "stop" ? OrderTypes.Stop : OrderTypes.Limit;
                decimal px = RestJson.Dec(o, "price");
                list.Add(new BrokerOpenOrder(RestJson.Str(o, "orderId"), RestJson.Str(o, "comment"), sym, buy, kind, px, px, RestJson.Dec(o, "volume"), RestJson.Dec(o, "filled"), false));
            }
            else
            {
                string type = RestJson.Str(o, "type").ToUpperInvariant();
                bool buy = type.Contains("BUY");
                var kind = type.Contains("STOP") ? OrderTypes.Stop : OrderTypes.Limit;
                decimal px = RestJson.Dec(o, "openPrice");
                decimal vol = RestJson.Dec(o, "volume");
                decimal cur = RestJson.Dec(o, "currentVolume");
                list.Add(new BrokerOpenOrder(RestJson.Str(o, "id"), RestJson.Str(o, "clientId"), sym, buy, kind, px, px, vol, Math.Max(0m, vol - (cur > 0 ? cur : vol)), false));
            }
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        if (_api.Settings.Mode != ExnessMode.LocalMt5Bridge) return null;
        using var doc = await _api.SendAsync(HttpMethod.Get, $"/order/{Uri.EscapeDataString(orderId)}", null, ct).ConfigureAwait(false);
        var r = doc.RootElement;
        return new BrokerOrderResult(RestJson.Str(r, "status"), RestJson.Dec(r, "filled"), RestJson.Dec(r, "avgPrice"));
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        bool buy = dir == OrderDirections.Buy;
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            var body = new JsonObject
            {
                ["symbol"] = instrument.Symbol,
                ["side"] = buy ? "buy" : "sell",
                ["type"] = type == OrderTypes.Market ? "market" : type == OrderTypes.Stop ? "stop" : "limit",
                ["volume"] = qty,
                ["price"] = type == OrderTypes.Market ? 0 : price,
                ["comment"] = clientId.Length > 31 ? clientId[..31] : clientId,
                ["reduceOnly"] = reduceOnly,
            };
            using var doc = await _api.SendAsync(HttpMethod.Post, "/order", body, ct).ConfigureAwait(false);
            return RestJson.Str(doc.RootElement, "orderId");
        }

        string action = type switch
        {
            OrderTypes.Market => buy ? "ORDER_TYPE_BUY" : "ORDER_TYPE_SELL",
            OrderTypes.Stop => buy ? "ORDER_TYPE_BUY_STOP" : "ORDER_TYPE_SELL_STOP",
            _ => buy ? "ORDER_TYPE_BUY_LIMIT" : "ORDER_TYPE_SELL_LIMIT",
        };
        var maBody = new JsonObject
        {
            ["actionType"] = action,
            ["symbol"] = instrument.Symbol,
            ["volume"] = qty,
        };
        if (type != OrderTypes.Market) maBody["openPrice"] = price;
        if (!string.IsNullOrEmpty(clientId)) maBody["clientId"] = clientId.Length > 26 ? clientId[..26] : clientId;
        using var maDoc = await _api.SendAsync(HttpMethod.Post, "/trade", maBody, ct).ConfigureAwait(false);
        return RestJson.Str(maDoc.RootElement, "orderId") is { Length: > 0 } oid ? oid : RestJson.Str(maDoc.RootElement, "positionId");
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            var body = new JsonObject { ["price"] = newPrice, ["volume"] = newQuantity };
            using var doc = await _api.SendAsync(HttpMethod.Put, $"/order/{Uri.EscapeDataString(order.ExchangeOrderId)}", body, ct).ConfigureAwait(false);
            return RestJson.Str(doc.RootElement, "orderId");
        }

        if (quantityChanged)
        {
            await CancelOrderAsync(instrument.Symbol, order.ExchangeOrderId, ct).ConfigureAwait(false);
            return await PlaceOrderAsync(instrument, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, "", 0m, ct).ConfigureAwait(false);
        }

        var maBody = new JsonObject
        {
            ["actionType"] = "ORDER_MODIFY",
            ["orderId"] = order.ExchangeOrderId,
            ["openPrice"] = newPrice,
        };
        using var _ = await _api.SendAsync(HttpMethod.Post, "/trade", maBody, ct).ConfigureAwait(false);
        return order.ExchangeOrderId;
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            using var _ = await _api.SendAsync(HttpMethod.Delete, $"/order/{Uri.EscapeDataString(orderId)}", null, ct).ConfigureAwait(false);
            return;
        }

        var body = new JsonObject { ["actionType"] = "ORDER_CANCEL", ["orderId"] = orderId };
        using var __ = await _api.SendAsync(HttpMethod.Post, "/trade", body, ct).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            using var _ = await _api.SendAsync(HttpMethod.Delete, $"/orders?symbol={Uri.EscapeDataString(symbol)}", null, ct).ConfigureAwait(false);
            return;
        }

        foreach (var o in await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false))
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct)
    {
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            using var _ = await _api.SendAsync(HttpMethod.Post, $"/close?symbol={Uri.EscapeDataString(instrument.Symbol)}", new JsonObject(), ct).ConfigureAwait(false);
            return true;
        }

        var body = new JsonObject { ["actionType"] = "POSITIONS_CLOSE_SYMBOL", ["symbol"] = instrument.Symbol };
        using var __ = await _api.SendAsync(HttpMethod.Post, "/trade", body, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        if (_api.Settings.Mode == ExnessMode.LocalMt5Bridge)
        {
            using var doc = await _api.SendAsync(HttpMethod.Get, "/health", null, ct).ConfigureAwait(false);
            var r = doc.RootElement;
            return (true, $"Exness MT5 OK · cuenta {RestJson.Str(r, "login")} ({RestJson.Str(r, "server")}, {RestJson.Str(r, "tradeMode")}) · saldo {RestJson.Dec(r, "balance"):0.00} {RestJson.Str(r, "currency")}");
        }

        using var ma = await _api.SendAsync(HttpMethod.Get, "/account-information", null, ct).ConfigureAwait(false);
        var m = ma.RootElement;
        return (true, $"MetaApi OK · {RestJson.Str(m, "broker")} ({RestJson.Str(m, "server")}) · cuenta {RestJson.Str(m, "login")} · saldo {RestJson.Dec(m, "balance"):0.00} {RestJson.Str(m, "currency")}");
    }

    public void Dispose() => _api.Dispose();
}
