using TradingHub.Market;

namespace TradingHub.Trading;

/// <summary>Modo de cálculo de tamaño por riesgo: monto fijo en moneda o porcentaje del capital.</summary>
public enum RiskSizingMode
{
    FixedAmount,
    PercentOfEquity,
}

/// <summary>Resultado detallado del cálculo de tamaño de posición a partir del riesgo máximo (以损定仓).</summary>
public readonly record struct RiskSizingResult(
    decimal Quantity,
    decimal RiskBudget,
    decimal ActualRisk,
    decimal StopDistancePrice,
    int StopDistanceTicks,
    decimal? RewardAmount,
    decimal? RiskRewardRatio,
    decimal NotionalValue,
    string? Error)
{
    public bool IsValid => Quantity > 0 && string.IsNullOrEmpty(Error);
}

/// <summary>
/// Servicio de entrada de órdenes y dimensionamiento de posición desacoplado de la interfaz Avalonia:
/// centraliza el cálculo de tamaño por riesgo monetario/porcentual, la validación de pasos de precio y volumen,
/// la colocación de órdenes en escalera (ladder), el giro de posición (reverse) y la vinculación con <see cref="BracketManager"/>.
/// </summary>
public sealed class OrderEntryService
{
    public OrderEntryService(ITradingAccount account, BracketManager? brackets = null)
    {
        Account = account ?? throw new ArgumentNullException(nameof(account));
        Brackets = brackets;
    }

    public ITradingAccount Account { get; }
    public BracketManager? Brackets { get; }
    public Instrument Instrument => Account.Instrument;

    /// <summary>Redondea hacia abajo una cantidad al <see cref="Instrument.VolumeStep"/> del instrumento.</summary>
    public static decimal NormalizeQuantity(Instrument instrument, decimal quantity)
    {
        decimal step = instrument.VolumeStep > 0 ? instrument.VolumeStep : 1m;
        if (quantity <= 0) return 0m;
        return Math.Floor(quantity / step) * step;
    }

    /// <summary>Redondea hacia abajo una cantidad al <see cref="Instrument.VolumeStep"/> del instrumento.</summary>
    public decimal NormalizeQuantity(decimal quantity) => NormalizeQuantity(Instrument, quantity);

    /// <summary>
    /// Calcula el tamaño de posición exacto (redondeado hacia abajo al paso de volumen para nunca superar el riesgo
    /// presupuestado) a partir de precio de entrada, precio de stop y riesgo fijo o porcentual.
    /// </summary>
    public static RiskSizingResult CalculateRiskSizing(
        Instrument instrument,
        RiskSizingMode mode,
        decimal riskValue,
        decimal accountEquity,
        decimal entryPrice,
        decimal stopPrice,
        decimal? targetPrice = null,
        decimal? maxQuantity = null)
    {
        if (riskValue <= 0)
            return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "Poné un riesgo mayor a cero.");
        if (mode == RiskSizingMode.PercentOfEquity && accountEquity <= 0)
            return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "Poné un capital de cuenta mayor a cero.");
        if (entryPrice <= 0 || stopPrice <= 0)
            return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "El precio de entrada y el stop deben ser mayores a cero.");

        decimal dist = Math.Abs(entryPrice - stopPrice);
        if (dist <= 0)
            return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "El stop no puede ser igual al precio de entrada.");

        decimal pv = instrument.PointValue > 0 ? instrument.PointValue : 1m;
        decimal riskPerUnit = dist * pv;
        decimal budget = mode == RiskSizingMode.FixedAmount ? riskValue : accountEquity * (riskValue / 100m);
        decimal qty = NormalizeQuantity(instrument, budget / riskPerUnit);
        if (maxQuantity is > 0 && qty > maxQuantity.Value)
            qty = NormalizeQuantity(instrument, maxQuantity.Value);

        int stopTicks = instrument.TickSize > 0 ? (int)Math.Round(dist / instrument.TickSize) : 0;
        if (qty <= 0)
        {
            decimal minUnitRisk = (instrument.VolumeStep > 0 ? instrument.VolumeStep : 1m) * riskPerUnit;
            return new RiskSizingResult(0m, budget, 0m, dist, stopTicks, null, null, 0m,
                $"El riesgo ({budget:0.##}) no alcanza para el tamaño mínimo ({minUnitRisk:0.##} de riesgo).");
        }

        decimal actualRisk = qty * riskPerUnit;
        decimal? reward = targetPrice is > 0 ? qty * Math.Abs(targetPrice.Value - entryPrice) * pv : null;
        decimal? rr = reward.HasValue && actualRisk > 0 ? reward.Value / actualRisk : null;
        decimal notional = qty * entryPrice * pv;
        return new RiskSizingResult(qty, budget, actualRisk, dist, stopTicks, reward, rr, notional, null);
    }

    /// <summary>
    /// Calcula el tamaño de posición a partir de una distancia de stop expresada en ticks (para el Chart Trader).
    /// </summary>
    public static RiskSizingResult CalculateRiskSizingByTicks(
        Instrument instrument,
        RiskSizingMode mode,
        decimal riskValue,
        decimal accountEquity,
        int stopTicks,
        int? targetTicks = null,
        decimal referencePrice = 0m,
        decimal? maxQuantity = null)
    {
        if (stopTicks <= 0)
            return new RiskSizingResult(0m, 0m, 0m, 0m, 0, null, null, 0m, "Definí un SL mayor a 0 ticks para calcular el tamaño por riesgo.");

        decimal tick = instrument.TickSize > 0 ? instrument.TickSize : 0.01m;
        decimal dist = stopTicks * tick;
        decimal refPx = referencePrice > dist ? referencePrice : dist * 10m;
        decimal stopPx = refPx - dist;
        decimal? targetPx = targetTicks is > 0 ? refPx + targetTicks.Value * tick : null;
        var res = CalculateRiskSizing(instrument, mode, riskValue, accountEquity, refPx, stopPx, targetPx, maxQuantity);
        return res with
        {
            StopDistanceTicks = stopTicks,
            NotionalValue = referencePrice > 0 ? res.Quantity * referencePrice * (instrument.PointValue > 0 ? instrument.PointValue : 1m) : 0m,
        };
    }

    /// <summary>
    /// Calcula el tamaño de posición exacto (redondeado hacia abajo al paso de volumen) para arriesgar como máximo
    /// <paramref name="riskPercent"/> % del capital <paramref name="accountEquity"/> entre <paramref name="entryPrice"/> y <paramref name="stopPrice"/>.
    /// </summary>
    public decimal CalculateQuantityByRisk(decimal accountEquity, decimal riskPercent, decimal entryPrice, decimal stopPrice) =>
        CalculateRiskSizing(Instrument, RiskSizingMode.PercentOfEquity, riskPercent, accountEquity, entryPrice, stopPrice).Quantity;

    /// <summary>
    /// Calcula el tamaño de posición exacto (redondeado hacia abajo al paso de volumen) para arriesgar como máximo
    /// un monto fijo <paramref name="riskAmount"/> entre <paramref name="entryPrice"/> y <paramref name="stopPrice"/>.
    /// </summary>
    public decimal CalculateQuantityByRiskAmount(decimal riskAmount, decimal entryPrice, decimal stopPrice) =>
        CalculateRiskSizing(Instrument, RiskSizingMode.FixedAmount, riskAmount, 0m, entryPrice, stopPrice).Quantity;

    /// <summary>Envía una orden a mercado validada y, si corresponde, aplica la plantilla de brackets.</summary>
    public Order SubmitMarket(OrderDirections direction, decimal quantity, string comment = "")
    {
        decimal qty = NormalizeQuantity(quantity);
        if (qty <= 0) throw new ArgumentOutOfRangeException(nameof(quantity), "La cantidad normalizada debe ser mayor que cero.");
        return Account.Market(direction, qty, comment);
    }

    /// <summary>Envía una orden límite o stop con precio redondeado al tick y adjunta brackets pendientes si la plantilla está activa.</summary>
    public Order SubmitEntryOrder(OrderTypes type, OrderDirections direction, decimal quantity, decimal price, bool attachBracketTemplate = true, string comment = "")
    {
        decimal qty = NormalizeQuantity(quantity);
        if (qty <= 0) throw new ArgumentOutOfRangeException(nameof(quantity), "La cantidad normalizada debe ser mayor que cero.");
        decimal roundedPrice = Instrument.RoundPrice(price);
        Order order = type == OrderTypes.Stop
            ? Account.Stop(direction, qty, roundedPrice, comment)
            : Account.Limit(direction, qty, roundedPrice, comment);

        if (attachBracketTemplate && Brackets is { Template.Enabled: true } && order.State != OrderStates.Failed)
        {
            Brackets.AttachTemplate(order);
        }

        return order;
    }

    /// <summary>Invierte la posición abierta actual (cierra y abre del mismo tamaño en dirección contraria).</summary>
    public Order? ReversePosition(string comment = "Reverse")
    {
        decimal vol = Account.Position?.Volume ?? 0m;
        if (vol == 0) return null;
        var dir = vol > 0 ? OrderDirections.Sell : OrderDirections.Buy;
        decimal doubleQty = NormalizeQuantity(Math.Abs(vol) * 2m);
        if (doubleQty <= 0) return null;
        return Account.Market(dir, doubleQty, comment);
    }

    /// <summary>
    /// Coloca una escalera (ladder) de <paramref name="rungs"/> órdenes límite distribuyendo <paramref name="totalQuantity"/>
    /// uniformemente entre <paramref name="startPrice"/> y <paramref name="endPrice"/>.
    /// </summary>
    public IReadOnlyList<Order> PlaceLimitLadder(OrderDirections direction, decimal totalQuantity, decimal startPrice, decimal endPrice, int rungs, bool attachBrackets = false)
    {
        if (rungs <= 0) throw new ArgumentOutOfRangeException(nameof(rungs));
        decimal total = NormalizeQuantity(totalQuantity);
        if (total <= 0) return Array.Empty<Order>();

        decimal step = Instrument.VolumeStep > 0 ? Instrument.VolumeStep : 1m;
        int actualRungs = (int)Math.Min(rungs, Math.Max(1, Math.Floor(total / step)));
        decimal perRung = NormalizeQuantity(total / actualRungCount(actualRungs));
        decimal remainder = total - perRung * actualRungs;

        var orders = new List<Order>(actualRungs);
        for (int i = 0; i < actualRungs; i++)
        {
            decimal t = actualRungs == 1 ? 0m : (decimal)i / (actualRungs - 1);
            decimal px = Instrument.RoundPrice(startPrice + (endPrice - startPrice) * t);
            decimal qty = i == actualRungs - 1 ? perRung + remainder : perRung;
            qty = NormalizeQuantity(qty);
            if (qty <= 0) continue;
            orders.Add(SubmitEntryOrder(OrderTypes.Limit, direction, qty, px, attachBrackets, $"Ladder {i + 1}/{actualRungs}"));
        }

        return orders;
    }

    private static int actualRungCount(int rungs) => Math.Max(1, rungs);
}
