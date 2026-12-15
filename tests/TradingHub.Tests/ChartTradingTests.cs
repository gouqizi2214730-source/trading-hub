using System.Text.Json;
using SkiaSharp;
using TradingHub.Charting;
using TradingHub.Charting.Drawings;
using TradingHub.Charting.Rendering;
using TradingHub.Data;
using TradingHub.Feeds;
using TradingHub.Market;
using TradingHub.Trading;
using TradingHub.Trading.Statistics;

namespace TradingHub.Tests;

[Collection("StaticState")]
public sealed class ChartTradingTests
{
    private static readonly Instrument Btc = new() { Symbol = "BTCUSDT", FeedId = "sim", TickSize = 0.1m, VolumeStep = 0.001m, PointValue = 1m };
    private static readonly Instrument Es = new() { Symbol = "ES", FeedId = "sim", TickSize = 0.25m, VolumeStep = 1m, PointValue = 50m };
    private static readonly Instrument Nq = new() { Symbol = "NQ", FeedId = "sim", TickSize = 0.25m, VolumeStep = 1m, PointValue = 20m };
    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RiskSizing_FixedAmountAndPercent_RespectsPointValueAndFloorsToStep()
    {
        // Crypto: BTC entry 65000, SL 64500 (dist 500), fixed risk $100 -> qty = 0.200, R:R = 2.0
        var btcRes = OrderEntryService.CalculateRiskSizing(
            Btc, RiskSizingMode.FixedAmount, riskValue: 100m, accountEquity: 0m,
            entryPrice: 65_000m, stopPrice: 64_500m, targetPrice: 66_000m);
        Assert.True(btcRes.IsValid);
        Assert.Equal(0.200m, btcRes.Quantity);
        Assert.Equal(100m, btcRes.ActualRisk);
        Assert.Equal(200m, btcRes.RewardAmount);
        Assert.Equal(2m, btcRes.RiskRewardRatio);
        Assert.Equal(5000, btcRes.StopDistanceTicks);

        // CME ES futures (PointValue = 50, VolumeStep = 1): 5pt stop = $250/contract; $600 budget MUST floor to 2 ($500 <= $600)
        var esRes = OrderEntryService.CalculateRiskSizing(
            Es, RiskSizingMode.FixedAmount, riskValue: 600m, accountEquity: 0m,
            entryPrice: 5500m, stopPrice: 5495m, targetPrice: 5510m);
        Assert.True(esRes.IsValid);
        Assert.Equal(2m, esRes.Quantity);
        Assert.Equal(500m, esRes.ActualRisk);
        Assert.True(esRes.ActualRisk <= esRes.RiskBudget);
        Assert.Equal(1000m, esRes.RewardAmount);
        Assert.Equal(2m, esRes.RiskRewardRatio);

        // CME NQ futures (PointValue = 20): 1% of $50,000 ($500), 10pt stop ($200/contract) -> 2 contracts ($400 <= $500)
        var nqRes = OrderEntryService.CalculateRiskSizing(
            Nq, RiskSizingMode.PercentOfEquity, riskValue: 1m, accountEquity: 50_000m,
            entryPrice: 20_000m, stopPrice: 20_010m, targetPrice: 19_970m);
        Assert.True(nqRes.IsValid);
        Assert.Equal(2m, nqRes.Quantity);
        Assert.Equal(400m, nqRes.ActualRisk);
        Assert.Equal(3m, nqRes.RiskRewardRatio);

        // Budget below 1 contract risk on ES ($200 < $250) -> invalid with clear error
        var tooSmall = OrderEntryService.CalculateRiskSizing(
            Es, RiskSizingMode.FixedAmount, riskValue: 200m, accountEquity: 0m,
            entryPrice: 5500m, stopPrice: 5495m);
        Assert.False(tooSmall.IsValid);
        Assert.Equal(0m, tooSmall.Quantity);
        Assert.False(string.IsNullOrWhiteSpace(tooSmall.Error));

        // Stop == Entry -> invalid
        var eqStop = OrderEntryService.CalculateRiskSizing(
            Btc, RiskSizingMode.FixedAmount, 100m, 0m, 65_000m, 65_000m);
        Assert.False(eqStop.IsValid);
    }

    [Fact]
    public void RiskSizingByTicks_MatchesPriceSizingForFuturesAndCrypto()
    {
        // ES: 20 ticks = 5 points = $250/contract; $550 risk -> 2 contracts
        var esTicks = OrderEntryService.CalculateRiskSizingByTicks(
            Es, RiskSizingMode.FixedAmount, 550m, 0m, stopTicks: 20, targetTicks: 40, referencePrice: 5500m);
        Assert.True(esTicks.IsValid);
        Assert.Equal(2m, esTicks.Quantity);
        Assert.Equal(500m, esTicks.ActualRisk);
        Assert.Equal(2m, esTicks.RiskRewardRatio);

        // Zero ticks -> invalid
        var invalid = OrderEntryService.CalculateRiskSizingByTicks(
            Es, RiskSizingMode.FixedAmount, 550m, 0m, stopTicks: 0);
        Assert.False(invalid.IsValid);
    }

    [Fact]
    public void ChartDrawing_EffectiveQuantity_UsesPointValueAndFixedAmountMode()
    {
        var pos = new ChartDrawing
        {
            Kind = DrawingKind.LongPosition,
            AccountSize = 50_000m,
            RiskPercent = 1m,
            RiskMode = PositionRiskMode.Percent,
            Points =
            {
                new ChartPoint(T0, 5500),
                new ChartPoint(T0.AddMinutes(30), 5510),
                new ChartPoint(T0.AddMinutes(30), 5495),
            },
        };

        // 1% of $50,000 = $500; 5 pts * $50/pt = $250/contract -> 2 contracts (previously bugged at 100!)
        Assert.Equal(2m, pos.EffectiveQuantity(Es.VolumeStep, Es.PointValue));

        // Fixed dollar amount mode: $300 / $250 = 1.2 -> floors to 1 contract
        pos.RiskMode = PositionRiskMode.Amount;
        pos.RiskAmount = 300m;
        Assert.Equal(1m, pos.EffectiveQuantity(Es.VolumeStep, Es.PointValue));
    }

    [Fact]
    public void BracketManager_SubmitEntryWithExplicitBrackets_AndModifyOrder_WorksEndToEnd()
    {
        var (data, broker, brackets) = CreateSimEnv(Btc, 100m);
        try
        {
            // Intentionally keep brackets.Message unsubscribed to guard against null-conditional short-circuiting of PlaceBrackets
            // Enable a conflicting template to verify explicit brackets take precedence cleanly
            brackets.Template.Enabled = true;
            brackets.Template.StopTicks = 5;
            brackets.Template.Targets = new List<BracketTarget> { new() { Ticks = 10, Percent = 100 } };

            // 1. Resting Limit Buy @ 98.0 with explicit SL 96.0 and TP 104.0
            var (limitOrder, err) = brackets.SubmitEntryWithExplicitBrackets(
                OrderTypes.Limit, OrderDirections.Buy, 0.5m, 98.0m, stopPrice: 96.0m, targetPrice: 104.0m, comment: "Riesgo");
            Assert.NotNull(limitOrder);
            Assert.Equal("", err);
            Assert.Equal(OrderStates.Active, limitOrder!.State);
            var pb = brackets.PendingFor(limitOrder);
            Assert.NotNull(pb);
            Assert.Equal(96.0m, pb!.FixedStopPrice);
            Assert.Equal(104.0m, pb.FixedTargetPrice);

            // Modify price + quantity via ModifyOrder
            var modMsg = brackets.ModifyOrder(limitOrder, 98.5m, 0.75m);
            Assert.Contains("0.75", modMsg);
            Assert.Equal(98.5m, limitOrder.Price);
            Assert.Equal(0.75m, limitOrder.Unfilled);

            // Fill the Limit order by sending a trade through 98.0
            PushTrade(data, new Trade(9001, T0.AddMinutes(20), 98.0m, 2m, TradeSide.Sell));
            Assert.Equal(0.75m, broker.Position!.Volume);
            Assert.NotNull(brackets.StopLoss);
            Assert.Single(brackets.Targets);
            Assert.Equal(0.75m, brackets.StopLoss!.Unfilled);
            Assert.Equal(0.75m, brackets.Targets[0].Unfilled);

            // Flatten and test immediate Market fill with exact FixedStopPrice & FixedTargetPrice
            broker.Flatten();
            Assert.Equal(0m, broker.Position!.Volume);

            var (mktOrder, mktErr) = brackets.SubmitEntryWithExplicitBrackets(
                OrderTypes.Market, OrderDirections.Buy, 1.0m, 98.0m, stopPrice: 95.0m, targetPrice: 105.0m, comment: "Riesgo");
            Assert.NotNull(mktOrder);
            Assert.Equal("", mktErr);
            Assert.Equal(1.0m, broker.Position!.Volume);
            Assert.NotNull(brackets.StopLoss);
            Assert.Equal(95.0m, brackets.StopLoss!.TriggerPrice);
            Assert.Single(brackets.Targets);
            Assert.Equal(105.0m, brackets.Targets[0].Price);
        }
        finally
        {
            brackets.Dispose();
            broker.Dispose();
        }
    }

    [Fact]
    public void ChartController_DirectOrder_QuickPlus_InlineButtons_DragEsc_AndPositionOrderButton()
    {
        var (data, broker, brackets) = CreateSimEnv(Btc, 100m);
        using var model = new ChartModel(data, ChartPeriod.M1, new ChartSettings())
        {
            Account = broker,
            Brackets = brackets,
            Trading = broker,
        };
        var state = new ChartRenderState();
        var ctrl = new ChartController(model, state);
        using var renderer = new ChartRenderer();
        using var surface = SKSurface.Create(new SKImageInfo(900, 520));

        void Draw() => renderer.Render(surface.Canvas, model, 900, 520, state);

        try
        {
            Draw();
            var layout = model.LastLayout!;
            var main = layout.Main;

            // 1. Price-axis '+' quick-order button on hover (use prices comfortably inside the visible [98.5, 101.5] range)
            float hoverX = main.Rect.MidX;
            float hoverY = main.Y(99.5);
            ctrl.MouseMove(hoverX, hoverY, InputModifiers.None);
            Draw();
            Assert.NotNull(state.QuickOrderPlusButton);
            decimal quickPrice = 0m;
            ctrl.QuickOrderRequested += (px, _, _) => quickPrice = px;
            var plus = state.QuickOrderPlusButton!.Value;
            ctrl.MouseDown(plus.MidX, plus.MidY, PointerButton.Left, 1, InputModifiers.None);
            Assert.True(quickPrice > 0m);

            // 2. Alt+LeftClick below market -> Buy Limit; Shift+Alt+LeftClick above market -> Buy Stop
            (OrderTypes Type, OrderDirections Dir, decimal Price)? direct = null;
            ctrl.DirectOrderRequested += (t, d, px) => direct = (t, d, px);
            ctrl.MouseDown(hoverX, main.Y(99.0), PointerButton.Left, 1, InputModifiers.Alt);
            Assert.NotNull(direct);
            Assert.Equal(OrderTypes.Limit, direct!.Value.Type);
            Assert.Equal(OrderDirections.Buy, direct.Value.Dir);

            direct = null;
            ctrl.MouseDown(hoverX, main.Y(101.0), PointerButton.Left, 1, InputModifiers.Alt | InputModifiers.Shift);
            Assert.NotNull(direct);
            Assert.Equal(OrderTypes.Stop, direct!.Value.Type);
            Assert.Equal(OrderDirections.Buy, direct.Value.Dir);

            // 3. DirectOrder mode + plain click; Escape turns mode off
            ctrl.OrderMode = ChartOrderMode.DirectOrder;
            direct = null;
            ctrl.MouseDown(hoverX, main.Y(101.0), PointerButton.Left, 1, InputModifiers.None);
            Assert.NotNull(direct);
            Assert.Equal(OrderTypes.Limit, direct!.Value.Type);
            Assert.Equal(OrderDirections.Sell, direct.Value.Dir);
            Assert.True(ctrl.KeyDown("Escape", InputModifiers.None));
            Assert.Equal(ChartOrderMode.Off, ctrl.OrderMode);

            // 4. RiskLong mode drop -> raises event and resets mode
            ChartOrderMode? droppedMode = null;
            ctrl.RiskPositionDropRequested += (m, _, _) => droppedMode = m;
            ctrl.OrderMode = ChartOrderMode.RiskLong;
            ctrl.MouseDown(hoverX, main.Y(99.5), PointerButton.Left, 1, InputModifiers.None);
            Assert.Equal(ChartOrderMode.RiskLong, droppedMode);
            Assert.Equal(ChartOrderMode.Off, ctrl.OrderMode);

            // 5. Active order pill: drag + Escape cancels cleanly, drag + release fires OrderDragged, double-click fires OrderEditRequested, × fires OrderCancelRequested
            var lim = broker.Limit(OrderDirections.Buy, 0.5m, 99.0m);
            Draw();
            var pill = Assert.Single(state.OrderPills);
            Assert.Same(lim, pill.Order);

            // Drag + Escape cancels without firing OrderDragged
            Order? draggedOrder = null;
            decimal draggedTo = 0m;
            ctrl.OrderDragged += (o, px) => { draggedOrder = o; draggedTo = px; };
            ctrl.MouseDown(pill.Rect.MidX, pill.Rect.MidY, PointerButton.Left, 1, InputModifiers.None);
            ctrl.MouseMove(pill.Rect.MidX, main.Y(98.7), InputModifiers.None);
            Assert.Same(lim, state.DragOrder);
            Assert.True(ctrl.KeyDown("Escape", InputModifiers.None));
            Assert.Null(state.DragOrder);
            ctrl.MouseUp(pill.Rect.MidX, main.Y(98.7), PointerButton.Left, InputModifiers.None);
            Assert.Null(draggedOrder);

            // Drag + Release commits
            Draw();
            pill = Assert.Single(state.OrderPills);
            ctrl.MouseDown(pill.Rect.MidX, pill.Rect.MidY, PointerButton.Left, 1, InputModifiers.None);
            ctrl.MouseMove(pill.Rect.MidX, main.Y(98.7), InputModifiers.None);
            ctrl.MouseUp(pill.Rect.MidX, main.Y(98.7), PointerButton.Left, InputModifiers.None);
            Assert.Same(lim, draggedOrder);
            Assert.True(draggedTo < 99.0m);

            // Double-click order pill -> OrderEditRequested
            Order? editOrder = null;
            ctrl.OrderEditRequested += o => editOrder = o;
            Draw();
            pill = Assert.Single(state.OrderPills);
            ctrl.MouseDown(pill.Rect.MidX, pill.Rect.MidY, PointerButton.Left, 2, InputModifiers.None);
            Assert.Same(lim, editOrder);

            // Inline × button on order pill -> OrderCancelRequested
            Order? cancelOrder = null;
            ctrl.OrderCancelRequested += o => cancelOrder = o;
            var cancelBtn = state.TradingActions.Single(a => a.Action == ChartPillAction.CancelOrder && ReferenceEquals(a.Order, lim));
            ctrl.MouseDown(cancelBtn.Rect.MidX, cancelBtn.Rect.MidY, PointerButton.Left, 1, InputModifiers.None);
            Assert.Same(lim, cancelOrder);
            broker.Cancel(lim);

            // 6. Open position inline buttons: × Close, BE Breakeven, ⇄ Reverse
            broker.Market(OrderDirections.Buy, 0.5m);
            Draw();
            var actionsHit = new List<ChartPillAction>();
            ctrl.PositionActionRequested += a => actionsHit.Add(a);
            foreach (var kind in new[] { ChartPillAction.ClosePosition, ChartPillAction.BreakevenPosition, ChartPillAction.ReversePosition })
            {
                var hit = state.TradingActions.Single(a => a.Action == kind);
                ctrl.MouseDown(hit.Rect.MidX, hit.Rect.MidY, PointerButton.Left, 1, InputModifiers.None);
            }
            Assert.Equal(new[] { ChartPillAction.ClosePosition, ChartPillAction.BreakevenPosition, ChartPillAction.ReversePosition }, actionsHit);
            broker.Flatten();

            // 7. Selected LongPosition drawing inline "Orden" button -> PositionDrawingOrderRequested
            var posDrawing = new ChartDrawing
            {
                Kind = DrawingKind.LongPosition,
                Selected = true,
                RiskMode = PositionRiskMode.Amount,
                RiskAmount = 100m,
                Points =
                {
                    new ChartPoint(T0.AddMinutes(5), 99.8),
                    new ChartPoint(T0.AddMinutes(12), 101.2),
                    new ChartPoint(T0.AddMinutes(12), 98.8),
                },
            };
            model.Drawings.Add(posDrawing);
            Draw();
            var btnRect = posDrawing.PositionOrderButtonRect(model.Series);
            Assert.NotNull(btnRect);
            ChartDrawing? requestedPos = null;
            ctrl.PositionDrawingOrderRequested += d => requestedPos = d;
            ctrl.MouseDown(btnRect!.Value.MidX, btnRect.Value.MidY, PointerButton.Left, 1, InputModifiers.None);
            Assert.Same(posDrawing, requestedPos);
        }
        finally
        {
            brackets.Dispose();
            broker.Dispose();
        }
    }

    [Fact]
    public void LocalizationFiles_AreValidJsonAndContainChartTradingStrings()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach (var file in new[] { "en.json", "zh-CN.json" })
        {
            var path = Path.Combine(root, "src", "TradingHub.App", "Localization", file);
            Assert.True(File.Exists(path), $"Missing localization file: {path}");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(doc.RootElement.TryGetProperty("Por riesgo", out _), $"Missing 'Por riesgo' in {file}");
            Assert.True(doc.RootElement.TryGetProperty("Orden Compra ▸", out _), $"Missing 'Orden Compra ▸' in {file}");
            Assert.True(doc.RootElement.TryGetProperty("Ejecutar orden por riesgo (Entrada + SL + TP)", out _), $"Missing risk order menu in {file}");
            Assert.True(doc.RootElement.TryGetProperty("Modificar precio y cantidad…", out _), $"Missing edit order menu in {file}");
        }
    }

    private static void PushTrade(InstrumentData data, Trade trade)
    {
        int start = data.Trades.Count;
        data.Trades.Add(trade);
        var field = typeof(InstrumentData).GetField("TradesAppended", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        ((Action<int, int>?)field!.GetValue(data))?.Invoke(start, 1);
    }

    private static (InstrumentData Data, SimBroker Broker, BracketManager Brackets) CreateSimEnv(Instrument inst, decimal basePrice)
    {
        var data = new InstrumentData(inst, new SimulatedFeed());
        for (int i = 0; i < 15; i++)
        {
            decimal px = basePrice + ((i % 3) - 1) * 1.5m;
            data.Trades.Add(new Trade(i + 1, T0.AddMinutes(i), px, 1m, i % 2 == 0 ? TradeSide.Buy : TradeSide.Sell));
        }
        data.Trades.Add(new Trade(100, T0.AddMinutes(15), basePrice, 1m, TradeSide.Buy));
        var portfolio = new Portfolio { AccountID = "SIM-TEST", Name = "Sim", BeginBalance = 10_000m, Balance = 10_000m };
        var stats = new TradingStatistics();
        var broker = new SimBroker(data, portfolio, stats);
        var brackets = new BracketManager(broker);
        return (data, broker, brackets);
    }
}
