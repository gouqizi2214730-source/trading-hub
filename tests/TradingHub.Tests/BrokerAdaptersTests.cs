using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingHub.App.Services;
using TradingHub.Data;
using TradingHub.Feeds;
using TradingHub.Feeds.Alpaca;
using TradingHub.Feeds.Exness;
using TradingHub.Feeds.InteractiveBrokers;
using TradingHub.Feeds.Oanda;
using TradingHub.Feeds.Tradier;
using TradingHub.Feeds.Venues;
using TradingHub.Market;
using TradingHub.Trading;

namespace TradingHub.Tests;

public class BrokerAdaptersTests
{
    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body);

    private sealed class MockHandler(Func<RecordedRequest, (HttpStatusCode Status, string Json)> responder) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
            var rec = new RecordedRequest(request.Method, request.RequestUri!, headers, body);
            Requests.Add(rec);
            var (status, json) = responder(rec);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static Instrument Inst(string sym, decimal tick = 0.01m, decimal step = 0.01m, string feed = "test") =>
        new() { Symbol = sym, FeedId = feed, TickSize = tick, VolumeStep = step, BaseAsset = sym, QuoteAsset = "USD" };

    [Fact]
    public void Firmas_hmac_de_okx_bitget_y_gate_coinciden_con_los_vectores()
    {
        // OKX: Base64(HMAC-SHA256(ts + METHOD + path + body))
        string okxMsg = "2026-01-01T00:00:00.000ZPOST/api/v5/trade/order{\"instId\":\"BTC-USDT-SWAP\"}";
        string okxExpected = Convert.ToBase64String(new HMACSHA256(Encoding.UTF8.GetBytes("sec")).ComputeHash(Encoding.UTF8.GetBytes(okxMsg)));
        Assert.Equal(okxExpected, OkxAccountClient.Sign("sec", "2026-01-01T00:00:00.000Z", "post", "/api/v5/trade/order", "{\"instId\":\"BTC-USDT-SWAP\"}"));

        // Bitget: Base64(HMAC-SHA256(tsMs + METHOD + pathWithQuery + body))
        string bgMsg = "1700000000000GET/api/v2/mix/account/accounts?productType=SUSDT-FUTURES";
        string bgExpected = Convert.ToBase64String(new HMACSHA256(Encoding.UTF8.GetBytes("bsec")).ComputeHash(Encoding.UTF8.GetBytes(bgMsg)));
        Assert.Equal(bgExpected, BitgetAccountClient.Sign("bsec", "1700000000000", "get", "/api/v2/mix/account/accounts?productType=SUSDT-FUTURES", ""));

        // Gate v4: hex(HMAC-SHA512("METHOD\npath\nquery\nsha512(body)\nts"))
        string body = "{\"contract\":\"BTC_USDT\"}";
        string hash = Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        string gatePayload = $"POST\n/api/v4/futures/usdt/orders\n\n{hash}\n1700000000";
        string gateExpected = Convert.ToHexString(new HMACSHA512(Encoding.UTF8.GetBytes("gsec")).ComputeHash(Encoding.UTF8.GetBytes(gatePayload))).ToLowerInvariant();
        Assert.Equal(gateExpected, GateAccountClient.Sign("gsec", "post", "/api/v4/futures/usdt/orders", "", body, "1700000000"));
    }

    [Fact]
    public async Task Okx_convierte_ctval_envia_header_demo_y_opera()
    {
        var handler = new MockHandler(req => req.Uri.AbsolutePath switch
        {
            "/api/v5/public/instruments" => (HttpStatusCode.OK, """{"code":"0","data":[{"instId":"BTC-USDT-SWAP","ctVal":"0.01"}]}"""),
            "/api/v5/account/balance" => (HttpStatusCode.OK, """{"code":"0","data":[{"totalEq":"5200.5","availEq":"4100","details":[{"upl":"120.5"}]}]}"""),
            "/api/v5/account/positions" => (HttpStatusCode.OK, """{"code":"0","data":[{"pos":"15","posSide":"net","avgPx":"80000","upl":"50"}]}"""),
            "/api/v5/trade/order" => (HttpStatusCode.OK, """{"code":"0","data":[{"ordId":"okx-101"}]}"""),
            "/api/v5/trade/amend-order" => (HttpStatusCode.OK, """{"code":"0","data":[{"ordId":"okx-101"}]}"""),
            "/api/v5/trade/cancel-order" => (HttpStatusCode.OK, """{"code":"0","data":[{"ordId":"okx-101"}]}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });

        using var client = new OkxAccountClient(new OkxAccountSettings
        {
            Demo = true,
            ApiKey = "k",
            ApiSecret = "s",
            Passphrase = "p",
            BaseUrl = "https://mock.okx",
        }, handler);
        Assert.False(client.IsReal);

        var w = await client.GetWalletAsync(CancellationToken.None);
        Assert.Equal(5200.5m, w!.Equity);
        Assert.Equal(120.5m, w.UnrealizedPnl);

        var pos = await client.GetPositionAsync("BTC-USDT-SWAP", CancellationToken.None);
        Assert.Equal(0.15m, pos!.Size);

        var inst = Inst("BTC-USDT-SWAP", 0.1m, 0.01m);
        string oid = await client.PlaceOrderAsync(inst, OrderDirections.Buy, OrderTypes.Limit, 0.25m, 79500m, false, "cid1", 80000m, CancellationToken.None);
        Assert.Equal("okx-101", oid);
        var placeReq = handler.Requests.Last();
        Assert.Equal("1", placeReq.Headers["x-simulated-trading"]);
        Assert.Contains("\"sz\":\"25\"", placeReq.Body);

        var ord = new Order { ExchangeOrderId = oid, Direction = OrderDirections.Buy, Type = OrderTypes.Limit };
        await client.ModifyOrderAsync(inst, ord, 79600m, 0.30m, quantityChanged: true, CancellationToken.None);
        Assert.Contains("\"newSz\":\"30\"", handler.Requests.Last().Body);

        await client.CancelOrderAsync("BTC-USDT-SWAP", oid, CancellationToken.None);
        Assert.Equal("/api/v5/trade/cancel-order", handler.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task Bitget_y_gate_respetan_demo_paptrading_multiplicador_y_prefijo_t()
    {
        var bgHandler = new MockHandler(req => req.Uri.AbsolutePath switch
        {
            "/api/v2/mix/account/accounts" => (HttpStatusCode.OK, """{"code":"00000","data":[{"accountEquity":"3000","available":"2500","unrealizedPL":"100"}]}"""),
            "/api/v2/mix/order/place-order" => (HttpStatusCode.OK, """{"code":"00000","data":{"orderId":"bg-9"}}"""),
            "/api/v2/mix/order/modify-order" => (HttpStatusCode.OK, """{"code":"00000","data":{"orderId":"bg-10"}}"""),
            "/api/v2/mix/order/cancel-order" => (HttpStatusCode.OK, """{"code":"00000","data":{"orderId":"bg-10"}}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        using var bg = new BitgetAccountClient(new BitgetAccountSettings
        {
            Demo = true,
            ApiKey = "k",
            ApiSecret = "s",
            Passphrase = "p",
            BaseUrl = "https://mock.bitget",
        }, bgHandler);
        var bw = await bg.GetWalletAsync(CancellationToken.None);
        Assert.Equal(3000m, bw!.Equity);
        Assert.Equal("1", bgHandler.Requests[0].Headers["paptrading"]);
        Assert.Contains("productType=SUSDT-FUTURES", bgHandler.Requests[0].Uri.Query);
        string bgId = await bg.PlaceOrderAsync(Inst("BTCUSDT"), OrderDirections.Sell, OrderTypes.Limit, 0.05m, 81000m, false, "c1", 80000m, CancellationToken.None);
        Assert.Equal("bg-9", bgId);
        string? newBgId = await bg.ModifyOrderAsync(Inst("BTCUSDT"), new Order { ExchangeOrderId = bgId, Direction = OrderDirections.Sell, Type = OrderTypes.Limit }, 81100m, 0.05m, false, CancellationToken.None);
        Assert.Equal("bg-10", newBgId);
        await bg.CancelOrderAsync("BTCUSDT", "bg-10", CancellationToken.None);

        var gateHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("GET", "/api/v4/futures/usdt/contracts/BTC_USDT") => (HttpStatusCode.OK, """{"name":"BTC_USDT","quanto_multiplier":"0.0001"}"""),
            ("GET", "/api/v4/futures/usdt/accounts") => (HttpStatusCode.OK, """{"total":"1000","available":"800","unrealised_pnl":"-50"}"""),
            ("POST", "/api/v4/futures/usdt/orders") => (HttpStatusCode.OK, """{"id":"g-77"}"""),
            ("GET", "/api/v4/futures/usdt/orders") => (HttpStatusCode.OK, """[{"id":"g-77","text":"t-kvp42","size":-1000,"left":-1000,"price":"81000","is_reduce_only":false}]"""),
            ("DELETE", "/api/v4/futures/usdt/orders/g-77") => (HttpStatusCode.OK, "{}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        using var gate = new GateAccountClient(new GateAccountSettings { Testnet = true, ApiKey = "k", ApiSecret = "s", BaseUrl = "https://mock.gate" }, gateHandler);
        var gw = await gate.GetWalletAsync(CancellationToken.None);
        Assert.Equal(950m, gw!.Equity);
        string gid = await gate.PlaceOrderAsync(Inst("BTC_USDT"), OrderDirections.Sell, OrderTypes.Limit, 0.1m, 81000m, false, "kvp42", 80000m, CancellationToken.None);
        Assert.Equal("g-77", gid);
        var gPost = gateHandler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Contains("\"size\":-1000", gPost.Body);
        Assert.Contains("\"text\":\"t-kvp42\"", gPost.Body);
        var open = await gate.GetOpenOrdersAsync("BTC_USDT", CancellationToken.None);
        Assert.Equal("kvp42", open[0].ClientId);
        Assert.Equal(0.1m, open[0].Quantity);
        Assert.False(open[0].Buy);
        await gate.CancelOrderAsync("BTC_USDT", gid, CancellationToken.None);
    }

    [Fact]
    public async Task Exness_funciona_en_puente_local_mt5_y_en_metaapi_con_reemplazo_por_volumen()
    {
        // Local MT5 bridge
        var localHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("GET", "/symbols") => (HttpStatusCode.OK, """[{"symbol":"XAUUSDm","digits":2,"tickSize":0.01,"volumeStep":0.01,"contractSize":100,"currencyBase":"XAU","currencyProfit":"USD"}]"""),
            ("GET", "/candles") => (HttpStatusCode.OK, """[{"timeMs":1730000000000,"open":2700,"high":2705,"low":2698,"close":2703,"volume":45}]"""),
            ("GET", "/account") => (HttpStatusCode.OK, """{"equity":10250,"balance":10000,"marginFree":9000,"profit":250}"""),
            ("GET", "/positions") => (HttpStatusCode.OK, """[{"symbol":"XAUUSDm","size":0.5,"avgPrice":2690,"profit":250}]"""),
            ("POST", "/order") => (HttpStatusCode.OK, """{"orderId":"55501"}"""),
            ("PUT", "/order/55501") => (HttpStatusCode.OK, """{"orderId":"55502"}"""),
            ("POST", "/close") => (HttpStatusCode.OK, """{"closed":1}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var localSettings = new ExnessSettings { Mode = ExnessMode.LocalMt5Bridge, BridgeUrl = "http://127.0.0.1:18555", Token = "tok" };
        using var localFeed = new ExnessFeed(localSettings, "exness", localHandler);
        var syms = await localFeed.GetInstrumentsAsync(CancellationToken.None);
        Assert.Single(syms);
        Assert.Equal(100m, syms[0].PointValue);
        Assert.Equal("Bearer tok", localHandler.Requests[0].Headers["Authorization"]);

        var bars = new List<Kline>();
        await localFeed.LoadKlinesAsync(syms[0], new DateTime(2024, 10, 26, 0, 0, 0, DateTimeKind.Utc), new DateTime(2024, 10, 28, 0, 0, 0, DateTimeKind.Utc), 1, 0m,
            b => { bars.AddRange(b); return true; }, null, CancellationToken.None);
        Assert.Single(bars);
        Assert.Equal(2703m, bars[0].Close);

        using var localAcc = new ExnessAccountClient(localSettings, localHandler);
        Assert.Equal(10250m, (await localAcc.GetWalletAsync(CancellationToken.None))!.Equity);
        Assert.Equal(0.5m, (await localAcc.GetPositionAsync("XAUUSDm", CancellationToken.None))!.Size);
        string tid = await localAcc.PlaceOrderAsync(syms[0], OrderDirections.Buy, OrderTypes.Limit, 0.1m, 2680m, false, "c", 2700m, CancellationToken.None);
        Assert.Equal("55501", tid);
        string? rep = await localAcc.ModifyOrderAsync(syms[0], new Order { ExchangeOrderId = tid, Direction = OrderDirections.Buy, Type = OrderTypes.Limit }, 2685m, 0.2m, quantityChanged: true, CancellationToken.None);
        Assert.Equal("55502", rep);
        Assert.True(await localAcc.TryClosePositionAsync(syms[0], CancellationToken.None));

        // MetaApi cloud (verify host routing + cancel-replace on quantityChanged)
        var cloudHandler = new MockHandler(req =>
        {
            if (req.Uri.AbsolutePath.EndsWith("/candles", StringComparison.Ordinal))
                return (HttpStatusCode.OK, """[{"time":"2026-01-01T00:05:00.000Z","open":2700,"high":2702,"low":2699,"close":2701,"tickVolume":12}]""");
            if (req.Method == HttpMethod.Post && req.Uri.AbsolutePath.EndsWith("/trade", StringComparison.Ordinal))
            {
                if (req.Body.Contains("ORDER_CANCEL")) return (HttpStatusCode.OK, """{"stringCode":"TRADE_RETCODE_DONE"}""");
                if (req.Body.Contains("ORDER_MODIFY")) return (HttpStatusCode.OK, """{"orderId":"ma-1"}""");
                return (HttpStatusCode.OK, """{"orderId":"ma-2"}""");
            }
            return (HttpStatusCode.NotFound, "{}");
        });
        var cloudSettings = new ExnessSettings { Mode = ExnessMode.MetaApi, MetaApiRegion = "singapore", MetaApiAccountId = "acc-guid", Token = "jwt-tok" };
        using var cloudFeed = new ExnessFeed(cloudSettings, "exness-cloud", cloudHandler);
        var cBars = new List<Kline>();
        await cloudFeed.LoadKlinesAsync(syms[0], new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 10, 0, DateTimeKind.Utc), 1, 0m,
            b => { cBars.AddRange(b); return true; }, null, CancellationToken.None);
        Assert.Equal("mt-market-data-client-api-v1.singapore.agiliumtrade.ai", cloudHandler.Requests[0].Uri.Host);
        Assert.Equal("jwt-tok", cloudHandler.Requests[0].Headers["auth-token"]);
        Assert.Single(cBars);

        using var cloudAcc = new ExnessAccountClient(cloudSettings, cloudHandler);
        var maOrder = new Order { ExchangeOrderId = "ma-1", Direction = OrderDirections.Buy, Type = OrderTypes.Limit };
        await cloudAcc.ModifyOrderAsync(syms[0], maOrder, 2690m, 0.1m, quantityChanged: false, CancellationToken.None);
        Assert.Equal("mt-client-api-v1.singapore.agiliumtrade.ai", cloudHandler.Requests.Last().Uri.Host);
        Assert.Contains("ORDER_MODIFY", cloudHandler.Requests.Last().Body);

        string? replaced = await cloudAcc.ModifyOrderAsync(syms[0], maOrder, 2691m, 0.3m, quantityChanged: true, CancellationToken.None);
        Assert.Equal("ma-2", replaced);
        Assert.Contains("ORDER_CANCEL", cloudHandler.Requests[^2].Body);
        Assert.Contains("ORDER_TYPE_BUY_LIMIT", cloudHandler.Requests[^1].Body);
    }

    [Fact]
    public async Task Alpaca_y_oanda_operan_reemplazan_y_cierran_solo_el_lado_activo()
    {
        var aHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("GET", "/v2/account") => (HttpStatusCode.OK, """{"account_number":"PA1","status":"ACTIVE","equity":"25000","cash":"15000","buying_power":"50000"}"""),
            ("POST", "/v2/orders") => (HttpStatusCode.OK, """{"id":"alp-1"}"""),
            ("PATCH", "/v2/orders/alp-1") => (HttpStatusCode.OK, """{"id":"alp-2"}"""),
            ("DELETE", "/v2/positions/AAPL") => (HttpStatusCode.OK, "{}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        using var alpLive = new AlpacaAccountClient(new AlpacaSettings { Paper = false, KeyId = "ak", Secret = "as" }, aHandler);
        Assert.Equal("https://api.alpaca.markets", alpLive.BaseUrl);
        Assert.True(alpLive.IsReal);
        using var alp = new AlpacaAccountClient(new AlpacaSettings { Paper = true, KeyId = "ak", Secret = "as" }, aHandler);
        Assert.Equal("https://paper-api.alpaca.markets", alp.BaseUrl);
        Assert.Equal(25000m, (await alp.GetWalletAsync(CancellationToken.None))!.Equity);
        Assert.Equal("ak", aHandler.Requests[0].Headers["APCA-API-KEY-ID"]);
        string aid = await alp.PlaceOrderAsync(Inst("AAPL"), OrderDirections.Buy, OrderTypes.Limit, 10m, 180m, false, "c1", 182m, CancellationToken.None);
        Assert.Equal("alp-1", aid);
        string? repAid = await alp.ModifyOrderAsync(Inst("AAPL"), new Order { ExchangeOrderId = aid, Direction = OrderDirections.Buy, Type = OrderTypes.Limit }, 181m, 12m, true, CancellationToken.None);
        Assert.Equal("alp-2", repAid);
        Assert.True(await alp.TryClosePositionAsync(Inst("AAPL"), CancellationToken.None));

        var oHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("GET", "/v3/accounts") => (HttpStatusCode.OK, """{"accounts":[{"id":"101-001-99"}]}"""),
            ("GET", "/v3/accounts/101-001-99/summary") => (HttpStatusCode.OK, """{"account":{"NAV":"12000","marginAvailable":"11000","unrealizedPL":"150","balance":"11850"}}"""),
            ("POST", "/v3/accounts/101-001-99/orders") => (HttpStatusCode.Created, """{"orderCreateTransaction":{"id":"401"}}"""),
            ("PUT", "/v3/accounts/101-001-99/orders/401") => (HttpStatusCode.OK, """{"orderCancelTransaction":{"reason":"CLIENT_REQUEST_REPLACED"},"orderCreateTransaction":{"id":"402"}}"""),
            ("GET", "/v3/accounts/101-001-99/positions/EUR_USD") => (HttpStatusCode.OK, """{"position":{"instrument":"EUR_USD","long":{"units":"1000","averagePrice":"1.08"},"short":{"units":"0"},"unrealizedPL":"12"}}"""),
            ("PUT", "/v3/accounts/101-001-99/positions/EUR_USD/close") => (HttpStatusCode.OK, "{}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        using var oanda = new OandaAccountClient(new OandaSettings { Practice = true, Token = "otok" }, oHandler);
        Assert.Equal(12000m, (await oanda.GetWalletAsync(CancellationToken.None))!.Equity);
        string oid = await oanda.PlaceOrderAsync(Inst("EUR_USD", 0.0001m, 1m), OrderDirections.Sell, OrderTypes.Limit, 500m, 1.09m, false, "oc1", 1.08m, CancellationToken.None);
        Assert.Equal("401", oid);
        Assert.Contains("\"units\":\"-500\"", oHandler.Requests.Last().Body);
        string? repOid = await oanda.ModifyOrderAsync(Inst("EUR_USD", 0.0001m, 1m), new Order { ExchangeOrderId = oid, Direction = OrderDirections.Sell, Type = OrderTypes.Limit }, 1.095m, 500m, false, CancellationToken.None);
        Assert.Equal("402", repOid);
        Assert.True(await oanda.TryClosePositionAsync(Inst("EUR_USD", 0.0001m, 1m), CancellationToken.None));
        var closeBody = oHandler.Requests.Last().Body;
        Assert.Contains("\"longUnits\":\"ALL\"", closeBody);
        Assert.DoesNotContain("shortUnits", closeBody);
    }

    [Fact]
    public async Task Ibkr_y_tradier_resuelven_contratos_confirman_avisos_y_eligen_lado()
    {
        Assert.True(IbSettings.IsLoopbackHost("127.0.0.1"));
        Assert.True(IbSettings.IsLoopbackHost("localhost"));
        Assert.False(IbSettings.IsLoopbackHost("example.com"));

        var ibHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("POST", "/v1/api/tickle") => (HttpStatusCode.OK, """{"session":"ok"}"""),
            ("GET", "/v1/api/iserver/accounts") => (HttpStatusCode.OK, """{"accounts":["DU12345"],"selectedAccount":"DU12345"}"""),
            ("GET", "/v1/api/iserver/secdef/search") => (HttpStatusCode.OK, """[{"conid":265598,"symbol":"AAPL","sections":[{"secType":"STK"}]}]"""),
            ("GET", "/v1/api/portfolio/DU12345/summary") => (HttpStatusCode.OK, """{"netliquidation":{"amount":100000},"availablefunds":{"amount":80000},"totalcashvalue":{"amount":50000}}"""),
            ("POST", "/v1/api/iserver/account/DU12345/orders") => (HttpStatusCode.OK, """[{"id":"reply-7","message":["Confirm price?"]}]"""),
            ("POST", "/v1/api/iserver/reply/reply-7") => (HttpStatusCode.OK, """[{"order_id":"ib-9001"}]"""),
            ("GET", "/v1/api/iserver/marketdata/history") => (HttpStatusCode.OK, """{"data":[{"t":1735689600000,"o":250,"h":252,"l":249,"c":251,"v":1000}]}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var ibSettings = new IbSettings { Host = "127.0.0.1", Port = 5000, Paper = true };
        using var ibAcc = new IbAccountClient(ibSettings, ibHandler);
        Assert.Equal(100000m, (await ibAcc.GetWalletAsync(CancellationToken.None))!.Equity);
        string ibid = await ibAcc.PlaceOrderAsync(Inst("AAPL"), OrderDirections.Buy, OrderTypes.Limit, 5m, 245m, false, "ic1", 250m, CancellationToken.None);
        Assert.Equal("ib-9001", ibid);

        using var ibFeed = new IbClientPortalFeed(ibSettings, "ibkr", ibHandler);
        var ibBars = new List<Kline>();
        await ibFeed.LoadKlinesAsync(Inst("AAPL"), new DateTime(2024, 12, 31, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc), 1, 0m,
            b => { ibBars.AddRange(b); return true; }, null, CancellationToken.None);
        Assert.Single(ibBars);
        Assert.Equal(251m, ibBars[0].Close);

        // TradierJson OneOrMany
        using (var d1 = JsonDocument.Parse("""{"x":{"a":1}}""")) Assert.Single(TradierJson.OneOrMany(d1.RootElement, "x"));
        using (var d2 = JsonDocument.Parse("""{"x":[{"a":1},{"a":2}]}""")) Assert.Equal(2, TradierJson.OneOrMany(d2.RootElement, "x").Count());
        using (var d3 = JsonDocument.Parse("""{"x":"null"}""")) Assert.Empty(TradierJson.OneOrMany(d3.RootElement, "x"));

        string posJson = """{"positions":"null"}""";
        var trHandler = new MockHandler(req => (req.Method.Method, req.Uri.AbsolutePath) switch
        {
            ("GET", "/v1/user/profile") => (HttpStatusCode.OK, """{"profile":{"account":{"account_number":"VA123"}}}"""),
            ("GET", "/v1/accounts/VA123/balances") => (HttpStatusCode.OK, """{"balances":{"total_equity":15000,"total_cash":10000,"open_pl":200}}"""),
            ("GET", "/v1/accounts/VA123/positions") => (HttpStatusCode.OK, posJson),
            ("POST", "/v1/accounts/VA123/orders") => (HttpStatusCode.OK, """{"order":{"id":701}}"""),
            ("DELETE", "/v1/accounts/VA123/orders/701") => (HttpStatusCode.OK, "{}"),
            ("GET", "/v1/markets/timesales") => (HttpStatusCode.OK, """{"series":{"data":{"timestamp":1735689600,"open":100,"high":101,"low":99,"close":100.5,"volume":50}}}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var trSettings = new TradierSettings { Sandbox = true, Token = "ttok" };
        using var trAcc = new TradierAccountClient(trSettings, trHandler);
        Assert.Equal(15000m, (await trAcc.GetWalletAsync(CancellationToken.None))!.Equity);
        await trAcc.PlaceOrderAsync(Inst("MSFT"), OrderDirections.Sell, OrderTypes.Limit, 2m, 420m, false, "t1", 415m, CancellationToken.None);
        Assert.Contains("side=sell_short", trHandler.Requests.Last().Body);

        posJson = """{"positions":{"position":{"symbol":"MSFT","quantity":5,"cost_basis":2000}}}""";
        await trAcc.PlaceOrderAsync(Inst("MSFT"), OrderDirections.Sell, OrderTypes.Limit, 2m, 430m, false, "t2", 425m, CancellationToken.None);
        Assert.Contains("side=sell&", trHandler.Requests.Last().Body + "&");

        using var trFeed = new TradierFeed(trSettings, trHandler);
        var trBars = new List<Kline>();
        await trFeed.LoadKlinesAsync(Inst("MSFT"), new DateTime(2024, 12, 31, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc), 1, 0m,
            b => { trBars.AddRange(b); return true; }, null, CancellationToken.None);
        Assert.Single(trBars);
    }

    private sealed class StubAdapter : IRestBrokerAdapter
    {
        public bool FailModify { get; set; }
        public string? NextReplaceId { get; set; }
        public bool LastQuantityChanged { get; private set; }
        public BrokerWallet? Wallet { get; set; } = new(50000m, 40000m, 100m, 49900m);
        public List<BrokerOpenOrder> Open { get; } = new();

        public string BrokerTag => "Stub";
        public bool IsReal => false;
        public Task<BrokerWallet?> GetWalletAsync(CancellationToken ct) => Task.FromResult(Wallet);
        public Task<BrokerPosition?> GetPositionAsync(string symbol, CancellationToken ct) => Task.FromResult<BrokerPosition?>(null);
        public Task<IReadOnlyList<BrokerOpenOrder>> GetOpenOrdersAsync(string symbol, CancellationToken ct) => Task.FromResult<IReadOnlyList<BrokerOpenOrder>>(Open.ToList());
        public Task<BrokerOrderResult?> GetOrderResultAsync(string symbol, string orderId, CancellationToken ct) => Task.FromResult<BrokerOrderResult?>(null);
        public Task<string> PlaceOrderAsync(Instrument instrument, OrderDirections dir, OrderTypes type, decimal qty, decimal price, bool reduceOnly, string clientId, decimal lastPrice, CancellationToken ct)
            => Task.FromResult("stub-1");

        public Task<string?> ModifyOrderAsync(Instrument instrument, Order order, decimal newPrice, decimal newQuantity, bool quantityChanged, CancellationToken ct)
        {
            LastQuantityChanged = quantityChanged;
            if (FailModify) throw new InvalidOperationException("rejected");
            return Task.FromResult(NextReplaceId);
        }

        public Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelAllAsync(string symbol, CancellationToken ct) => Task.CompletedTask;
        public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct) => Task.FromResult((true, "ok"));
        public void Dispose() { }
    }

    [Fact]
    public async Task RestTradingBroker_revierte_reemplazo_fallido_y_actualiza_id_al_reemplazar()
    {
        var adapter = new StubAdapter();
        adapter.Open.Add(new BrokerOpenOrder("ord-1", "cid-1", "AAPL", true, OrderTypes.Limit, 100m, 0m, 10m, 0m, false));
        using var data = new InstrumentData(Inst("AAPL"), new SimulatedFeed());
        using var broker = new RestTradingBroker(data, adapter, "Stub (demo)", startPolling: false);

        await broker.RefreshNowAsync(includeWallet: true);
        Assert.Equal(50000m, broker.Wallet!.Equity);
        var o = Assert.Single(broker.ActiveOrders);

        // Preserve exact object reference across refreshes
        await broker.RefreshNowAsync(includeWallet: false);
        Assert.Same(o, Assert.Single(broker.ActiveOrders));

        // Rollback on failure
        adapter.FailModify = true;
        broker.Replace(o, 105m, 12m);
        for (int i = 0; i < 40 && broker.LastError == null; i++) await Task.Delay(25);
        Assert.Equal("rejected", broker.LastError);
        Assert.True(adapter.LastQuantityChanged);
        Assert.Equal(100m, o.Price);
        Assert.Equal(10m, o.QuantityToFill);

        // Success with new replacement order ID
        adapter.FailModify = false;
        adapter.NextReplaceId = "ord-2";
        broker.Replace(o, 102m, 10m);
        for (int i = 0; i < 40 && o.ExchangeOrderId != "ord-2"; i++) await Task.Delay(25);
        Assert.False(adapter.LastQuantityChanged);
        Assert.Equal("ord-2", o.ExchangeOrderId);
    }

    [Fact]
    public void Traducciones_y_perfiles_nuevos_son_validos()
    {
        var ex = new ConnectionProfile { Id = "exness", Kind = ConnectionKind.Exness };
        Assert.Equal("exness", ex.MarketDataId);
        Assert.True(ex.HasMarketData);
        var ex2 = new ConnectionProfile { Id = "abcd1234", Kind = ConnectionKind.Exness };
        Assert.Equal("exness-abcd1234", ex2.MarketDataId);

        var ibTws = new ConnectionProfile { Id = "ibkr", Kind = ConnectionKind.InteractiveBrokers, IbMode = IbMode.TwsProbe };
        Assert.False(ibTws.HasMarketData);
        var ibCp = new ConnectionProfile { Id = "ibkr", Kind = ConnectionKind.InteractiveBrokers, IbMode = IbMode.ClientPortal };
        Assert.True(ibCp.HasMarketData);

        Assert.True(new OkxFeed(false) is IKlineHistory);
        Assert.True(new BitgetFeed(false) is IKlineHistory);
        Assert.True(new CoinbaseFeed() is IKlineHistory);
        Assert.True(new HyperliquidFeed() is IKlineHistory);
        Assert.True(new DeribitFeed() is IKlineHistory);
        Assert.True(new MexcFeed() is IKlineHistory);
        Assert.True(new GateFeed() is IKlineHistory);
        Assert.True(new KrakenFeed() is IKlineHistory);

        string locDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TradingHub.App", "Localization"));
        foreach (var file in new[] { "en.json", "zh-CN.json" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(locDir, file)));
            Assert.True(doc.RootElement.TryGetProperty("Iniciar puente local MT5", out _), $"Missing Exness key in {file}");
            Assert.True(doc.RootElement.TryGetProperty("Forex y CFD", out _), $"Missing group key in {file}");
        }
    }
}
