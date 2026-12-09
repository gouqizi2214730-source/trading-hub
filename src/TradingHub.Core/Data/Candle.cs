using TradingHub.Market;

namespace TradingHub.Data;

/// <summary>
/// Vela con footprint completo: OHLC, volumen bid/ask, delta y los niveles de precio.
/// Los precios están en ticks del instrumento; las filas del footprint en "filas" (ticks / paso).
/// </summary>
public sealed class Candle
{
    public DateTime Time;       // apertura (UTC)
    public DateTime LastTime;   // última operación (UTC)

    public long OpenTicks;
    public long HighTicks;
    public long LowTicks;
    public long CloseTicks;

    public decimal Volume;
    public decimal Bid;         // volumen vendedor agresivo
    public decimal Ask;         // volumen comprador agresivo
    public decimal Between;
    public decimal MaxDelta;
    public decimal MinDelta;
    public int Trades;

    public decimal OI;
    public decimal MaxOI;
    public decimal MinOI;

    public int FirstTradeIndex = -1;
    public int LastTradeIndex = -1;

    private static readonly PriceLevels EmptyLevels = new();
    private PriceLevels? _levels;

    /// <summary>Filas del footprint (se crea bajo demanda para no gastar memoria en velas sintéticas).</summary>
    public PriceLevels Levels => _levels ?? EmptyLevels;

    public bool HasLevels => _levels is { IsEmpty: false };

    private PriceLevels EnsureLevels() => _levels ??= new PriceLevels();

    /// <summary>Fila con más volumen (POC de la vela).</summary>
    public long PocRow;
    public decimal PocVolume;
    public decimal FootprintRowVolumeSum;
    public decimal FootprintVolume;
    /// <summary>Volumen operado en esta vela por la operación más grande (para filtros de "big trades").</summary>
    public decimal MaxTradeVolume;

    public bool IsClosed;

    /// <summary>Tiene al menos una operación real (no armada a partir de velas del exchange).</summary>
    public bool HasRealTrades;

    /// <summary>Vela armada solo con historia en velas de 1 minuto: OHLC, volumen y delta reales, sin footprint.</summary>
    public bool IsSynthetic => Trades > 0 && !HasRealTrades;

    public decimal Delta => Ask - Bid;

    /// <summary>Agrega una operación a la vela. <paramref name="row"/> = priceTicks / paso.</summary>
    public void AddTrade(long priceTicks, long row, decimal volume, TradeSide side, long timeTicks, int tradeIndex, bool synthetic = false, bool aggregated = false)
    {
        if (!synthetic) HasRealTrades = true;
        if (Trades == 0)
        {
            OpenTicks = HighTicks = LowTicks = priceTicks;
            FirstTradeIndex = tradeIndex;
        }
        else
        {
            if (priceTicks > HighTicks) HighTicks = priceTicks;
            if (priceTicks < LowTicks) LowTicks = priceTicks;
        }

        CloseTicks = priceTicks;
        LastTradeIndex = tradeIndex;
        LastTime = new DateTime(timeTicks, DateTimeKind.Utc);
        Trades++;
        Volume += volume;
        if (volume > MaxTradeVolume && !synthetic && !aggregated) MaxTradeVolume = volume;

        if (synthetic)
        {
            // historia en velas: suma al OHLC, volumen y delta, pero no inventa niveles de footprint
            switch (side)
            {
                case TradeSide.Buy: Ask += volume; break;
                case TradeSide.Sell: Bid += volume; break;
                default: Between += volume; break;
            }

            if (!HasRealTrades) PocRow = row;
        }
        else
        {
            ref var level = ref EnsureLevels().GetOrAdd(row);
            switch (side)
            {
                case TradeSide.Buy:
                    Ask += volume;
                    level.Ask += volume;
                    break;
                case TradeSide.Sell:
                    Bid += volume;
                    level.Bid += volume;
                    break;
                default:
                    Between += volume;
                    level.Between += volume;
                    break;
            }

            level.Trades++;
            level.LastTimeTicks = timeTicks;
            FootprintRowVolumeSum += row * volume;
            FootprintVolume += volume;
            
            var lv = level.Volume;
            if (lv > PocVolume || (lv == PocVolume && row == PocRow))
            {
                PocVolume = lv;
                PocRow = row;
            }
        }

        var d = Ask - Bid;
        if (Trades == 1)
        {
            MaxDelta = MinDelta = d;
        }
        else
        {
            if (d > MaxDelta) MaxDelta = d;
            if (d < MinDelta) MinDelta = d;
        }
    }
}
