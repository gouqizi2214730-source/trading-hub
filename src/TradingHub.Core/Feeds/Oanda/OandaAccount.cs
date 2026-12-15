using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.Oanda;

/// <summary>Adaptador REST de trading de OANDA v20 (forex, metales, índices y CFDs; práctica y real).</summary>
public sealed class OandaAccountClient : IRestBrokerAdapter
{
    private readonly OandaSettings _s;
    private readonly HttpClient _http;
    private string? _account;

    public OandaAccountClient(OandaSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Add("Accept-Datetime-Format", "RFC3339");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public string BrokerTag => "OANDA";
    public bool IsReal => !_s.Practice;

    public string Rest => (!string.IsNullOrWhiteSpace(_s.RestUrl)
        ? _s.RestUrl!
        : (_s.Practice ? "https://api-fxpractice.oanda.com" : "https://api-fxtrade.oanda.com")).Trim().TrimEnd('/');

    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(_s.Token))
            throw new InvalidOperationException("Falta el token de OANDA en Conexiones.");

        using var req = new HttpRequestMessage(method, Rest + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _s.Token.Trim());
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound) return null;
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text;
            try
            {
                using var err = JsonDocument.Parse(text);
                if (err.RootElement.TryGetProperty("errorMessage", out var em)) msg = em.GetString() ?? msg;
            }
            catch (JsonException)
            {
            }

            throw new HttpRequestException($"OANDA respondió {(int)resp.StatusCode}: {msg}");
        }

        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
    }

    public async Task<string> AccountAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_account)) return _account;
        if (!string.IsNullOrWhiteSpace(_s.AccountId)) return _account = _s.AccountId.Trim();
        using var doc = await SendAsync(HttpMethod.Get, "/v3/accounts", null, ct).ConfigureAwait(false);
        if (doc != null && doc.RootElement.TryGetProperty("accounts", out var accs) && accs.ValueKind == JsonValueKind.Array && accs.GetArrayLength() > 0)
            return _account = RestJson.Str(accs[0], "id");
        throw new InvalidOperationException("El token de OANDA no tiene cuentas disponibles.");
    }

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var doc = await SendAsync(HttpMethod.Get, $"/v3/accounts/{Uri.EscapeDataString(acc)}/summary", null, ct).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("account", out var a)) return null;
        return new BrokerWallet(
            RestJson.Dec(a, "NAV"),
            RestJson.Dec(a, "marginAvailable"),
            RestJson.Dec(a, "unrealizedPL"),
            RestJson.Dec(a, "balance"));
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var doc = await SendAsync(HttpMethod.Get, $"/v3/accounts/{Uri.EscapeDataString(acc)}/positions/{Uri.EscapeDataString(symbol)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("position", out var p)) return null;
        decimal longU = p.TryGetProperty("long", out var lg) ? RestJson.Dec(lg, "units") : 0m;
        decimal shortU = p.TryGetProperty("short", out var sh) ? RestJson.Dec(sh, "units") : 0m;
        decimal net = longU + shortU;
        if (net == 0) return null;
        decimal avg = net > 0
            ? (lg.ValueKind == JsonValueKind.Object ? RestJson.Dec(lg, "averagePrice") : 0m)
            : (sh.ValueKind == JsonValueKind.Object ? RestJson.Dec(sh, "averagePrice") : 0m);
        return new BrokerPosition(symbol, net, avg, RestJson.Dec(p, "unrealizedPL"));
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var doc = await SendAsync(HttpMethod.Get, $"/v3/accounts/{Uri.EscapeDataString(acc)}/pendingOrders", null, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (doc == null || !doc.RootElement.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in orders.EnumerateArray())
        {
            if (!RestJson.Str(o, "instrument").Equals(symbol, StringComparison.OrdinalIgnoreCase)) continue;
            string t = RestJson.Str(o, "type");
            if (t is not ("LIMIT" or "STOP" or "MARKET_IF_TOUCHED")) continue;
            decimal units = RestJson.Dec(o, "units");
            if (units == 0) continue;
            decimal px = RestJson.Dec(o, "price");
            string cid = o.TryGetProperty("clientExtensions", out var ce) ? RestJson.Str(ce, "id") : "";
            var kind = t == "STOP" ? OrderTypes.Stop : OrderTypes.Limit;
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "id"),
                cid,
                symbol,
                units > 0,
                kind,
                px,
                kind == OrderTypes.Stop ? px : 0m,
                Math.Abs(units),
                0m,
                RestJson.Str(o, "positionFill").Equals("REDUCE_ONLY", StringComparison.OrdinalIgnoreCase)));
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var doc = await SendAsync(HttpMethod.Get, $"/v3/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("order", out var o)) return null;
        string st = RestJson.Str(o, "state").ToUpperInvariant() switch
        {
            "FILLED" or "TRIGGERED" => "Filled",
            "CANCELLED" => "Canceled",
            _ => "",
        };
        decimal units = Math.Abs(RestJson.Dec(o, "units"));
        return new BrokerOrderResult(st, st == "Filled" ? units : 0m, RestJson.Dec(o, "price"));
    }

    private static JsonObject BuildOrderBody(string symbol, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string? clientId)
    {
        decimal signed = dir == OrderDirections.Buy ? Math.Abs(qty) : -Math.Abs(qty);
        var order = new JsonObject
        {
            ["type"] = type == OrderTypes.Market ? "MARKET" : type == OrderTypes.Stop ? "STOP" : "LIMIT",
            ["instrument"] = symbol,
            ["units"] = RestJson.Fmt(signed),
            ["timeInForce"] = type == OrderTypes.Market ? "FOK" : "GTC",
            ["positionFill"] = reduceOnly ? "REDUCE_ONLY" : "DEFAULT",
        };
        if (type != OrderTypes.Market) order["price"] = RestJson.Fmt(price);
        if (!string.IsNullOrWhiteSpace(clientId)) order["clientExtensions"] = new JsonObject { ["id"] = clientId };
        return new JsonObject { ["order"] = order };
    }

    private static string ExtractOrderId(JsonDocument? doc)
    {
        if (doc == null) return "";
        var r = doc.RootElement;
        if (r.TryGetProperty("orderCancelTransaction", out var cancel) && !r.TryGetProperty("orderFillTransaction", out _))
        {
            string reason = RestJson.Str(cancel, "reason");
            if (reason.Length > 0 && !reason.Equals("CLIENT_REQUEST_REPLACED", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"OANDA canceló la orden: {reason}");
        }

        if (r.TryGetProperty("orderCreateTransaction", out var ctTx)) return RestJson.Str(ctTx, "id");
        if (r.TryGetProperty("orderFillTransaction", out var fillTx)) return RestJson.Str(fillTx, "orderID");
        return "";
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty,
        decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        var body = BuildOrderBody(instrument.Symbol, dir, type, qty, price, reduceOnly, clientId);
        using var doc = await SendAsync(HttpMethod.Post, $"/v3/accounts/{Uri.EscapeDataString(acc)}/orders", body, ct).ConfigureAwait(false);
        return ExtractOrderId(doc);
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        var body = BuildOrderBody(instrument.Symbol, order.Direction, order.Type, newQuantity, newPrice, order.ReduceOnly, null);
        using var doc = await SendAsync(HttpMethod.Put, $"/v3/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(order.ExchangeOrderId)}", body, ct).ConfigureAwait(false);
        return ExtractOrderId(doc);
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Put, $"/v3/accounts/{Uri.EscapeDataString(acc)}/orders/{Uri.EscapeDataString(orderId)}/cancel", new JsonObject(), ct, allowNotFound: true).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        var open = await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false);
        foreach (var o in open)
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct)
    {
        string acc = await AccountAsync(ct).ConfigureAwait(false);
        using var posDoc = await SendAsync(HttpMethod.Get, $"/v3/accounts/{Uri.EscapeDataString(acc)}/positions/{Uri.EscapeDataString(instrument.Symbol)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (posDoc == null || !posDoc.RootElement.TryGetProperty("position", out var p)) return true;
        decimal longU = p.TryGetProperty("long", out var lg) ? RestJson.Dec(lg, "units") : 0m;
        decimal shortU = p.TryGetProperty("short", out var sh) ? RestJson.Dec(sh, "units") : 0m;
        if (longU == 0 && shortU == 0) return true;
        var body = new JsonObject();
        if (longU != 0) body["longUnits"] = "ALL";
        if (shortU != 0) body["shortUnits"] = "ALL";
        using var _ = await SendAsync(HttpMethod.Put, $"/v3/accounts/{Uri.EscapeDataString(acc)}/positions/{Uri.EscapeDataString(instrument.Symbol)}/close", body, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        try
        {
            string acc = await AccountAsync(ct).ConfigureAwait(false);
            var w = await GetWalletAsync(ct).ConfigureAwait(false);
            string mode = _s.Practice ? "práctica" : "REAL";
            return (true, $"OANDA ({mode}) OK · cuenta {acc}, patrimonio {(w?.Equity ?? 0m).ToString("N2", RestJson.Inv)}.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
