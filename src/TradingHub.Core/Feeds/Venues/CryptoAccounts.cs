using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.Venues;

// ============================================================================ OKX v5 Trading

public sealed class OkxAccountSettings
{
    public bool Spot { get; set; }
    public bool Demo { get; set; } = true;
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string Passphrase { get; set; } = "";
    public string? BaseUrl { get; set; }

    public bool HasKeys => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret) && !string.IsNullOrWhiteSpace(Passphrase);
    public string RestBase => (string.IsNullOrWhiteSpace(BaseUrl) ? "https://www.okx.com" : BaseUrl!).Trim().TrimEnd('/');
}

/// <summary>Cliente REST privado de OKX v5 (SWAP lineal y SPOT, con soporte de cuenta demo vía x-simulated-trading: 1).</summary>
public sealed class OkxAccountClient : IRestBrokerAdapter
{
    private readonly OkxAccountSettings _s;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, decimal> _ctVal = new(StringComparer.OrdinalIgnoreCase);

    public OkxAccountClient(OkxAccountSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public string BrokerTag => "OKX";
    public bool IsReal => !_s.Demo;
    private string TdMode => _s.Spot ? "cash" : "cross";
    private string InstType => _s.Spot ? "SPOT" : "SWAP";

    public static string Sign(string secret, string isoTimestamp, string method, string requestPath, string body) =>
        RestJson.HmacSha256Base64(secret, $"{isoTimestamp}{method.ToUpperInvariant()}{requestPath}{body}");

    private async Task<decimal> ContractSizeAsync(string instId, CancellationToken ct)
    {
        if (_s.Spot) return 1m;
        if (_ctVal.TryGetValue(instId, out var cached) && cached > 0) return cached;
        using var resp = await _http.GetAsync($"{_s.RestBase}/api/v5/public/instruments?instType=SWAP&instId={Uri.EscapeDataString(instId)}", ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
        {
            decimal v = RestJson.Dec(data[0], "ctVal");
            if (v > 0) return _ctVal[instId] = v;
        }

        return 1m;
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string requestPath, JsonNode? body, CancellationToken ct)
    {
        if (!_s.HasKeys) throw new InvalidOperationException("Faltan API key, secret o passphrase de OKX en Conexiones.");
        string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string json = body?.ToJsonString() ?? "";
        using var req = new HttpRequestMessage(method, _s.RestBase + requestPath);
        req.Headers.Add("OK-ACCESS-KEY", _s.ApiKey.Trim());
        req.Headers.Add("OK-ACCESS-SIGN", Sign(_s.ApiSecret.Trim(), ts, method.Method, requestPath, json));
        req.Headers.Add("OK-ACCESS-TIMESTAMP", ts);
        req.Headers.Add("OK-ACCESS-PASSPHRASE", _s.Passphrase.Trim());
        if (_s.Demo) req.Headers.Add("x-simulated-trading", "1");
        if (method != HttpMethod.Get) req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        string code = RestJson.Str(root, "code");
        if (!resp.IsSuccessStatusCode || (code.Length > 0 && code != "0"))
        {
            string msg = RestJson.Str(root, "msg");
            if (root.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                string smsg = RestJson.Str(arr[0], "sMsg");
                if (smsg.Length > 0) msg = smsg;
            }

            throw new InvalidOperationException($"OKX ({code}): {msg}");
        }

        return root.TryGetProperty("data", out var d) ? d.Clone() : default;
    }

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, "/api/v5/account/balance?ccy=USDT", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
        var a = data[0];
        decimal eq = RestJson.Dec(a, "totalEq");
        decimal avail = RestJson.Dec(a, "availEq");
        decimal upl = 0m;
        if (a.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array && details.GetArrayLength() > 0)
        {
            var u = details[0];
            if (eq <= 0) eq = RestJson.Dec(u, "eq");
            if (avail <= 0) avail = RestJson.Dec(u, "availBal");
            upl = RestJson.Dec(u, "upl");
        }

        return new BrokerWallet(eq, avail, upl, eq - upl);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        if (_s.Spot) return null;
        var data = await SendAsync(HttpMethod.Get, $"/api/v5/account/positions?instId={Uri.EscapeDataString(symbol)}", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
        decimal mult = await ContractSizeAsync(symbol, ct).ConfigureAwait(false);
        decimal net = 0m, avg = 0m, upl = 0m;
        foreach (var p in data.EnumerateArray())
        {
            decimal sz = RestJson.Dec(p, "pos") * mult;
            string side = RestJson.Str(p, "posSide");
            if (side == "short") sz = -Math.Abs(sz);
            else if (side == "long") sz = Math.Abs(sz);
            if (sz == 0) continue;
            net += sz;
            avg = RestJson.Dec(p, "avgPx");
            upl += RestJson.Dec(p, "upl");
        }

        return net != 0 ? new BrokerPosition(symbol, net, avg, upl) : null;
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, $"/api/v5/trade/orders-pending?instType={InstType}&instId={Uri.EscapeDataString(symbol)}", null, ct).ConfigureAwait(false);
        decimal mult = await ContractSizeAsync(symbol, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in data.EnumerateArray())
            {
                decimal px = RestJson.Dec(o, "px");
                list.Add(new BrokerOpenOrder(
                    RestJson.Str(o, "ordId"),
                    RestJson.Str(o, "clOrdId"),
                    symbol,
                    RestJson.Str(o, "side") == "buy",
                    RestJson.Str(o, "ordType") == "market" ? OrderTypes.Market : OrderTypes.Limit,
                    px, px,
                    RestJson.Dec(o, "sz") * mult,
                    RestJson.Dec(o, "accFillSz") * mult,
                    RestJson.Bool(o, "reduceOnly")));
            }
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, $"/api/v5/trade/order?instId={Uri.EscapeDataString(symbol)}&ordId={Uri.EscapeDataString(orderId)}", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
        var o = data[0];
        decimal mult = await ContractSizeAsync(symbol, ct).ConfigureAwait(false);
        string st = RestJson.Str(o, "state") switch
        {
            "filled" => "Filled",
            "canceled" or "mmp_canceled" => "Canceled",
            _ => "",
        };
        return new BrokerOrderResult(st, RestJson.Dec(o, "accFillSz") * mult, RestJson.Dec(o, "avgPx"));
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        decimal mult = await ContractSizeAsync(instrument.Symbol, ct).ConfigureAwait(false);
        decimal sz = mult > 0 ? qty / mult : qty;
        string side = dir == OrderDirections.Buy ? "buy" : "sell";

        if (type == OrderTypes.Stop)
        {
            var algo = new JsonObject
            {
                ["instId"] = instrument.Symbol,
                ["tdMode"] = TdMode,
                ["side"] = side,
                ["ordType"] = "conditional",
                ["sz"] = RestJson.Fmt(sz),
                ["slTriggerPx"] = RestJson.Fmt(price),
                ["slOrdPx"] = "-1",
            };
            if (!_s.Spot && reduceOnly) algo["reduceOnly"] = true;
            var res = await SendAsync(HttpMethod.Post, "/api/v5/trade/order-algo", algo, ct).ConfigureAwait(false);
            return res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0 ? "algo:" + RestJson.Str(res[0], "algoId") : "";
        }

        var body = new JsonObject
        {
            ["instId"] = instrument.Symbol,
            ["tdMode"] = TdMode,
            ["side"] = side,
            ["ordType"] = type == OrderTypes.Market ? "market" : "limit",
            ["sz"] = RestJson.Fmt(sz),
        };
        if (type == OrderTypes.Limit) body["px"] = RestJson.Fmt(price);
        if (_s.Spot && type == OrderTypes.Market) body["tgtCcy"] = "base_ccy";
        if (!_s.Spot && reduceOnly) body["reduceOnly"] = true;
        if (!string.IsNullOrEmpty(clientId)) body["clOrdId"] = clientId.Length > 32 ? clientId[..32] : clientId;
        var data = await SendAsync(HttpMethod.Post, "/api/v5/trade/order", body, ct).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 ? RestJson.Str(data[0], "ordId") : "";
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        if (order.ExchangeOrderId.StartsWith("algo:", StringComparison.Ordinal))
        {
            await CancelOrderAsync(instrument.Symbol, order.ExchangeOrderId, ct).ConfigureAwait(false);
            return await PlaceOrderAsync(instrument, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, "", 0m, ct).ConfigureAwait(false);
        }

        decimal mult = await ContractSizeAsync(instrument.Symbol, ct).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["instId"] = instrument.Symbol,
            ["ordId"] = order.ExchangeOrderId,
            ["newPx"] = RestJson.Fmt(newPrice),
        };
        if (quantityChanged) body["newSz"] = RestJson.Fmt(mult > 0 ? newQuantity / mult : newQuantity);
        await SendAsync(HttpMethod.Post, "/api/v5/trade/amend-order", body, ct).ConfigureAwait(false);
        return order.ExchangeOrderId;
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        if (orderId.StartsWith("algo:", StringComparison.Ordinal))
        {
            var arr = new JsonArray { new JsonObject { ["instId"] = symbol, ["algoId"] = orderId[5..] } };
            await SendAsync(HttpMethod.Post, "/api/v5/trade/cancel-algos", arr, ct).ConfigureAwait(false);
            return;
        }

        await SendAsync(HttpMethod.Post, "/api/v5/trade/cancel-order", new JsonObject { ["instId"] = symbol, ["ordId"] = orderId }, ct).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        foreach (var o in await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false))
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct)
    {
        if (_s.Spot) return false;
        await SendAsync(HttpMethod.Post, "/api/v5/trade/close-position", new JsonObject
        {
            ["instId"] = instrument.Symbol,
            ["mgnMode"] = TdMode,
        }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        if (!_s.HasKeys) return (true, "Datos públicos OK. Sin API key / passphrase: solo lectura.");
        var w = await GetWalletAsync(ct).ConfigureAwait(false);
        return (true, $"OKX {(_s.Demo ? "(demo)" : "REAL")} OK · patrimonio {w?.Equity ?? 0:0.00} USDT.");
    }

    public void Dispose() => _http.Dispose();
}

// ============================================================================ Bitget v2 Trading

public sealed class BitgetAccountSettings
{
    public bool Spot { get; set; }
    public bool Demo { get; set; } = true;
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string Passphrase { get; set; } = "";
    public string? BaseUrl { get; set; }

    public bool HasKeys => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret) && !string.IsNullOrWhiteSpace(Passphrase);
    public string RestBase => (string.IsNullOrWhiteSpace(BaseUrl) ? "https://api.bitget.com" : BaseUrl!).Trim().TrimEnd('/');
}

/// <summary>Cliente REST privado de Bitget v2 (USDT-FUTURES y SPOT).</summary>
public sealed class BitgetAccountClient : IRestBrokerAdapter
{
    private readonly BitgetAccountSettings _s;
    private readonly HttpClient _http;

    public BitgetAccountClient(BitgetAccountSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public string BrokerTag => "Bitget";
    public bool IsReal => !_s.Demo;
    private string ProductType => _s.Demo ? "SUSDT-FUTURES" : "USDT-FUTURES";
    private string MarginCoin => _s.Demo ? "SUSDT" : "USDT";

    public static string Sign(string secret, string timestampMs, string method, string pathWithQuery, string body) =>
        RestJson.HmacSha256Base64(secret, $"{timestampMs}{method.ToUpperInvariant()}{pathWithQuery}{body}");

    private async Task<JsonElement> SendAsync(HttpMethod method, string pathWithQuery, JsonNode? body, CancellationToken ct)
    {
        if (!_s.HasKeys) throw new InvalidOperationException("Faltan API key, secret o passphrase de Bitget en Conexiones.");
        string ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string json = body?.ToJsonString() ?? "";
        using var req = new HttpRequestMessage(method, _s.RestBase + pathWithQuery);
        req.Headers.Add("ACCESS-KEY", _s.ApiKey.Trim());
        req.Headers.Add("ACCESS-SIGN", Sign(_s.ApiSecret.Trim(), ts, method.Method, pathWithQuery, json));
        req.Headers.Add("ACCESS-TIMESTAMP", ts);
        req.Headers.Add("ACCESS-PASSPHRASE", _s.Passphrase.Trim());
        req.Headers.Add("locale", "en-US");
        if (_s.Demo) req.Headers.Add("paptrading", "1");
        if (method != HttpMethod.Get) req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        string code = RestJson.Str(root, "code");
        if (!resp.IsSuccessStatusCode || (code.Length > 0 && code != "00000"))
            throw new InvalidOperationException($"Bitget ({code}): {RestJson.Str(root, "msg")}");
        return root.TryGetProperty("data", out var d) ? d.Clone() : default;
    }

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        if (_s.Spot)
        {
            var d = await SendAsync(HttpMethod.Get, "/api/v2/spot/account/assets?coin=USDT", null, ct).ConfigureAwait(false);
            if (d.ValueKind != JsonValueKind.Array || d.GetArrayLength() == 0) return null;
            decimal avail = RestJson.Dec(d[0], "available"), locked = RestJson.Dec(d[0], "locked");
            return new BrokerWallet(avail + locked, avail, 0m, avail + locked);
        }

        var data = await SendAsync(HttpMethod.Get, $"/api/v2/mix/account/accounts?productType={ProductType}", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
        var a = data[0];
        decimal eq = RestJson.Dec(a, "accountEquity") is > 0 and var ae ? ae : RestJson.Dec(a, "usdtEquity");
        decimal availF = RestJson.Dec(a, "available");
        decimal upl = RestJson.Dec(a, "unrealizedPL");
        return new BrokerWallet(eq, availF, upl, eq - upl);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        if (_s.Spot) return null;
        var data = await SendAsync(HttpMethod.Get, $"/api/v2/mix/position/single-position?productType={ProductType}&symbol={Uri.EscapeDataString(symbol)}&marginCoin={MarginCoin}", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
        decimal net = 0m, avg = 0m, upl = 0m;
        foreach (var p in data.EnumerateArray())
        {
            decimal total = RestJson.Dec(p, "total");
            if (total == 0) continue;
            bool isShort = RestJson.Str(p, "holdSide") == "short";
            net += isShort ? -total : total;
            avg = RestJson.Dec(p, "openPriceAvg");
            upl += RestJson.Dec(p, "unrealizedPL");
        }

        return net != 0 ? new BrokerPosition(symbol, net, avg, upl) : null;
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        var list = new List<BrokerOpenOrder>();
        string path = _s.Spot
            ? $"/api/v2/spot/trade/unfilled-orders?symbol={Uri.EscapeDataString(symbol)}"
            : $"/api/v2/mix/order/orders-pending?productType={ProductType}&symbol={Uri.EscapeDataString(symbol)}";
        var data = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        var arr = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("entrustedList", out var el) ? el : data;
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in arr.EnumerateArray())
        {
            decimal px = RestJson.Dec(o, "price");
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "orderId"),
                RestJson.Str(o, "clientOid"),
                symbol,
                RestJson.Str(o, "side") == "buy",
                RestJson.Str(o, "orderType") == "market" ? OrderTypes.Market : OrderTypes.Limit,
                px, px,
                RestJson.Dec(o, "size"),
                RestJson.Dec(o, "baseVolume"),
                RestJson.Bool(o, "reduceOnly")));
        }

        return list;
    }

    public Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct) =>
        Task.FromResult<BrokerOrderResult?>(null);

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        string side = dir == OrderDirections.Buy ? "buy" : "sell";
        if (_s.Spot)
        {
            var sb = new JsonObject
            {
                ["symbol"] = instrument.Symbol,
                ["side"] = side,
                ["orderType"] = type == OrderTypes.Market ? "market" : "limit",
                ["force"] = "gtc",
                ["size"] = RestJson.Fmt(qty),
            };
            if (type != OrderTypes.Market) sb["price"] = RestJson.Fmt(price);
            if (!string.IsNullOrEmpty(clientId)) sb["clientOid"] = clientId;
            var sr = await SendAsync(HttpMethod.Post, "/api/v2/spot/trade/place-order", sb, ct).ConfigureAwait(false);
            return RestJson.Str(sr, "orderId");
        }

        if (type == OrderTypes.Stop)
        {
            var pb = new JsonObject
            {
                ["planType"] = "normal_plan",
                ["symbol"] = instrument.Symbol,
                ["productType"] = ProductType,
                ["marginMode"] = "crossed",
                ["marginCoin"] = MarginCoin,
                ["size"] = RestJson.Fmt(qty),
                ["triggerPrice"] = RestJson.Fmt(price),
                ["triggerType"] = "mark_price",
                ["side"] = side,
                ["orderType"] = "market",
            };
            if (reduceOnly) pb["reduceOnly"] = "YES";
            var pr = await SendAsync(HttpMethod.Post, "/api/v2/mix/order/place-plan-order", pb, ct).ConfigureAwait(false);
            return "plan:" + RestJson.Str(pr, "orderId");
        }

        var body = new JsonObject
        {
            ["symbol"] = instrument.Symbol,
            ["productType"] = ProductType,
            ["marginMode"] = "crossed",
            ["marginCoin"] = MarginCoin,
            ["size"] = RestJson.Fmt(qty),
            ["side"] = side,
            ["orderType"] = type == OrderTypes.Market ? "market" : "limit",
            ["force"] = "gtc",
        };
        if (type == OrderTypes.Limit) body["price"] = RestJson.Fmt(price);
        if (reduceOnly) body["reduceOnly"] = "YES";
        if (!string.IsNullOrEmpty(clientId)) body["clientOid"] = clientId;
        var res = await SendAsync(HttpMethod.Post, "/api/v2/mix/order/place-order", body, ct).ConfigureAwait(false);
        return RestJson.Str(res, "orderId");
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        if (!_s.Spot && !order.ExchangeOrderId.StartsWith("plan:", StringComparison.Ordinal))
        {
            var body = new JsonObject
            {
                ["orderId"] = order.ExchangeOrderId,
                ["symbol"] = instrument.Symbol,
                ["productType"] = ProductType,
                ["marginCoin"] = MarginCoin,
                ["newSize"] = RestJson.Fmt(newQuantity),
                ["newPrice"] = RestJson.Fmt(newPrice),
                ["newClientOid"] = $"kvpm{order.Id}t{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 100_000_000}",
            };
            var res = await SendAsync(HttpMethod.Post, "/api/v2/mix/order/modify-order", body, ct).ConfigureAwait(false);
            return RestJson.Str(res, "orderId") is { Length: > 0 } nid ? nid : order.ExchangeOrderId;
        }

        await CancelOrderAsync(instrument.Symbol, order.ExchangeOrderId, ct).ConfigureAwait(false);
        return await PlaceOrderAsync(instrument, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, "", 0m, ct).ConfigureAwait(false);
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        if (_s.Spot)
        {
            await SendAsync(HttpMethod.Post, "/api/v2/spot/trade/cancel-order", new JsonObject { ["symbol"] = symbol, ["orderId"] = orderId }, ct).ConfigureAwait(false);
            return;
        }

        if (orderId.StartsWith("plan:", StringComparison.Ordinal))
        {
            await SendAsync(HttpMethod.Post, "/api/v2/mix/order/cancel-plan-order", new JsonObject
            {
                ["orderId"] = orderId[5..],
                ["symbol"] = symbol,
                ["productType"] = ProductType,
                ["marginCoin"] = MarginCoin,
                ["planType"] = "normal_plan",
            }, ct).ConfigureAwait(false);
            return;
        }

        await SendAsync(HttpMethod.Post, "/api/v2/mix/order/cancel-order", new JsonObject
        {
            ["orderId"] = orderId,
            ["symbol"] = symbol,
            ["productType"] = ProductType,
            ["marginCoin"] = MarginCoin,
        }, ct).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        if (_s.Spot)
        {
            await SendAsync(HttpMethod.Post, "/api/v2/spot/trade/cancel-symbol-order", new JsonObject { ["symbol"] = symbol }, ct).ConfigureAwait(false);
            return;
        }

        await SendAsync(HttpMethod.Post, "/api/v2/mix/order/cancel-all-orders", new JsonObject
        {
            ["symbol"] = symbol,
            ["productType"] = ProductType,
            ["marginCoin"] = MarginCoin,
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct)
    {
        if (_s.Spot) return false;
        await SendAsync(HttpMethod.Post, "/api/v2/mix/order/close-positions", new JsonObject
        {
            ["symbol"] = instrument.Symbol,
            ["productType"] = ProductType,
        }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        if (!_s.HasKeys) return (true, "Datos públicos OK. Sin API key / passphrase: solo lectura.");
        var w = await GetWalletAsync(ct).ConfigureAwait(false);
        return (true, $"Bitget {(_s.Demo ? "(demo)" : "REAL")} OK · patrimonio {w?.Equity ?? 0:0.00} USDT.");
    }

    public void Dispose() => _http.Dispose();
}

// ============================================================================ Gate.io v4 Futures Trading

public sealed class GateAccountSettings
{
    public bool Testnet { get; set; } = true;
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string? BaseUrl { get; set; }

    public bool HasKeys => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);
    public string RestBase => !string.IsNullOrWhiteSpace(BaseUrl)
        ? BaseUrl!.Trim().TrimEnd('/')
        : Testnet ? "https://fx-api-testnet.gateapi.io" : "https://api.gateio.ws";
}

/// <summary>Cliente REST privado de Gate.io API v4 (futuros USDT, firma HMAC-SHA512).</summary>
public sealed class GateAccountClient : IRestBrokerAdapter
{
    private readonly GateAccountSettings _s;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, decimal> _mult = new(StringComparer.OrdinalIgnoreCase);

    public GateAccountClient(GateAccountSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public string BrokerTag => "Gate.io";
    public bool IsReal => !_s.Testnet;

    public static string Sign(string secret, string method, string path, string query, string body, string timestampSec)
    {
        string bodyHash = RestJson.Sha512Hex(body);
        string payload = $"{method.ToUpperInvariant()}\n{path}\n{query}\n{bodyHash}\n{timestampSec}";
        return RestJson.HmacSha512Hex(secret, payload);
    }

    private async Task<decimal> MultiplierAsync(string contract, CancellationToken ct)
    {
        if (_mult.TryGetValue(contract, out var cached) && cached > 0) return cached;
        using var resp = await _http.GetAsync($"{_s.RestBase}/api/v4/futures/usdt/contracts/{Uri.EscapeDataString(contract)}", ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        decimal v = RestJson.Dec(doc.RootElement, "quanto_multiplier");
        return v > 0 ? (_mult[contract] = v) : 1m;
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, string query, JsonNode? body, CancellationToken ct)
    {
        if (!_s.HasKeys) throw new InvalidOperationException("Faltan API key o secret de Gate.io en Conexiones.");
        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string json = body?.ToJsonString() ?? "";
        string url = _s.RestBase + path + (query.Length > 0 ? "?" + query : "");
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add("KEY", _s.ApiKey.Trim());
        req.Headers.Add("Timestamp", ts);
        req.Headers.Add("SIGN", Sign(_s.ApiSecret.Trim(), method.Method, path, query, json, ts));
        if (method != HttpMethod.Get && method != HttpMethod.Delete)
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text;
            try
            {
                using var err = JsonDocument.Parse(text);
                msg = RestJson.Str(err.RootElement, "message") is { Length: > 0 } m ? m : text;
            }
            catch (JsonException) { }

            throw new InvalidOperationException($"Gate.io ({(int)resp.StatusCode}): {msg}");
        }

        if (string.IsNullOrWhiteSpace(text)) return default;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "/api/v4/futures/usdt/accounts", "", null, ct).ConfigureAwait(false);
        decimal total = RestJson.Dec(r, "total");
        decimal avail = RestJson.Dec(r, "available");
        decimal upl = RestJson.Dec(r, "unrealised_pnl");
        return new BrokerWallet(total + upl, avail, upl, total);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var r = await SendAsync(HttpMethod.Get, $"/api/v4/futures/usdt/positions/{Uri.EscapeDataString(symbol)}", "", null, ct).ConfigureAwait(false);
            decimal mult = await MultiplierAsync(symbol, ct).ConfigureAwait(false);
            decimal sz = RestJson.Dec(r, "size") * mult;
            return sz != 0 ? new BrokerPosition(symbol, sz, RestJson.Dec(r, "entry_price"), RestJson.Dec(r, "unrealised_pnl")) : null;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("404") || ex.Message.Contains("POSITION_NOT_FOUND"))
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, "/api/v4/futures/usdt/orders", $"contract={Uri.EscapeDataString(symbol)}&status=open", null, ct).ConfigureAwait(false);
        decimal mult = await MultiplierAsync(symbol, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (data.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in data.EnumerateArray())
        {
            decimal sz = RestJson.Dec(o, "size");
            decimal left = RestJson.Dec(o, "left");
            decimal px = RestJson.Dec(o, "price");
            string text = RestJson.Str(o, "text");
            if (text.StartsWith("t-", StringComparison.Ordinal)) text = text[2..];
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "id"),
                text,
                symbol,
                sz > 0,
                px <= 0 ? OrderTypes.Market : OrderTypes.Limit,
                px, px,
                Math.Abs(sz) * mult,
                Math.Abs(sz - left) * mult,
                RestJson.Bool(o, "is_reduce_only")));
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, $"/api/v4/futures/usdt/orders/{Uri.EscapeDataString(orderId)}", "", null, ct).ConfigureAwait(false);
        decimal mult = await MultiplierAsync(symbol, ct).ConfigureAwait(false);
        string st = RestJson.Str(r, "finish_as") switch
        {
            "filled" => "Filled",
            "cancelled" or "ioc" or "auto_deleveraged" => "Canceled",
            _ => "",
        };
        decimal sz = Math.Abs(RestJson.Dec(r, "size"));
        decimal left = Math.Abs(RestJson.Dec(r, "left"));
        return new BrokerOrderResult(st, Math.Max(0m, sz - left) * mult, RestJson.Dec(r, "fill_price"));
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        decimal mult = await MultiplierAsync(instrument.Symbol, ct).ConfigureAwait(false);
        long contracts = Math.Max(1L, (long)Math.Round(mult > 0 ? qty / mult : qty));
        long signed = dir == OrderDirections.Buy ? contracts : -contracts;

        if (type == OrderTypes.Stop)
        {
            int rule = dir == OrderDirections.Buy ? 1 : 2; // 1 = >=, 2 = <=
            var body = new JsonObject
            {
                ["initial"] = new JsonObject
                {
                    ["contract"] = instrument.Symbol,
                    ["size"] = signed,
                    ["price"] = "0",
                    ["tif"] = "ioc",
                    ["reduce_only"] = reduceOnly,
                },
                ["trigger"] = new JsonObject
                {
                    ["strategy_type"] = 0,
                    ["price_type"] = 0,
                    ["price"] = RestJson.Fmt(price),
                    ["rule"] = rule,
                },
            };
            var pr = await SendAsync(HttpMethod.Post, "/api/v4/futures/usdt/price_orders", "", body, ct).ConfigureAwait(false);
            return "po:" + RestJson.Str(pr, "id");
        }

        var ord = new JsonObject
        {
            ["contract"] = instrument.Symbol,
            ["size"] = signed,
            ["price"] = type == OrderTypes.Market ? "0" : RestJson.Fmt(price),
            ["tif"] = type == OrderTypes.Market ? "ioc" : "gtc",
            ["reduce_only"] = reduceOnly,
        };
        if (!string.IsNullOrEmpty(clientId)) ord["text"] = "t-" + (clientId.Length > 26 ? clientId[..26] : clientId);
        var res = await SendAsync(HttpMethod.Post, "/api/v4/futures/usdt/orders", "", ord, ct).ConfigureAwait(false);
        return RestJson.Str(res, "id");
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        await CancelOrderAsync(instrument.Symbol, order.ExchangeOrderId, ct).ConfigureAwait(false);
        return await PlaceOrderAsync(instrument, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, "", 0m, ct).ConfigureAwait(false);
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        if (orderId.StartsWith("po:", StringComparison.Ordinal))
            await SendAsync(HttpMethod.Delete, $"/api/v4/futures/usdt/price_orders/{Uri.EscapeDataString(orderId[3..])}", "", null, ct).ConfigureAwait(false);
        else
            await SendAsync(HttpMethod.Delete, $"/api/v4/futures/usdt/orders/{Uri.EscapeDataString(orderId)}", "", null, ct).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct) =>
        await SendAsync(HttpMethod.Delete, "/api/v4/futures/usdt/orders", $"contract={Uri.EscapeDataString(symbol)}", null, ct).ConfigureAwait(false);

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        if (!_s.HasKeys) return (true, "Datos públicos OK. Sin API key: solo lectura.");
        var w = await GetWalletAsync(ct).ConfigureAwait(false);
        return (true, $"Gate.io {(_s.Testnet ? "(testnet)" : "REAL")} OK · saldo {w?.Balance ?? 0:0.00} USDT.");
    }

    public void Dispose() => _http.Dispose();
}
