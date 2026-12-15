using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingHub.Data;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Feeds;

/// <summary>Resumen de saldo de una cuenta remota (usado por Cuenta y el cálculo de riesgo porcentual).</summary>
public sealed record BrokerWallet(decimal Equity, decimal Available, decimal UnrealizedPnl, decimal Balance);

/// <summary>Posición neta de un símbolo en una cuenta remota (positiva = larga, negativa = corta).</summary>
public sealed record BrokerPosition(string Symbol, decimal Size, decimal AvgPrice, decimal UnrealizedPnl);

/// <summary>Orden abierta informada por una cuenta remota.</summary>
public sealed record BrokerOpenOrder(
    string OrderId,
    string ClientId,
    string Symbol,
    bool Buy,
    OrderTypes Type,
    decimal Price,
    decimal TriggerPrice,
    decimal Quantity,
    decimal Filled,
    bool ReduceOnly);

/// <summary>Estado final de una orden que dejó de figurar entre las abiertas.</summary>
public sealed record BrokerOrderResult(string Status, decimal Filled, decimal AvgPrice);

/// <summary>
/// Adaptador REST específico de un broker o exchange. <see cref="RestTradingBroker"/> se encarga del sondeo,
/// seguimiento optimista de órdenes, reversión ante errores de modificación, OCO/brackets y ciclo de vida.
/// </summary>
public interface IRestBrokerAdapter : IDisposable
{
    string BrokerTag { get; }
    bool IsReal { get; }

    Task<BrokerWallet?> GetWalletAsync(CancellationToken ct);
    Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct);
    Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct);
    Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct);

    Task<string> PlaceOrderAsync(
        Instrument instrument,
        OrderDirections dir,
        OrderTypes type,
        decimal qty,
        decimal price,
        bool reduceOnly,
        string clientId,
        decimal lastPrice,
        CancellationToken ct);

    /// <summary>
    /// Modifica precio y/o cantidad de una orden abierta. Si el broker reemplaza la orden por otra con distinto ID,
    /// devuelve el nuevo ID; null o vacío conserva el actual.
    /// </summary>
    Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct);

    Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct);
    Task CancelAllAsync(string symbol, CancellationToken ct);

    /// <summary>Cierre nativo de posición si el broker tiene endpoint propio; false = enviar orden a mercado contraria.</summary>
    Task<bool> TryClosePositionAsync(Instrument instrument, CancellationToken ct) => Task.FromResult(false);

    Task<(bool Ok, string Message)> TestAsync(CancellationToken ct);
}

/// <summary>Contrato opcional para cuentas remotas que exponen saldo en memoria y re-vinculación de datos.</summary>
public interface IWalletAccount : ITradingAccount
{
    BrokerWallet? Wallet { get; }
    InstrumentData Data { get; }
    void RebindData(InstrumentData data);
}

/// <summary>
/// Implementación reutilizable de <see cref="ITradingAccount"/> sobre cualquier <see cref="IRestBrokerAdapter"/>.
/// Mantiene la identidad de los objetos <see cref="Order"/> entre refrescos para que los arrastres en el gráfico,
/// los brackets OCO y los botones × funcionen igual en todos los brokers y exchanges.
/// </summary>
public sealed class RestTradingBroker : IWalletAccount, IDisposable
{
    private readonly IRestBrokerAdapter _adapter;
    private InstrumentData _data;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Order> _byClient = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Order> _byId = new(StringComparer.Ordinal);
    private readonly HashSet<Order> _pendingSend = new(ReferenceEqualityComparer.Instance);
    private List<Order> _active = new();
    private int _disposed;

    public RestTradingBroker(
        InstrumentData data,
        IRestBrokerAdapter adapter,
        string name,
        TimeSpan? pollInterval = null,
        bool startPolling = true)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        Name = name;
        PollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        Position = new Position { Security = new Security { Code = data.Instrument.Symbol, SecurityId = data.Instrument.Key } };
        if (startPolling) _ = Task.Run(PollLoop);
    }

    public IRestBrokerAdapter Adapter => _adapter;
    public InstrumentData Data => Volatile.Read(ref _data);
    public void RebindData(InstrumentData data) => Volatile.Write(ref _data, data);

    public string Name { get; }
    public bool IsReal => _adapter.IsReal;
    public decimal LastPrice => Volatile.Read(ref _data).LastPrice;
    public Instrument Instrument => Volatile.Read(ref _data).Instrument;
    public Position Position { get; }
    public IEnumerable<Order> ActiveOrders => _active;
    public string? LastError { get; private set; }
    public BrokerWallet? Wallet { get; private set; }
    public TimeSpan PollInterval { get; }
    public event Action? Changed;

    private void Kick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _kick.Release();
        }
        catch (SemaphoreFullException)
        {
            // ya había un refresco pedido
        }
        catch (ObjectDisposedException)
        {
            // cerrando
        }
    }

    private async Task PollLoop()
    {
        int round = 0;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await RefreshNowAsync(includeWallet: round++ % 5 == 0, _cts.Token).ConfigureAwait(false);
                LastError = null;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }

            Changed?.Invoke();
            try
            {
                await _kick.WaitAsync(PollInterval, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    /// <summary>Sincroniza órdenes abiertas, posición y opcionalmente saldo (también útil en pruebas).</summary>
    public async Task RefreshNowAsync(bool includeWallet = true, CancellationToken ct = default)
    {
        string sym = Instrument.Symbol;
        var open = await _adapter.GetOpenOrdersAsync(sym, ct).ConfigureAwait(false);
        var pos = await _adapter.GetPositionAsync(sym, ct).ConfigureAwait(false);
        if (includeWallet)
        {
            try
            {
                Wallet = await _adapter.GetWalletAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // el saldo es auxiliar; no frena la actualización de órdenes y posición
            }
        }

        var gone = new List<Order>();
        lock (_gate)
        {
            var seen = new HashSet<Order>(ReferenceEqualityComparer.Instance);
            foreach (var x in open)
            {
                Order? o = null;
                if (x.ClientId.Length > 0) _byClient.TryGetValue(x.ClientId, out o);
                if (o == null && x.OrderId.Length > 0) _byId.TryGetValue(x.OrderId, out o);
                if (o == null)
                {
                    o = new Order { Comment = _adapter.BrokerTag, Time = DateTime.UtcNow };
                    if (x.ClientId.Length > 0) _byClient[x.ClientId] = o;
                }

                if (x.OrderId.Length > 0) _byId[x.OrderId] = o;
                o.ExchangeOrderId = x.OrderId;
                o.Direction = x.Buy ? OrderDirections.Buy : OrderDirections.Sell;
                o.Type = x.Type;
                o.Price = x.Price;
                o.TriggerPrice = x.Type == OrderTypes.Stop ? (x.TriggerPrice > 0 ? x.TriggerPrice : x.Price) : x.Price;
                o.QuantityToFill = x.Quantity;
                o.Unfilled = Math.Max(0m, x.Quantity - x.Filled);
                o.ReduceOnly = x.ReduceOnly;
                o.State = OrderStates.Active;
                o.Status = x.Filled > 0 ? OrderStatus.PartlyFilled : OrderStatus.Placed;
                _pendingSend.Remove(o);
                seen.Add(o);
            }

            foreach (var o in _active)
                if (!seen.Contains(o) && !_pendingSend.Contains(o) && o.ExchangeOrderId.Length > 0)
                    gone.Add(o);

            _active = seen.Concat(_pendingSend.Where(o => o.State == OrderStates.Active)).ToList();
        }

        foreach (var o in gone)
        {
            string status = "";
            try
            {
                var res = await _adapter.GetOrderResultAsync(sym, o.ExchangeOrderId, ct).ConfigureAwait(false);
                if (res != null)
                {
                    status = res.Status;
                    o.Unfilled = Math.Max(0m, o.QuantityToFill - res.Filled);
                    if (res.AvgPrice > 0) o.AverageFillPrice = res.AvgPrice;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // se marca como terminada igual
            }

            Finish(o, status);
            lock (_gate)
            {
                if (o.ExchangeOrderId.Length > 0) _byId.Remove(o.ExchangeOrderId);
                foreach (var kv in _byClient.Where(kv => ReferenceEquals(kv.Value, o)).Select(kv => kv.Key).ToList())
                    _byClient.Remove(kv);
            }
        }

        Position.Update(pos?.Size ?? 0m, pos?.AvgPrice ?? 0m, pos?.UnrealizedPnl ?? 0m);
        Changed?.Invoke();
    }

    private static void Finish(Order o, string normalizedStatus)
    {
        bool rejected = normalizedStatus.Equals("Rejected", StringComparison.OrdinalIgnoreCase);
        bool filled = normalizedStatus.Equals("Filled", StringComparison.OrdinalIgnoreCase);
        bool canceled = normalizedStatus.Equals("Canceled", StringComparison.OrdinalIgnoreCase)
            || normalizedStatus.Equals("Cancelled", StringComparison.OrdinalIgnoreCase);
        o.State = rejected ? OrderStates.Failed : OrderStates.Done;
        o.Status = filled ? OrderStatus.Filled
            : rejected ? OrderStatus.Rejected
            : canceled ? OrderStatus.Canceled
            : o.Unfilled == 0 ? OrderStatus.Filled : OrderStatus.Canceled;
        if (o.Status == OrderStatus.Filled) o.Unfilled = 0m;
    }

    private Order Send(OrderDirections dir, OrderTypes type, decimal qty, decimal price, string comment, bool reduceOnly = false)
    {
        var inst = Instrument;
        decimal px = type == OrderTypes.Market ? 0m : inst.RoundPrice(price);
        var order = new Order
        {
            Direction = dir,
            Type = type,
            QuantityToFill = qty,
            Unfilled = qty,
            Price = px,
            TriggerPrice = px,
            Comment = string.IsNullOrEmpty(comment) ? _adapter.BrokerTag : comment,
            State = OrderStates.Active,
            Status = OrderStatus.Placed,
            ReduceOnly = reduceOnly,
        };
        // alfanumérico compatible con OKX/Bitget/Alpaca/OANDA/Gate/Exness
        string clientId = $"kvp{order.Id}t{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 100_000_000}";
        lock (_gate)
        {
            _byClient[clientId] = order;
            _pendingSend.Add(order);
            if (type != OrderTypes.Market) _active = _active.Append(order).ToList();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                string id = await _adapter.PlaceOrderAsync(inst, dir, type, qty, px, reduceOnly, clientId, LastPrice, _cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        order.ExchangeOrderId = id;
                        _byId[id] = order;
                    }
                }

                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_gate)
                {
                    _pendingSend.Remove(order);
                    _active = _active.Where(o => !ReferenceEquals(o, order)).ToList();
                }

                order.State = OrderStates.Failed;
                order.Status = OrderStatus.Rejected;
                LastError = ex.Message;
            }

            lock (_gate) _pendingSend.Remove(order);
            Changed?.Invoke();
            Kick();
        });
        return order;
    }

    public Order Market(OrderDirections dir, decimal qty, string comment = "") => Send(dir, OrderTypes.Market, qty, 0m, comment);
    public Order Limit(OrderDirections dir, decimal qty, decimal price, string comment = "") => Send(dir, OrderTypes.Limit, qty, price, comment);
    public Order Stop(OrderDirections dir, decimal qty, decimal trigger, string comment = "") => Send(dir, OrderTypes.Stop, qty, trigger, comment);

    public Order Exit(OrderTypes type, OrderDirections dir, decimal qty, decimal price, string comment = "") =>
        Send(dir, type == OrderTypes.Stop ? OrderTypes.Stop : OrderTypes.Limit, qty, price, comment, reduceOnly: true);

    public Order Replace(Order order, decimal newPrice, decimal newQuantity)
    {
        var inst = Instrument;
        decimal px = inst.RoundPrice(newPrice);
        bool stop = order.Type == OrderTypes.Stop;
        decimal oldPrice = order.Price, oldTrigger = order.TriggerPrice, oldQty = order.QuantityToFill, oldUnfilled = order.Unfilled;
        decimal total = order.Filled + newQuantity;
        if (stop) order.TriggerPrice = px;
        else order.Price = order.TriggerPrice = px;
        order.QuantityToFill = total;
        order.Unfilled = newQuantity;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 30 && order.ExchangeOrderId.Length == 0 && order.State == OrderStates.Active; i++)
                    await Task.Delay(100, _cts.Token).ConfigureAwait(false);
                if (order.ExchangeOrderId.Length == 0)
                    throw new InvalidOperationException($"La orden todavía no figura en {_adapter.BrokerTag}");
                string oldId = order.ExchangeOrderId;
                string? newId = await _adapter.ModifyOrderAsync(inst, order, px, total, total != oldQty, _cts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(newId) && !string.Equals(newId, oldId, StringComparison.Ordinal))
                {
                    lock (_gate)
                    {
                        _byId.Remove(oldId);
                        order.ExchangeOrderId = newId;
                        _byId[newId] = order;
                    }
                }

                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
                order.Price = oldPrice;
                order.TriggerPrice = oldTrigger;
                order.QuantityToFill = oldQty;
                order.Unfilled = oldUnfilled;
            }

            Changed?.Invoke();
            Kick();
        });
        return order;
    }

    public void Modify(Order order, decimal newPrice) => Replace(order, newPrice, order.Unfilled);

    public void Cancel(Order order)
    {
        string sym = Instrument.Symbol;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 30 && order.ExchangeOrderId.Length == 0 && order.State == OrderStates.Active; i++)
                    await Task.Delay(100, _cts.Token).ConfigureAwait(false);
                if (order.ExchangeOrderId.Length == 0) return;
                await _adapter.CancelOrderAsync(sym, order.ExchangeOrderId, _cts.Token).ConfigureAwait(false);
                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
            }

            Changed?.Invoke();
            Kick();
        });
    }

    public void CancelAt(decimal price)
    {
        foreach (var o in _active.Where(o => (o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price) == price).ToList())
            Cancel(o);
    }

    public void CancelAll()
    {
        string sym = Instrument.Symbol;
        _ = Task.Run(async () =>
        {
            try
            {
                await _adapter.CancelAllAsync(sym, _cts.Token).ConfigureAwait(false);
                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
            }

            Changed?.Invoke();
            Kick();
        });
    }

    public void Flatten()
    {
        var inst = Instrument;
        _ = Task.Run(async () =>
        {
            try
            {
                await _adapter.CancelAllAsync(inst.Symbol, _cts.Token).ConfigureAwait(false);
                if (!await _adapter.TryClosePositionAsync(inst, _cts.Token).ConfigureAwait(false))
                {
                    var pos = await _adapter.GetPositionAsync(inst.Symbol, _cts.Token).ConfigureAwait(false);
                    Position.Update(pos?.Size ?? 0m, pos?.AvgPrice ?? 0m, pos?.UnrealizedPnl ?? 0m);
                    decimal q = Position.Volume;
                    if (q > 0)
                        await _adapter.PlaceOrderAsync(inst, OrderDirections.Sell, OrderTypes.Market, q, 0m, reduceOnly: true, "", LastPrice, _cts.Token).ConfigureAwait(false);
                    else if (q < 0)
                        await _adapter.PlaceOrderAsync(inst, OrderDirections.Buy, OrderTypes.Market, -q, 0m, reduceOnly: true, "", LastPrice, _cts.Token).ConfigureAwait(false);
                }

                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
            }

            Changed?.Invoke();
            Kick();
        });
    }

    public void Reverse()
    {
        decimal q = Position.Volume;
        if (q > 0) Market(OrderDirections.Sell, q * 2m, "Revertir");
        else if (q < 0) Market(OrderDirections.Buy, -q * 2m, "Revertir");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _cts.Dispose();
        _kick.Dispose();
        _adapter.Dispose();
    }
}

/// <summary>Utilidades comunes de JSON, formato y firmas HMAC para adaptadores REST de brokers y exchanges.</summary>
public static class RestJson
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static decimal Dec(JsonElement e)
    {
        return e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetDecimal(out var d) ? d : (decimal)e.GetDouble(),
            JsonValueKind.String => decimal.TryParse(e.GetString(), NumberStyles.Float, Inv, out var v) ? v : 0m,
            _ => 0m,
        };
    }

    public static decimal Dec(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var e) ? Dec(e) : 0m;

    public static string Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var e)
            ? (e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : e.ToString())
            : "";

    public static bool Bool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var e)) return false;
        return e.ValueKind == JsonValueKind.True || (e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), "true", StringComparison.OrdinalIgnoreCase));
    }

    public static string Fmt(decimal v) => (v / 1.0000000000000000000000000000m).ToString("0.##########", Inv);

    public static DateTime ParseUtc(string? s, DateTime fallback) =>
        !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, Inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? dt : fallback;

    public static string HmacSha256Base64(string secret, string message)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(message)));
    }

    public static string HmacSha512Hex(string secret, string message)
    {
        using var h = new HMACSHA512(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
    }

    public static string Sha512Hex(string payload) =>
        Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    public static decimal Pow10(int exp)
    {
        decimal r = 1m;
        if (exp >= 0) for (int i = 0; i < exp; i++) r *= 10m;
        else for (int i = 0; i < -exp; i++) r /= 10m;
        return r;
    }
}
