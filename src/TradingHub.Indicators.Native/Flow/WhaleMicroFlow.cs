using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using TradingHub.Rendering;

namespace TradingHub.Indicators.Native.Flow;

/// <summary>
/// Flujo de ballenas e institucionales frente a flujo minorista (inspirado en large-trade-delta.ind y micro-trade-flow.ind):
/// separa el delta agresivo por nivel / operación según su valor nocional en dólares (ballenas ≥ umbral alto, minoristas ≤ umbral bajo)
/// y calcula además el CVD acumulado de ballenas y el CVD acumulado minorista para detectar divergencias entre dinero institucional y retail.
/// </summary>
[DisplayName("Flujo de ballenas y minoristas (delta por tamaño y CVD)")]
[Category(IndicatorCategories.OrderFlow)]
[Description("Separa el flujo agresivo en ballenas (≥ umbral USD) y minoristas (≤ umbral USD), con histogramas de delta y líneas de CVD acumulado.")]
public class WhaleMicroFlow : Indicator
{
    public enum FlowMode
    {
        [Display(Name = "Ballenas y minoristas juntos")] Both,
        [Display(Name = "Solo ballenas (Large Trade Delta)")] WhaleOnly,
        [Display(Name = "Solo minoristas (Micro Trade Flow)")] MicroOnly,
    }

    public enum FlowUnit
    {
        [Display(Name = "Dólares (USD)")] QuoteUsd,
        [Display(Name = "Monedas / contratos")] BaseCoin,
    }

    private readonly ValueDataSeries _whaleDelta = new("WDELTA", "Delta de ballenas")
    {
        VisualType = VisualMode.Histogram,
        Width = 3,
        ShowZeroValue = false,
    };

    private readonly ValueDataSeries _microDelta = new("MDELTA", "Delta minorista")
    {
        VisualType = VisualMode.Histogram,
        Width = 2,
        ShowZeroValue = false,
    };

    private readonly ValueDataSeries _whaleCvd = new("WCVD", "CVD de ballenas")
    {
        VisualType = VisualMode.Line,
        Color = Color.FromArgb(255, 86, 180, 255),
        Width = 2,
        ShowZeroValue = false,
    };

    private readonly ValueDataSeries _microCvd = new("MCVD", "CVD minorista")
    {
        VisualType = VisualMode.Line,
        Color = Color.FromArgb(255, 245, 189, 85),
        Width = 1,
        ShowZeroValue = false,
    };

    private FlowMode _mode = FlowMode.Both;
    private FlowUnit _unit = FlowUnit.QuoteUsd;
    private decimal _whaleMinUsd = 50_000m;
    private decimal _microMaxUsd = 1_000m;
    private bool _showCvd = true;
    private bool _resetDaily;
    private decimal _wCvdAcc;
    private decimal _mCvdAcc;
    private int _committedBar = -1;

    private static readonly Color ColWhaleBuy = Color.FromArgb(230, 38, 194, 129);
    private static readonly Color ColWhaleSell = Color.FromArgb(230, 240, 82, 90);
    private static readonly Color ColMicroBuy = Color.FromArgb(170, 102, 187, 106);
    private static readonly Color ColMicroSell = Color.FromArgb(170, 239, 154, 154);

    public WhaleMicroFlow() : base(true)
    {
        Panel = IndicatorDataProvider.NewPanel;
        DataSeries[0] = _whaleDelta;
        DataSeries.Add(_microDelta);
        DataSeries.Add(_whaleCvd);
        DataSeries.Add(_microCvd);
        LineSeries.Add(new LineSeries("Zero", "Cero") { Value = 0, Color = Color.FromArgb(120, 140, 140, 150), LineDashStyle = LineDashStyle.Dash });
    }

    [Display(Name = "Modo de flujo", GroupName = "Cálculo", Order = 10)]
    public FlowMode Mode { get => _mode; set { _mode = value; RecalculateValues(); } }

    [Display(Name = "Unidad de volumen", GroupName = "Cálculo", Order = 11)]
    public FlowUnit Unit { get => _unit; set { _unit = value; RecalculateValues(); } }

    [Display(Name = "Umbral mínimo de ballena (USD)", GroupName = "Filtro", Order = 20)]
    [Range(1000, 10_000_000)]
    public decimal WhaleMinUsd { get => _whaleMinUsd; set { _whaleMinUsd = Math.Max(100m, value); RecalculateValues(); } }

    [Display(Name = "Umbral máximo minorista (USD)", GroupName = "Filtro", Order = 21)]
    [Range(10, 100_000)]
    public decimal MicroMaxUsd { get => _microMaxUsd; set { _microMaxUsd = Math.Max(10m, value); RecalculateValues(); } }

    [Display(Name = "Mostrar CVD acumulado", GroupName = "Visualización", Order = 30)]
    public bool ShowCvd { get => _showCvd; set { _showCvd = value; RecalculateValues(); } }

    [Display(Name = "Reiniciar CVD cada sesión", GroupName = "Cálculo", Order = 31)]
    public bool ResetDaily { get => _resetDaily; set { _resetDaily = value; RecalculateValues(); } }

    protected override void OnRecalculate()
    {
        _wCvdAcc = 0;
        _mCvdAcc = 0;
        _committedBar = -1;
        bool showW = _mode != FlowMode.MicroOnly;
        bool showM = _mode != FlowMode.WhaleOnly;
        _whaleDelta.VisualType = showW ? VisualMode.Histogram : VisualMode.Hide;
        _microDelta.VisualType = showM ? VisualMode.Histogram : VisualMode.Hide;
        _whaleCvd.VisualType = _showCvd && showW ? VisualMode.Line : VisualMode.Hide;
        _microCvd.VisualType = _showCvd && showM ? VisualMode.Line : VisualMode.Hide;
    }

    public static (decimal WhaleDelta, decimal MicroDelta) ComputeBarTierDelta(
        IndicatorCandle candle,
        decimal whaleMinUsd,
        decimal microMaxUsd,
        bool inQuoteUsd)
    {
        decimal refPx = candle.Close > 0 ? candle.Close : candle.Open > 0 ? candle.Open : 1m;
        decimal wBuy = 0, wSell = 0, mBuy = 0, mSell = 0;
        var levels = candle.GetAllPriceLevels();
        bool anyLevel = false;

        foreach (var lv in levels)
        {
            anyLevel = true;
            decimal px = lv.Price > 0 ? lv.Price : refPx;
            decimal askNotional = lv.Ask * px;
            decimal bidNotional = lv.Bid * px;
            decimal askVal = inQuoteUsd ? askNotional : lv.Ask;
            decimal bidVal = inQuoteUsd ? bidNotional : lv.Bid;

            if (askNotional >= whaleMinUsd) wBuy += askVal;
            else if (askNotional > 0 && askNotional <= microMaxUsd) mBuy += askVal;

            if (bidNotional >= whaleMinUsd) wSell += bidVal;
            else if (bidNotional > 0 && bidNotional <= microMaxUsd) mSell += bidVal;
        }

        if (!anyLevel && candle.Volume > 0)
        {
            decimal buyQty = Math.Max(0m, (candle.Volume + candle.Delta) / 2m);
            decimal sellQty = Math.Max(0m, candle.Volume - buyQty);
            decimal buyNotional = buyQty * refPx;
            decimal sellNotional = sellQty * refPx;
            if (buyNotional >= whaleMinUsd) wBuy = inQuoteUsd ? buyNotional : buyQty;
            else if (buyNotional <= microMaxUsd) mBuy = inQuoteUsd ? buyNotional : buyQty;
            if (sellNotional >= whaleMinUsd) wSell = inQuoteUsd ? sellNotional : sellQty;
            else if (sellNotional <= microMaxUsd) mSell = inQuoteUsd ? sellNotional : sellQty;
        }

        return (wBuy - wSell, mBuy - mSell);
    }

    protected override void OnCalculate(int bar, decimal value)
    {
        if (bar == 0)
        {
            _wCvdAcc = 0;
            _mCvdAcc = 0;
            _committedBar = -1;
        }
        else if (_resetDaily && IsNewSession(bar) && bar > _committedBar)
        {
            _wCvdAcc = 0;
            _mCvdAcc = 0;
        }

        var c = GetCandle(bar);
        bool inQuote = _unit == FlowUnit.QuoteUsd;
        var (wDelta, mDelta) = ComputeBarTierDelta(c, _whaleMinUsd, _microMaxUsd, inQuote);

        _whaleDelta[bar] = wDelta;
        _whaleDelta.Colors[bar] = wDelta >= 0 ? ColWhaleBuy : ColWhaleSell;

        _microDelta[bar] = mDelta;
        _microDelta.Colors[bar] = mDelta >= 0 ? ColMicroBuy : ColMicroSell;

        decimal baseW = bar > 0 && !(_resetDaily && IsNewSession(bar)) ? _whaleCvd[bar - 1] : 0m;
        decimal baseM = bar > 0 && !(_resetDaily && IsNewSession(bar)) ? _microCvd[bar - 1] : 0m;
        _whaleCvd[bar] = baseW + wDelta;
        _microCvd[bar] = baseM + mDelta;

        if (bar < CurrentBar - 1 && bar > _committedBar)
        {
            _wCvdAcc = _whaleCvd[bar];
            _mCvdAcc = _microCvd[bar];
            _committedBar = bar;
        }
    }
}
