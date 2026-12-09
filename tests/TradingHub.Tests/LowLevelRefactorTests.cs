using System.Drawing;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SkiaSharp;
using TradingHub.App.Services;
using TradingHub.App.Services.Workbench;
using TradingHub.Charting;
using TradingHub.Charting.Dom;
using TradingHub.Charting.Rendering;
using TradingHub.Common;
using TradingHub.Compute;
using TradingHub.Data;
using TradingHub.Feeds;
using TradingHub.Indicators;
using TradingHub.Indicators.Native.Flow;
using TradingHub.Market;
using TradingHub.Rendering.Context;
using TradingHub.Scripting;
using TradingHub.Strategies;
using TradingHub.Trading;
using TradingHub.Trading.Statistics;

namespace TradingHub.Tests;

[Collection("StaticState")]
public sealed class LowLevelRefactorTests
{
    private static readonly Instrument Btc = new() { Symbol = "BTCUSDT", FeedId = "binance-futures", TickSize = 0.1m, VolumeStep = 0.001m, PointValue = 1m };
    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PriceLevels_HybridDenseToSparsePromotion_PreservesTotalsAndBoundsMemory()
    {
        var levels = new PriceLevels();
        for (int i = 0; i < 20; i++)
        {
            ref var lv = ref levels.GetOrAdd(1000 + i);
            lv.Ask += 2m;
            lv.Bid += 1m;
            lv.Trades += 1;
        }

        Assert.True(levels.IsDense);
        Assert.Equal(20, levels.Span);
        Assert.True(levels.TryGet(1005, out var before));
        Assert.Equal(3m, before.Volume);

        // un salto de 100.000 ticks promueve al modo disperso sin asignar un arreglo gigante en LOH
        ref var far = ref levels.GetOrAdd(101_000);
        far.Ask += 7m;
        far.Trades += 1;

        Assert.False(levels.IsDense);
        Assert.Equal(21, levels.SparseCount);
        Assert.True(levels.TryGet(1005, out var after));
        Assert.Equal(3m, after.Volume);
        Assert.True(levels.TryGet(101_000, out var farOut));
        Assert.Equal(7m, farOut.Ask);

        var ordered = levels.Enumerate().ToList();
        Assert.Equal(21, ordered.Count);
        Assert.Equal(1000, ordered[0].Row);
        Assert.Equal(101_000, ordered[^1].Row);

        decimal unorderedSum = 0;
        levels.ForEachUnordered((_, d) => unorderedSum += d.Volume);
        Assert.Equal(20 * 3m + 7m, unorderedSum);
    }

    [Fact]
    public void TickFile_Vtk2Crc32StreamingReadRange_AndPreservesLargeLegitimatePriceJumps()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kvp-vtk2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "2026-06-01.vtk");
            using (var w = new TickFile.Writer(path, Btc))
            {
                // bloque 1: 5000 ticks normales
                for (int i = 0; i < 5000; i++)
                    w.Write(new Trade(i + 1, T0.AddSeconds(i), 50_000m + (i % 10) * 0.1m, 0.5m, i % 2 == 0 ? TradeSide.Buy : TradeSide.Sell));
                // salto legítimo > 15% (flash crash / apertura con gap) que la heurística vieja de 3% borraba
                w.Write(new Trade(5001, T0.AddSeconds(5001), 58_500m, 1.25m, TradeSide.Buy));
                w.Write(new Trade(5002, T0.AddSeconds(5002), 58_501m, 0.75m, TradeSide.Sell));
            }

            var all = TickFile.Read(path, out int dropped);
            Assert.Equal(0, dropped);
            Assert.Equal(5002, all.Count);
            Assert.Equal(58_500m, all[5000].Price);

            // lectura en streaming de un rango acotado (salta el bloque 1 por índice [minMs, maxMs])
            var slice = TickFile.ReadRange(path, T0.AddSeconds(5000), T0.AddSeconds(5005), out int rangeDropped);
            Assert.Equal(0, rangeDropped);
            Assert.Equal(2, slice.Count);
            Assert.Equal(58_500m, slice[0].Price);
            Assert.Equal(58_501m, slice[1].Price);

            // corromper un byte dentro del payload del primer bloque: CRC32 descarta solo ese bloque corrupto y conserva el resto
            var bytes = File.ReadAllBytes(path);
            bytes[50] ^= 0xFF;
            var corruptPath = Path.Combine(dir, "corrupt.vtk");
            File.WriteAllBytes(corruptPath, bytes);
            var recovered = TickFile.Read(corruptPath, out int corruptDropped);
            Assert.True(corruptDropped > 0);
            Assert.True(recovered.Count > 0);
            Assert.Contains(recovered, t => t.Price == 58_500m);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    internal sealed class OneShotLongStrategy : Strategy
    {
        private bool _entered;

        protected override void OnBar(Bar bar)
        {
            if (!_entered)
            {
                _entered = true;
                EnterLong(1m, "entrada");
            }
        }
    }

    [Fact]
    public void SmartWalkForward_ConfigCacheSlice_ExcludesLookAheadTradesClosingAfterTo()
    {
        var t0 = T0;
        var tMid = t0.AddDays(5);
        var tOut = t0.AddDays(8);

        var inside = new ClosedTrade(1, true, t0.AddDays(1), 100m, t0.AddDays(2), 105m, 1m, 5m, 0m, 0m, 5m, "in", "out", 5);
        var lookAhead = new ClosedTrade(2, true, t0.AddDays(4), 100m, tOut, 200m, 1m, 100m, 0m, 0m, 100m, "in", "out", 10);

        // invocamos ConfigCache.Slice (internal en TradingHub.Strategies) por reflexión para verificar la frontera exacta
        var strategiesAsm = typeof(BacktestEngine).Assembly;
        var runType = strategiesAsm.GetType("TradingHub.Strategies.ConfigRun")!;
        var cacheType = strategiesAsm.GetType("TradingHub.Strategies.ConfigCache")!;

        var run = Activator.CreateInstance(runType)!;
        runType.GetProperty("Index")!.SetValue(run, new[] { 0 });
        runType.GetProperty("Parameters")!.SetValue(run, new Dictionary<string, object?>());
        runType.GetProperty("Trades")!.SetValue(run, new[] { inside, lookAhead });
        runType.GetProperty("HourTimes")!.SetValue(run, new[] { t0.Ticks, tMid.Ticks, tOut.Ticks });
        runType.GetProperty("HourLast")!.SetValue(run, new[] { 10_000.0, 10_005.0, 10_105.0 });
        runType.GetProperty("HourMin")!.SetValue(run, new[] { 10_000.0, 10_000.0, 10_000.0 });

        var tickData = TickData.FromTrades(Btc, new[] { new Trade(1, t0, 100m, 1m, TradeSide.Buy), new Trade(2, tOut, 200m, 1m, TradeSide.Buy) });
        var settings = new BacktestSettings { InitialCapital = 10_000m, FeedId = Btc.FeedId, Symbol = Btc.Symbol, FromUtc = t0, ToUtc = tOut };
        var cache = Activator.CreateInstance(cacheType,
            (Func<Strategy>)(() => new OneShotLongStrategy()),
            new Dictionary<string, object?>(),
            tickData,
            settings,
            null,
            new ParameterSpace(1),
            CancellationToken.None)!;

        var result = ((List<ClosedTrade> Trades, List<EquityPoint> Equity))cacheType.GetMethod("Slice")!.Invoke(cache, new object[] { run, t0, tMid, 10_000m })!;
        Assert.Single(result.Trades);
        Assert.Equal(1, result.Trades[0].Number);
        Assert.DoesNotContain(result.Trades, tr => tr.ExitTime > tMid);
    }

    [Fact]
    public void MarketDataHub_RefCountAndEvictIdle_AndModelDisposeUnsubscribes()
    {
        using var hub = new MarketDataHub { RecordLive = false };
        using var feed = new SimulatedFeed();
        var d1 = hub.GetOrStart(feed, Btc, TimeSpan.FromMinutes(1));
        var d2 = hub.GetOrStart(feed, Btc, TimeSpan.FromMinutes(1));
        Assert.Same(d1, d2);
        Assert.Single(hub.Items);

        // verificar que ChartModel y DomModel se desuscriben limpiamente
        var chart = new ChartModel(d1, ChartPeriod.M1);
        var dom = new DomModel(d1, new DomSettings());
        chart.Dispose();
        dom.Dispose();

        // liberar 1 de 2 referencias: aún sigue activo
        hub.Release(d1);
        Assert.Equal(0, hub.EvictIdle(TimeSpan.Zero));
        Assert.Single(hub.Items);

        // liberar la segunda referencia: EvictIdle lo libera y detiene
        hub.Release(d2);
        Assert.Equal(1, hub.EvictIdle(TimeSpan.Zero));
        Assert.Empty(hub.Items);
    }

    [Fact]
    public async Task WorkbenchServer_SsrfIpFilter_AndUpdateChecker_RejectsMissingSha256()
    {
        // IPs internas / reservadas deben bloquearse
        string[] blocked = { "127.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.1.5", "100.64.0.1", "169.254.169.254", "::1", "fc00::1", "::ffff:127.0.0.1", "0.0.0.0" };
        foreach (var ip in blocked)
            Assert.False(WorkbenchServer.IsPublicIp(IPAddress.Parse(ip)), $"IP interna no bloqueada: {ip}");

        Assert.True(WorkbenchServer.IsPublicIp(IPAddress.Parse("1.1.1.1")));
        Assert.True(WorkbenchServer.IsPublicIp(IPAddress.Parse("8.8.8.8")));

        Assert.Null(WorkbenchServer.PublicTarget("http://localhost:8080/api", ""));
        Assert.Null(WorkbenchServer.PublicTarget("http://meta.local/secret", ""));
        Assert.Null(WorkbenchServer.PublicTarget("http://100.64.0.1/internal", ""));
        Assert.NotNull(WorkbenchServer.PublicTarget("https://api.binance.com/api/v3/time", ""));

        // UpdateChecker debe rechazar un instalador sin SHA-256 inmediatamente antes de descargar
        var missingShaRel = new UpdateChecker.Release(new Version(9, 9, 9, 1), "v9.9.9.1", "http://127.0.0.1", "http://127.0.0.1:1/KVP-Setup-x64.exe", "KVP-Setup-x64.exe", 14, null, null);
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateChecker.DownloadAsync(missingShaRel, null));

        // Y debe rechazar un instalador cuyo SHA-256 descargado no coincida con el publicado
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buf = new byte[1024];
            _ = await stream.ReadAsync(buf);
            byte[] body = "fake-installer"u8.ToArray();
            var header = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
        });
        try
        {
            var badShaRel = new UpdateChecker.Release(new Version(9, 9, 9, 1), "v9.9.9.1", "http://127.0.0.1", $"http://127.0.0.1:{port}/KVP-Setup-x64.exe", "KVP-Setup-x64.exe", 14, "0000000000000000000000000000000000000000000000000000000000000000", null);
            await Assert.ThrowsAsync<InvalidDataException>(() => UpdateChecker.DownloadAsync(badShaRel, null));
        }
        finally
        {
            listener.Stop();
            try { await serve; } catch { }
        }
    }

    [Fact]
    public void OrderFlowIndicators_UseRealTradesAndTicks_InsteadOfBarAggregates()
    {
        var data = new InstrumentData(Btc, new SimulatedFeed());
        long id = 1;
        // Vela 0: 100 compras minoristas de $500 c/u al mismo precio = $50.000 acumulados en el nivel, pero cada trade es minorista (< $1.000)
        for (int i = 0; i < 100; i++)
            data.Trades.Add(new Trade(id++, T0.AddMilliseconds(i * 400), 100m, 5m, TradeSide.Buy));
        // Vela 1: 1 compra ballena real de $80.000 (800 × $100) + 10 sub-órdenes TWAP uniformes cada 5s de 30 × $100 ($3.000 c/u = $30.000)
        var t1 = T0.AddMinutes(1);
        data.Trades.Add(new Trade(id++, t1.AddSeconds(1), 100m, 800m, TradeSide.Buy));
        for (int i = 0; i < 10; i++)
            data.Trades.Add(new Trade(id++, t1.AddSeconds(5 + i * 5), 100m, 30m, TradeSide.Buy));

        using var model = new ChartModel(data, ChartPeriod.M1, new ChartSettings { TimeZoneId = "UTC" });
        var whale = new WhaleMicroFlow { WhaleMinUsd = 50_000m, MicroMaxUsd = 1_000m };
        var split = new OrderSplitDetector { MinSlices = 6, MinNotionalUsd = 20_000m };
        var rate = new TradeAndPriceRate { Metric = TradeAndPriceRate.RateMetric.TradesPerSec, Normalization = TradeAndPriceRate.RateNormalization.Raw };

        model.AddIndicator(whale);
        model.AddIndicator(split);
        model.AddIndicator(rate);
        model.Update();

        // WhaleMicroFlow: vela 0 tiene 0 delta ballena y +50.000 delta minorista (no confunde 100 minoristas en un mismo precio con una ballena)
        var wDelta = (ValueDataSeries)whale.DataSeries[0];
        var mDelta = (ValueDataSeries)whale.DataSeries[1];
        Assert.Equal(0m, wDelta[0]);
        Assert.Equal(50_000m, mDelta[0]);
        // Vela 1 tiene +80.000 delta ballena
        Assert.Equal(80_000m, wDelta[1]);

        // OrderSplitDetector: detecta patrón dividido en vela 1 (10 sub-órdenes regulares)
        var splitScore = (ValueDataSeries)split.DataSeries[1];
        Assert.True(splitScore[1] >= 58m, $"Puntaje esperado >= 58, actual {splitScore[1]}");

        // TradeAndPriceRate: vela 0 tiene 100 operaciones en 60s → ~1.667 ops/s (antes devolvía 1/60 = 0.016 porque contaba niveles de precio!)
        var rateSeries = (ValueDataSeries)rate.DataSeries[0];
        Assert.InRange((double)rateSeries[0], 1.5, 1.8);
    }

    [Fact]
    public void ScriptCompiler_SandboxBlocksUnsafeAndApp_AndCollectibleAlcUnloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kvp-sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var compiler = new ScriptCompiler();

            // 1) unsafe bloqueado
            var unsafeFile = Path.Combine(dir, "UnsafeInd.cs");
            File.WriteAllText(unsafeFile, """
                using TradingHub.Indicators;
                public class UnsafeInd : Indicator
                {
                    protected override void OnCalculate(int bar, decimal value)
                    {
                        unsafe { int x = 1; int* p = &x; _ = *p; }
                    }
                }
                """);
            var unsafeRes = compiler.Compile(new[] { unsafeFile }, "UnsafeTest");
            Assert.False(unsafeRes.Success);

            // 2) acceso a TradingHub.App bloqueado
            var appLeakFile = Path.Combine(dir, "AppLeakInd.cs");
            File.WriteAllText(appLeakFile, """
                using TradingHub.Indicators;
                public class AppLeakInd : Indicator
                {
                    protected override void OnCalculate(int bar, decimal value)
                    {
                        _ = TradingHub.App.Services.Keychain.Get("secret");
                    }
                }
                """);
            var appRes = compiler.Compile(new[] { appLeakFile }, "AppLeakTest");
            Assert.False(appRes.Success);

            // 3) ALC coleccionable se descarga de verdad (incluso tras serializar el indicador en Workspace!)
            var okFile = Path.Combine(dir, "OkInd.cs");
            File.WriteAllText(okFile, """
                using TradingHub.Indicators;
                public class OkInd : Indicator
                {
                    public int Period { get; set; } = 14;
                    protected override void OnCalculate(int bar, decimal value) { }
                }
                """);
            var alcRef = CompileUseAndUnloadIndicator(compiler, okFile);
            for (int i = 0; i < 20 && alcRef.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(alcRef.IsAlive, "El AssemblyLoadContext coleccionable quedó retenido tras Unload()");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CompileUseAndUnloadIndicator(ScriptCompiler compiler, string path)
    {
        var res = compiler.Compile(new[] { path }, "CollectibleAlcTest");
        Assert.True(res.Success, string.Join("\n", res.Diagnostics));
        Assert.NotNull(res.ContextRef);
        Assert.True(res.ContextRef!.IsAlive);

        var t = res.Assembly!.GetTypes().Single(x => x.Name == "OkInd");
        var ind = (Indicator)Activator.CreateInstance(t)!;
        // Workspace.SaveIndicator / LoadIndicator NO debe fijar el tipo coleccionable en el ContractResolver estático
        var props = Workspace.SaveIndicator(ind, out var series);
        Workspace.LoadIndicator(ind, props, series);

        var weak = res.ContextRef;
        res.Unload();
        return weak;
    }

    [Fact]
    public void GpuCompute_NeutralTradeSideSplitsEvenly_AndMonteCarloPreservesTotalPnl()
    {
        var store = new TradeStore(Btc);
        for (int i = 0; i < 100; i++)
            store.Add(new Trade(i + 1, T0.AddSeconds(i), 100m, 2m, TradeSide.None));

        string prevMode = GpuCompute.Mode;
        GpuCompute.Mode = "off";
        try
        {
            var bin = GpuCompute.BinByPrice(store, 0, store.Count)!;
            Assert.Equal(100.0, bin.Bid[0], 6);
            Assert.Equal(100.0, bin.Ask[0], 6);
        }
        finally
        {
            GpuCompute.Mode = prevMode;
        }

        var trades = new List<ClosedTrade>();
        decimal[] pnls = { 120m, -50m, 80m, -30m, 200m, -90m, 45m, -15m };
        for (int i = 0; i < pnls.Length; i++)
            trades.Add(new ClosedTrade(i + 1, true, T0.AddHours(i), 100m, T0.AddHours(i + 1), 100m + pnls[i], 1m, pnls[i], 0m, 0m, Math.Max(0m, pnls[i]), "in", "out", 1));

        var mc = Optimizer.MonteCarlo(trades, 10_000m, runs: 200, seed: 42);
        decimal expectedFinal = 10_000m + pnls.Sum();
        Assert.Equal(pnls.Sum(), mc.NetProfit);
        Assert.All(mc.SampleCurves, curve => Assert.Equal(expectedFinal, curve[^1]));
    }

    [Fact]
    public void KvsTranslator_HandlesBracesInStrings_AndLiteralSitesWord()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kvp-kvs-str-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "BracesAndSites.kvs");
            File.WriteAllText(path, """
                output x = line { overlay: true }
                onBar {
                  x = ema(close, 5)
                  if (close > x) {
                    alert("SITES {ok}")
                  }
                }
                """);
            var res = new ScriptCompiler().Compile(new[] { path }, "KvsStrTest");
            Assert.True(res.Success, string.Join("\n", res.Diagnostics));
            string translated = KvsTranslator.Translate(File.ReadAllText(path), "BracesAndSites", path);
            Assert.Contains("\"SITES {ok}\"", translated);
            res.Unload();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NetworkProxy_RestoresOriginalSystemProxyAfterManual()
    {
        var original = HttpClient.DefaultProxy;
        try
        {
            NetworkProxy.Apply(NetworkProxy.Manual, "127.0.0.1:7890");
            Assert.NotSame(original, HttpClient.DefaultProxy);
            NetworkProxy.Apply(NetworkProxy.System, "");
            Assert.Same(original, HttpClient.DefaultProxy);
        }
        finally
        {
            HttpClient.DefaultProxy = original;
        }
    }

    [Fact]
    public void SkiaRenderers_DoubleDispose_DoesNotCrashNative()
    {
        var chartRenderer = new ChartRenderer();
        chartRenderer.Dispose();
        chartRenderer.Dispose();

        var heatmapRenderer = new LiquidityHeatmapRenderer();
        heatmapRenderer.Dispose();
        heatmapRenderer.Dispose();

        var domRenderer = new DomRenderer();
        domRenderer.Dispose();
        domRenderer.Dispose();

        var tapeRenderer = new TapeRenderer();
        tapeRenderer.Dispose();
        tapeRenderer.Dispose();

        using var surface = SKSurface.Create(new SKImageInfo(64, 64));
        var ctx = new RenderContext(surface.Canvas, new Rectangle(0, 0, 64, 64));
        ctx.Dispose();
        ctx.Dispose();
    }

    [Fact]
    public void LiveLedger_AccountsForEntryScaleInAndReversalCommissions()
    {
        var ledger = new LiveLedger("test-comm", pointValue: 1m);
        // Abrir largo 2 @ 100 (comisión entrada 2.0) + escalar 2 @ 102 (comisión 2.0) => 4 @ 101, openComm = 4.0
        ledger.Apply(new LiveFill(T0, Buy: true, Quantity: 2m, Price: 100m, Commission: 2m));
        ledger.Apply(new LiveFill(T0.AddSeconds(10), Buy: true, Quantity: 2m, Price: 102m, Commission: 2m));
        Assert.Equal(4m, ledger.Position);
        Assert.Equal(101m, ledger.AveragePrice);

        // Vender 6 @ 105 (comisión 6.0): cierra 4 (gross=+16, entryComm=4, exitComm=4 => totalComm=8, net=+8) y da vuelta a -2 (openComm=2)
        ledger.Apply(new LiveFill(T0.AddSeconds(20), Buy: false, Quantity: 6m, Price: 105m, Commission: 6m));
        Assert.Equal(-2m, ledger.Position);
        Assert.Equal(105m, ledger.AveragePrice);
        Assert.Single(ledger.Trades);
        Assert.Equal(16m, ledger.Trades[0].Pnl);
        Assert.Equal(8m, ledger.Trades[0].Commission);
        Assert.Equal(8m, ledger.Trades[0].NetPnl);
        Assert.Equal(8m, ledger.Realized);

        // Cerrar corto 2 @ 103 (comisión 1.0): gross=+4, entryComm=2, exitComm=1 => totalComm=3, net=+1
        ledger.Apply(new LiveFill(T0.AddSeconds(30), Buy: true, Quantity: 2m, Price: 103m, Commission: 1m));
        Assert.Equal(0m, ledger.Position);
        Assert.Equal(2, ledger.Trades.Count);
        Assert.Equal(3m, ledger.Trades[1].Commission);
        Assert.Equal(1m, ledger.Trades[1].NetPnl);
        Assert.Equal(9m, ledger.Realized);
    }

    [Fact]
    public void TickFile_Vtk2_CrashTruncatedFrameRecovery_AndConcurrentTickRecorderWriteDay()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kvp-vtk2-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var day = DateOnly.FromDateTime(T0);
            var path = TickFile.DayPath(dir, Btc.FeedId, Btc.Symbol, day);
            using (var w = new TickFile.Writer(path, Btc))
            {
                for (int i = 1; i <= 10; i++)
                    w.Write(new Trade(i, T0.AddSeconds(i), 50_000m + i, 1m, TradeSide.Buy));
            }

            // simular un corte de energía que dejó 17 bytes basura al final del archivo
            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
                fs.Write(new byte[17] { 0x56, 0x54, 0x4B, 0x32, 0xFF, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B });

            // Read detecta los bytes sobrantes (dropped > 0) pero rescata las 10 operaciones válidas
            var beforeAppend = TickFile.Read(path, out int preDropped);
            Assert.Equal(10, beforeAppend.Count);
            Assert.True(preDropped > 0);

            // Al reabrir con Writer, trunca la cola dañada antes de agregar nuevos bloques
            using (var w = new TickFile.Writer(path, Btc))
            {
                w.Write(new Trade(11, T0.AddSeconds(11), 50_011m, 1m, TradeSide.Sell));
                w.Write(new Trade(12, T0.AddSeconds(12), 50_012m, 1m, TradeSide.Buy));
            }

            var afterAppend = TickFile.Read(path, out int postDropped);
            Assert.Equal(0, postDropped);
            Assert.Equal(12, afterAppend.Count);

            // TickRecorder en vivo + HistoricalData.WriteDay en el mismo día (sin IOException en Windows ni inodo huérfano en Linux)
            using (var rec = new TickRecorder(dir, Btc))
            {
                Assert.True(rec.IsActive);
                rec.WriteLive(new[] { new Trade(13, T0.AddSeconds(13), 50_013m, 1m, TradeSide.Buy) });
                Thread.Sleep(50);
                HistoricalData.WriteDay(dir, Btc, day, new[] { new Trade(14, T0.AddSeconds(14), 50_014m, 1m, TradeSide.Sell) }, replace: false);
                rec.WriteLive(new[] { new Trade(15, T0.AddSeconds(15), 50_015m, 1m, TradeSide.Buy) });
            }

            var merged = TickFile.Read(path, out int mergedDropped);
            Assert.Equal(0, mergedDropped);
            Assert.Contains(merged, t => t.Id == 13);
            Assert.Contains(merged, t => t.Id == 14);
            Assert.Contains(merged, t => t.Id == 15);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AtomicFile_TryReadWithBackup_RecoversFromCorruptOrNulFilledPrimary()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kvp-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "state.json");
            AtomicFile.WriteAllText(path, """{"Value":42}""", keepBackup: true);
            AtomicFile.WriteAllText(path, """{"Value":99}""", keepBackup: true);
            // state.json.bak tiene {"Value":42}

            // 1. Archivo principal llenado con ceros NUL (típico corte de luz en NTFS)
            File.WriteAllBytes(path, new byte[32]);
            var recoveredNul = AtomicFile.TryReadWithBackup(path, static t => JsonSerializer.Deserialize<Dictionary<string, int>>(t));
            Assert.NotNull(recoveredNul);
            Assert.Equal(42, recoveredNul!["Value"]);

            // 2. Archivo principal truncado con JSON inválido
            File.WriteAllText(path, """{"Value": """);
            var recoveredBad = AtomicFile.TryReadWithBackup(path, static t => JsonSerializer.Deserialize<Dictionary<string, int>>(t));
            Assert.NotNull(recoveredBad);
            Assert.Equal(42, recoveredBad!["Value"]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SimBroker_Rebind_FollowsNewInstrumentDataAfterEviction()
    {
        using var feed = new SimulatedFeed();
        var d1 = new InstrumentData(Btc, feed);
        d1.Trades.Add(new Trade(1, T0, 100m, 1m, TradeSide.Buy));
        var broker = new SimBroker(d1, new Portfolio(), new TradingStatistics());
        broker.Limit(OrderDirections.Buy, 1m, 99m, "entrada");

        var d2 = new InstrumentData(Btc, feed);
        d2.Trades.Add(new Trade(1, T0, 100m, 1m, TradeSide.Buy));
        broker.Rebind(d2);
        Assert.Same(d2, broker.Data);

        // Emitir tick en d2 que cruza el límite @ 99: el broker re-vinculado debe llenarlo
        int start = d2.Trades.Count;
        d2.Trades.Add(new Trade(2, T0.AddSeconds(1), 98m, 2m, TradeSide.Sell));
        var ev = typeof(InstrumentData).GetField("TradesAppended", BindingFlags.Instance | BindingFlags.NonPublic);
        ((Action<int, int>?)ev!.GetValue(d2))?.Invoke(start, 1);

        Assert.Equal(1m, broker.Position!.Volume);
        Assert.Empty(broker.ActiveOrders);
        broker.Dispose();
    }
}

[Collection("LiveStore")]
public sealed class LowLevelRefactorLiveStoreTests
{
    private static readonly Instrument Btc = new() { Symbol = "BTCUSDT", FeedId = "binance-futures", TickSize = 0.1m, VolumeStep = 0.001m, PointValue = 1m };
    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LiveStrategyRunner_ProtectiveOrdersAreReduceOnly_AndOcoCancelsOppositeLeg()
    {
        var prevRoot = LiveStore.Root;
        var tempRoot = Path.Combine(Path.GetTempPath(), "kvp-live-oco-" + Guid.NewGuid().ToString("N"));
        LiveStore.Root = tempRoot;
        try
        {
            var data = new InstrumentData(Btc, new SimulatedFeed());
            data.Trades.Add(new Trade(1, T0, 100m, 1m, TradeSide.Buy));
            data.Trades.Add(new Trade(2, T0.AddSeconds(30), 100m, 1m, TradeSide.Buy));

            var broker = new SimBroker(data, new Portfolio(), new TradingStatistics()) { CommissionPerUnit = 0.25m };
            var strat = new LowLevelRefactorTests.OneShotLongStrategy { StopLossTicks = 20, TakeProfitTicks = 30 };
            using var runner = new LiveStrategyRunner(strat, data, broker, ChartPeriod.M1) { ProtectOnStart = true };
            runner.Start();

            void Push(long id, DateTime t, decimal price)
            {
                int start = data.Trades.Count;
                data.Trades.Add(new Trade(id, t, price, 1m, TradeSide.Buy));
                var field = typeof(InstrumentData).GetField("TradesAppended", BindingFlags.Instance | BindingFlags.NonPublic);
                ((Action<int, int>?)field!.GetValue(data))?.Invoke(start, 1);
            }

            Push(3, T0.AddMinutes(1), 100m);
            Assert.Equal(1m, broker.Position!.Volume);
            var active = broker.ActiveOrders.ToList();
            Assert.Equal(2, active.Count);
            Assert.All(active, o => Assert.True(o.ReduceOnly, $"Orden protectora {o.Comment} debe llevar ReduceOnly=true"));

            Push(4, T0.AddMinutes(1).AddSeconds(10), 104m);
            Assert.Equal(0m, broker.Position.Volume);
            Assert.Empty(broker.ActiveOrders);
            Assert.Equal(0m, runner.Ledger.Position);
            Assert.Single(runner.Ledger.Trades);
            // Verificar que la comisión de entrada y la de salida se contabilizan ambas en ClosedTrade.Commission
            Assert.Equal(0.50m, runner.Ledger.Trades[0].Commission);
        }
        finally
        {
            LiveStore.Root = prevRoot;
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
