using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds.Alpaca;

/// <summary>Adaptador REST de trading de Alpaca (Trading API v2: acciones y ETFs de EE.UU., Paper y Live).</summary>
public sealed class AlpacaAccountClient : IRestBrokerAdapter
{
    private readonly AlpacaSettings _s;
    private readonly HttpClient _http;

    public AlpacaAccountClient(AlpacaSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("KVP/1.2");
    }

    public string BrokerTag => "Alpaca";
    public bool IsReal => !_s.Paper;

    public string BaseUrl => (!string.IsNullOrWhiteSpace(_s.TradingUrl)
        ? _s.TradingUrl!
        : (_s.Paper ? "https://paper-api.alpaca.markets" : "https://api.alpaca.markets")).Trim().TrimEnd('/');

    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(_s.KeyId) || string.IsNullOrWhiteSpace(_s.Secret))
            throw new InvalidOperationException("Faltan la API key y el secret de Alpaca en Conexiones.");

        using var req = new HttpRequestMessage(method, BaseUrl + path);
        req.Headers.TryAddWithoutValidation("APCA-API-KEY-ID", _s.KeyId.Trim());
        req.Headers.TryAddWithoutValidation("APCA-API-SECRET-KEY", _s.Secret.Trim());
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound) return null;
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text.TrimStart().StartsWith('<') ? resp.ReasonPhrase ?? "" : text;
            try
            {
                using var err = JsonDocument.Parse(text);
                if (err.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? msg;
            }
            catch (JsonException)
            {
            }

            throw new HttpRequestException($"Alpaca respondió {(int)resp.StatusCode}: {msg}");
        }

        if (string.IsNullOrWhiteSpace(text)) return null;
        return JsonDocument.Parse(text);
    }

    public async Task<BrokerWallet?> GetWalletAsync(CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, "/v2/account", null, ct).ConfigureAwait(false);
        if (doc == null) return null;
        var r = doc.RootElement;
        decimal eq = RestJson.Dec(r, "equity");
        decimal cash = RestJson.Dec(r, "cash");
        decimal bp = RestJson.Dec(r, "buying_power");
        return new BrokerWallet(eq, bp > 0 ? bp : cash, 0m, cash);
    }

    public async Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/positions/{Uri.EscapeDataString(symbol.ToUpperInvariant())}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null) return null;
        var r = doc.RootElement;
        decimal qty = RestJson.Dec(r, "qty");
        if (RestJson.Str(r, "side").Equals("short", StringComparison.OrdinalIgnoreCase) && qty > 0) qty = -qty;
        if (qty == 0) return null;
        return new BrokerPosition(symbol, qty, RestJson.Dec(r, "avg_entry_price"), RestJson.Dec(r, "unrealized_pl"));
    }

    public async Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/orders?status=open&symbols={Uri.EscapeDataString(symbol.ToUpperInvariant())}&limit=200", null, ct).ConfigureAwait(false);
        var list = new List<BrokerOpenOrder>();
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in doc.RootElement.EnumerateArray())
        {
            string t = RestJson.Str(o, "type");
            var kind = t is "stop" or "stop_limit" or "trailing_stop" ? OrderTypes.Stop
                : t == "limit" ? OrderTypes.Limit
                : OrderTypes.Market;
            decimal lim = RestJson.Dec(o, "limit_price");
            decimal stp = RestJson.Dec(o, "stop_price");
            list.Add(new BrokerOpenOrder(
                RestJson.Str(o, "id"),
                RestJson.Str(o, "client_order_id"),
                RestJson.Str(o, "symbol"),
                RestJson.Str(o, "side").Equals("buy", StringComparison.OrdinalIgnoreCase),
                kind,
                kind == OrderTypes.Stop ? stp : lim,
                stp,
                RestJson.Dec(o, "qty"),
                RestJson.Dec(o, "filled_qty"),
                false));
        }

        return list;
    }

    public async Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/orders/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (doc == null) return null;
        var r = doc.RootElement;
        string st = RestJson.Str(r, "status").ToLowerInvariant() switch
        {
            "filled" => "Filled",
            "canceled" or "expired" or "replaced" or "done_for_day" => "Canceled",
            "rejected" or "suspended" => "Rejected",
            _ => "",
        };
        return new BrokerOrderResult(st, RestJson.Dec(r, "filled_qty"), RestJson.Dec(r, "filled_avg_price"));
    }

    public async Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty,
        decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["symbol"] = instrument.Symbol.ToUpperInvariant(),
            ["qty"] = RestJson.Fmt(qty),
            ["side"] = dir == OrderDirections.Buy ? "buy" : "sell",
            ["type"] = type == OrderTypes.Market ? "market" : type == OrderTypes.Stop ? "stop" : "limit",
            ["time_in_force"] = type == OrderTypes.Market ? "day" : "gtc",
        };
        if (type == OrderTypes.Limit) body["limit_price"] = RestJson.Fmt(price);
        else if (type == OrderTypes.Stop) body["stop_price"] = RestJson.Fmt(price);
        if (!string.IsNullOrWhiteSpace(clientId)) body["client_order_id"] = clientId;

        using var doc = await SendAsync(HttpMethod.Post, "/v2/orders", body, ct).ConfigureAwait(false);
        return doc != null ? RestJson.Str(doc.RootElement, "id") : "";
    }

    public async Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
    {
        var body = new JsonObject();
        if (quantityChanged) body["qty"] = RestJson.Fmt(newQuantity);
        if (order.Type == OrderTypes.Stop) body["stop_price"] = RestJson.Fmt(newPrice);
        else body["limit_price"] = RestJson.Fmt(newPrice);

        using var doc = await SendAsync(HttpMethod.Patch, $"/v2/orders/{Uri.EscapeDataString(order.ExchangeOrderId)}", body, ct).ConfigureAwait(false);
        return doc != null ? RestJson.Str(doc.RootElement, "id") : null;
    }

    public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, $"/v2/orders/{Uri.EscapeDataString(orderId)}", null, ct, allowNotFound: true).ConfigureAwait(false);
    }

    public async Task CancelAllAsync(string symbol, CancellationToken ct)
    {
        var open = await GetOpenOrdersAsync(symbol, ct).ConfigureAwait(false);
        foreach (var o in open)
            await CancelOrderAsync(symbol, o.OrderId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, $"/v2/positions/{Uri.EscapeDataString(instrument.Symbol.ToUpperInvariant())}", null, ct, allowNotFound: true).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, "/v2/account", null, ct).ConfigureAwait(false);
            if (doc == null) return (false, "Alpaca devolvió una respuesta vacía.");
            var r = doc.RootElement;
            string mode = _s.Paper ? "práctica" : "REAL";
            string acc = RestJson.Str(r, "account_number");
            string status = RestJson.Str(r, "status");
            decimal eq = RestJson.Dec(r, "equity");
            return (true, $"Alpaca ({mode}) OK · cuenta {acc} ({status}), patrimonio {eq.ToString("N2", RestJson.Inv)} USD.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
