using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingHub.Common.Logging;
using TradingHub.Data;
using TradingHub.Feeds;
using TradingHub.Feeds.Alpaca;
using TradingHub.Feeds.Binance;
using TradingHub.Feeds.Bybit;
using TradingHub.Feeds.Exness;
using TradingHub.Feeds.InteractiveBrokers;
using TradingHub.Feeds.Oanda;
using TradingHub.Feeds.Rithmic;
using TradingHub.Feeds.Tradier;
using TradingHub.Feeds.Venues;
using TradingHub.Trading;

namespace TradingHub.App.Services;

/// <summary>Dónde se guardan los secretos de las conexiones (una entrada por cuenta; vacío = no hay).</summary>
public interface ISecretStore
{
    string Get(string account);

    /// <summary>Guarda el secreto; null o vacío lo borra.</summary>
    void Set(string account, string? secret);
}

/// <summary>
/// Guarda secretos (contraseñas, API secrets) en el llavero de macOS o, en Windows, en el Administrador de credenciales.
/// Las herramientas de prueba ponen TRADINGHUB_KEYCHAIN_FILE y usan un archivo propio con datos de mentira: nunca leen
/// el llavero real.
/// </summary>
public static class Keychain
{
    private const string Service = "Trading Hub";

    /// <summary>El de esta plataforma, o el archivo de prueba si está TRADINGHUB_KEYCHAIN_FILE.</summary>
    internal static ISecretStore Store { get; } = Environment.GetEnvironmentVariable("TRADINGHUB_KEYCHAIN_FILE") is { Length: > 0 } f
        ? new FileSecretStore(f)
        : OperatingSystem.IsWindows() ? new WindowsCredentialStore(Service) : new MacKeychainStore(Service);

    public static void Set(string account, string? secret) => Store.Set(account, secret);

    public static string Get(string account) => Store.Get(account);
}

/// <summary>El llavero de macOS, con /usr/bin/security.</summary>
internal sealed class MacKeychainStore(string service) : ISecretStore
{
    private static string Run(params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return p.ExitCode == 0 ? output.TrimEnd('\n') : "";
    }

    public void Set(string account, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            Run("delete-generic-password", "-s", service, "-a", account);
            return;
        }

        Run("add-generic-password", "-U", "-s", service, "-a", account, "-w", secret);
    }

    public string Get(string account) => Run("find-generic-password", "-s", service, "-a", account, "-w");
}

/// <summary>Secretos de mentira en un archivo JSON (TRADINGHUB_KEYCHAIN_FILE): lo usan las pruebas y las herramientas.</summary>
internal sealed class FileSecretStore(string path) : ISecretStore
{
    private Dictionary<string, string> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new();
        }
        catch
        {
            return new();
        }
    }

    public void Set(string account, string? secret)
    {
        var all = Load();
        if (string.IsNullOrEmpty(secret)) all.Remove(account);
        else all[account] = secret;
        File.WriteAllText(path, JsonSerializer.Serialize(all));
    }

    public string Get(string account) => Load().GetValueOrDefault(account, "");
}

/// <summary>Qué mercados entran en el cripto agregado.</summary>
public enum AggregateMarkets
{
    [Display(Name = "Spot y perpetuos")] Both,
    [Display(Name = "Solo spot")] Spot,
    [Display(Name = "Solo perpetuos")] Perpetual,
}

public enum ConnectionKind
{
    [Display(Name = "Simulador")] Simulator,
    [Display(Name = "Binance Futures")] BinanceFutures,
    [Display(Name = "Binance Spot")] BinanceSpot,
    [Display(Name = "Bybit")] Bybit,
    [Display(Name = "Rithmic")] Rithmic,
    [Display(Name = "Interactive Brokers")] InteractiveBrokers,
    [Display(Name = "AMP Futures")] AmpFutures,
    [Display(Name = "Tradovate")] Tradovate,
    [Display(Name = "cTrader")] CTrader,
    [Display(Name = "OANDA")] Oanda,
    [Display(Name = "Alpaca")] Alpaca,
    [Display(Name = "Databento")] Databento,
    [Display(Name = "长桥 Longbridge")] Longbridge,
    [Display(Name = "Cripto agregado")] Aggregate,
    [Display(Name = "Datos de opciones (API)")] OptionsData,
    [Display(Name = "Flujos de ETF (API)")] EtfFlows,
    [Display(Name = "Exness (MT5)")] Exness,
    [Display(Name = "OKX")] OkxSwap,
    [Display(Name = "OKX Spot")] OkxSpot,
    [Display(Name = "Bitget")] BitgetFutures,
    [Display(Name = "Bitget Spot")] BitgetSpot,
    [Display(Name = "Gate.io")] GateFutures,
    [Display(Name = "Bybit Spot")] BybitSpot,
    [Display(Name = "Coinbase")] Coinbase,
    [Display(Name = "Kraken")] Kraken,
    [Display(Name = "Hyperliquid")] Hyperliquid,
    [Display(Name = "Deribit")] Deribit,
    [Display(Name = "MEXC")] Mexc,
    [Display(Name = "Tradier")] Tradier,
}

/// <summary>De dónde vienen los datos de opciones.</summary>
public enum OptionsSource
{
    [Display(Name = "Deribit (BTC y ETH, público)")] Deribit,
    [Display(Name = "API propia (JSON)")] CustomJson,
}

/// <summary>Una conexión configurada (los secretos van al llavero, no a este archivo).</summary>
public sealed class ConnectionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public ConnectionKind Kind { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Horas de historia a cargar al abrir un instrumento.</summary>
    public double HistoryHours { get; set; } = 1.5;

    // Binance / Bybit
    public bool Testnet { get; set; } = true;
    public string ApiKey { get; set; } = "";
    public bool AllowRealOrders { get; set; }
    public bool ConfirmOrders { get; set; } = true;
    public decimal MaxOrderQuantity { get; set; }

    // Bybit: dónde opera la cuenta (demo, testnet o real) y un servidor propio opcional (p. ej. api.bytick.com)
    public TradingHub.Feeds.Bybit.BybitEnvironment BybitEnv { get; set; } = TradingHub.Feeds.Bybit.BybitEnvironment.Demo;
    public string BybitServer { get; set; } = "";

    // Rithmic
    public string RithmicUri { get; set; } = RithmicGateways.TestUri;
    public string RithmicSystem { get; set; } = "Rithmic Test";
    public bool RithmicAggregatedQuotes { get; set; } = true;
    public int RithmicTimeoutMs { get; set; } = 10000;
    public string RithmicUser { get; set; } = "";
    public string RithmicAppName { get; set; } = "TradingHub";
    public List<string> RithmicProducts { get; set; } = new RithmicSettings().Products;

    // Tradovate
    public string TradovateUser { get; set; } = "";
    public string TradovateCid { get; set; } = "";
    public string TradovateAppId { get; set; } = "TradingHub";
    public List<string> TradovateProducts { get; set; } = new TradingHub.Feeds.Tradovate.TradovateSettings().Products;

    /// <summary>Id fijo de este equipo para la conexión (Tradovate limita los dispositivos).</summary>
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();

    // cTrader
    public string CTraderClientId { get; set; } = "";

    /// <summary>Número de cuenta de cTrader (0 = la primera del entorno).</summary>
    public long CTraderLogin { get; set; }

    // OANDA (cuenta 101-001-…; vacía = la primera del token)
    public string OandaAccount { get; set; } = "";

    // Alpaca: datos en vivo iex (gratis) o sip (pago)
    public string AlpacaLiveFeed { get; set; } = "iex";

    // 长桥 (Longbridge): cliente OAuth registrado por la app, región y símbolos del buscador (los tokens van al Llavero)
    public string LongbridgeClientId { get; set; } = "";
    public string LongbridgeRegion { get; set; } = "global";
    public long LongbridgeExpiresAt { get; set; }
    public List<string> LongbridgeSymbols { get; set; } = new(TradingHub.Feeds.Longbridge.LongbridgeOAuth.DefaultSymbols);

    // Cripto agregado: qué mercados se suman (ids de datos de mercado)
    public List<string> AggregateSources { get; set; } = new() { BinanceFeed.FuturesId, BybitFeed.LinearId };

    /// <summary>Conexión agregada: el libro de órdenes suma los de todos los mercados.</summary>
    public bool AggregateBook { get; set; } = true;

    /// <summary>Cripto agregado: sumar solo los spot, solo los perpetuos o ambos.</summary>
    public AggregateMarkets AggregateMarkets { get; set; } = AggregateMarkets.Both;

    // Datos de afuera (opciones, ETF): de dónde, la dirección de la API propia, el encabezado de la clave y los subyacentes
    public OptionsSource OptionsSource { get; set; } = OptionsSource.Deribit;
    public string ExternalUrl { get; set; } = "";
    public string ExternalHeader { get; set; } = "Authorization";
    public string ExternalUnderlyings { get; set; } = "";

    /// <summary>Solo datos para los indicadores (opciones, ETF): no son un mercado para gráficos.</summary>
    [JsonIgnore] public bool IsExternalData => Kind is ConnectionKind.OptionsData or ConnectionKind.EtfFlows;

    // Interactive Brokers
    public IbMode IbMode { get; set; } = IbMode.TwsProbe;
    public string IbHost { get; set; } = "127.0.0.1";
    public int IbPort { get; set; } = 7497;
    public int IbClientId { get; set; } = 17;
    public string IbAccountId { get; set; } = "";
    public List<string> IbSymbols { get; set; } = new(IbSettings.DefaultSymbols);

    // Exness (MT5 local o MetaApi en la nube)
    public ExnessMode ExnessMode { get; set; } = ExnessMode.LocalMt5Bridge;
    public string ExnessBridgeUrl { get; set; } = ExnessSettings.DefaultBridgeUrl;
    public string ExnessMetaApiRegion { get; set; } = "new-york";
    public string ExnessMetaApiAccountId { get; set; } = "";
    public string ExnessMt5Login { get; set; } = "";
    public string ExnessMt5Server { get; set; } = "Exness-MT5Trial";

    // Tradier (acciones y ETFs de EE.UU.)
    public string TradierAccount { get; set; } = "";
    public List<string> TradierSymbols { get; set; } = new(TradierSettings.DefaultSymbols);

    // Servidor REST propio opcional para OKX / Bitget / Gate.io
    public string VenueServer { get; set; } = "";

    [JsonIgnore] public string SecretAccount => $"{Id}:secret";

    /// <summary>Otros secretos de la conexión (API secret de Tradovate, tokens de cTrader).</summary>
    public string SecretAccountFor(string name) => $"{Id}:{name}";

    /// <summary>Id de los datos de mercado (comparten archivos de ticks perfiles del mismo mercado).</summary>
    [JsonIgnore]
    public string MarketDataId => Kind switch
    {
        ConnectionKind.Simulator => SimulatedFeed.FeedId,
        ConnectionKind.BinanceFutures => BinanceFeed.FuturesId,
        ConnectionKind.BinanceSpot => BinanceFeed.SpotId,
        ConnectionKind.Bybit => BybitFeed.LinearId,
        ConnectionKind.Rithmic or ConnectionKind.AmpFutures => RithmicFeed.FeedId,
        ConnectionKind.Tradovate => TradingHub.Feeds.Tradovate.TradovateFeed.FeedId,
        // cada broker de cTrader tiene sus propios precios: el primero usa «ctrader» y los demás su propio id
        ConnectionKind.CTrader => Id == TradingHub.Feeds.CTrader.CTraderFeed.FeedId ? Id : $"{TradingHub.Feeds.CTrader.CTraderFeed.FeedId}-{Id}",
        ConnectionKind.Oanda => TradingHub.Feeds.Oanda.OandaFeed.FeedId,
        ConnectionKind.Alpaca => TradingHub.Feeds.Alpaca.AlpacaFeed.FeedId,
        ConnectionKind.Databento => "databento",
        ConnectionKind.Longbridge => TradingHub.Feeds.Longbridge.LongbridgeFeed.FeedId,
        ConnectionKind.Aggregate => AggregateFeed.FeedId,
        ConnectionKind.OptionsData => "options-data",
        ConnectionKind.EtfFlows => "etf-flows",
        ConnectionKind.Exness => Id == ExnessFeed.FeedId ? Id : $"{ExnessFeed.FeedId}-{Id}",
        ConnectionKind.OkxSwap => OkxFeed.SwapId,
        ConnectionKind.OkxSpot => OkxFeed.SpotId,
        ConnectionKind.BitgetFutures => BitgetFeed.FuturesId,
        ConnectionKind.BitgetSpot => BitgetFeed.SpotId,
        ConnectionKind.GateFutures => GateFeed.FuturesId,
        ConnectionKind.BybitSpot => BybitFeed.SpotId,
        ConnectionKind.Coinbase => CoinbaseFeed.SpotId,
        ConnectionKind.Kraken => KrakenFeed.SpotId,
        ConnectionKind.Hyperliquid => HyperliquidFeed.PerpId,
        ConnectionKind.Deribit => DeribitFeed.PerpId,
        ConnectionKind.Mexc => MexcFeed.PerpId,
        ConnectionKind.Tradier => TradierFeed.FeedId,
        ConnectionKind.InteractiveBrokers => Id == IbClientPortalFeed.FeedId ? Id : $"{IbClientPortalFeed.FeedId}-{Id}",
        _ => "ib",
    };

    /// <summary>Da datos de mercado para gráficos (Databento e IB en modo TWS solo prueba, no).</summary>
    [JsonIgnore] public bool HasMarketData =>
        Kind is not (ConnectionKind.Databento or ConnectionKind.OptionsData or ConnectionKind.EtfFlows)
        && (Kind != ConnectionKind.InteractiveBrokers || IbMode == IbMode.ClientPortal);

    /// <summary>Exchange cripto cuyos datos de mercado son públicos (no dependen de las claves de la cuenta).</summary>
    [JsonIgnore] public bool IsPublicCryptoVenue => Kind is ConnectionKind.BinanceFutures or ConnectionKind.BinanceSpot
        or ConnectionKind.Bybit or ConnectionKind.BybitSpot
        or ConnectionKind.OkxSwap or ConnectionKind.OkxSpot
        or ConnectionKind.BitgetFutures or ConnectionKind.BitgetSpot
        or ConnectionKind.GateFutures or ConnectionKind.Coinbase
        or ConnectionKind.Kraken or ConnectionKind.Hyperliquid
        or ConnectionKind.Deribit or ConnectionKind.Mexc;

    /// <summary>Id por defecto del primer perfil de cada tipo (el mismo de sus datos).</summary>
    public static string DefaultId(ConnectionKind kind) => kind switch
    {
        ConnectionKind.Tradovate => TradingHub.Feeds.Tradovate.TradovateFeed.FeedId,
        ConnectionKind.CTrader => TradingHub.Feeds.CTrader.CTraderFeed.FeedId,
        ConnectionKind.Oanda => TradingHub.Feeds.Oanda.OandaFeed.FeedId,
        ConnectionKind.Alpaca => TradingHub.Feeds.Alpaca.AlpacaFeed.FeedId,
        ConnectionKind.Databento => "databento",
        ConnectionKind.Longbridge => TradingHub.Feeds.Longbridge.LongbridgeFeed.FeedId,
        ConnectionKind.Aggregate => AggregateFeed.FeedId,
        ConnectionKind.OptionsData => "options-data",
        ConnectionKind.EtfFlows => "etf-flows",
        ConnectionKind.Exness => ExnessFeed.FeedId,
        ConnectionKind.OkxSwap => OkxFeed.SwapId,
        ConnectionKind.OkxSpot => OkxFeed.SpotId,
        ConnectionKind.BitgetFutures => BitgetFeed.FuturesId,
        ConnectionKind.BitgetSpot => BitgetFeed.SpotId,
        ConnectionKind.GateFutures => GateFeed.FuturesId,
        ConnectionKind.BybitSpot => BybitFeed.SpotId,
        ConnectionKind.Coinbase => CoinbaseFeed.SpotId,
        ConnectionKind.Kraken => KrakenFeed.SpotId,
        ConnectionKind.Hyperliquid => HyperliquidFeed.PerpId,
        ConnectionKind.Deribit => DeribitFeed.PerpId,
        ConnectionKind.Mexc => MexcFeed.PerpId,
        ConnectionKind.Tradier => TradierFeed.FeedId,
        ConnectionKind.InteractiveBrokers => IbClientPortalFeed.FeedId,
        _ => Guid.NewGuid().ToString("N")[..8],
    };

    /// <summary>Usa la conexión de Rithmic (Rithmic directo o AMP Futures, que da cuentas de Rithmic).</summary>
    [JsonIgnore] public bool IsRithmic => Kind is ConnectionKind.Rithmic or ConnectionKind.AmpFutures;

    [JsonIgnore] public bool SupportsTrading => Kind is ConnectionKind.BinanceFutures or ConnectionKind.BinanceSpot;

    public override string ToString() => Name;
}

/// <summary>Administra las conexiones: las guarda, crea sus feeds y las prueba.</summary>
public sealed class ConnectionManager
{
    private static readonly string FilePath = Path.Combine(AppPaths.Root, "connections.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly object _feedsLock = new();
    private readonly Dictionary<string, IMarketDataFeed> _feeds = new();
    private Process? _mt5Bridge;

    public List<ConnectionProfile> Profiles { get; } = new();
    public event Action? Changed;

    public ConnectionManager()
    {
        Load();
        if (Profiles.Count == 0)
        {
            // ids iguales a los datos de mercado para que los espacios de trabajo viejos sigan andando
            Profiles.Add(new ConnectionProfile { Id = SimulatedFeed.FeedId, Kind = ConnectionKind.Simulator, Name = "Simulador", HistoryHours = 6 });
            Profiles.Add(new ConnectionProfile { Id = BinanceFeed.FuturesId, Kind = ConnectionKind.BinanceFutures, Name = "Binance Futures" });
            Profiles.Add(new ConnectionProfile { Id = BinanceFeed.SpotId, Kind = ConnectionKind.BinanceSpot, Name = "Binance Spot" });
            Profiles.Add(new ConnectionProfile { Id = BybitFeed.LinearId, Kind = ConnectionKind.Bybit, Name = "Bybit" });
            Profiles.Add(new ConnectionProfile { Id = RithmicFeed.FeedId, Kind = ConnectionKind.Rithmic, Name = "Rithmic", Enabled = false });
            Save();
        }
    }

    public IEnumerable<ConnectionProfile> Enabled => Profiles.Where(p => p.Enabled);

    /// <summary>Conexión de una cuenta de operar ("sim", la de Binance o rithmic|conexión|cuenta).</summary>
    public ConnectionProfile? FindForAccount(string accountId) =>
        (accountId.StartsWith("rithmic|", StringComparison.Ordinal) || accountId.StartsWith("tradovate|", StringComparison.Ordinal)) && accountId.Split('|') is { Length: >= 2 } parts
            ? Find(parts[1])
            : Find(accountId);

    public ConnectionProfile? Find(string id) => Profiles.FirstOrDefault(p => p.Id == id) ?? Profiles.FirstOrDefault(p => p.MarketDataId == id);

    private void Load()
    {
        try
        {
            var loaded = TradingHub.Common.AtomicFile.TryReadWithBackup(FilePath, static txt => JsonSerializer.Deserialize<List<ConnectionProfile>>(txt, Json));
            if (loaded != null) Profiles.AddRange(loaded);
        }
        catch (Exception ex)
        {
            this.LogWarn("No se pudieron leer las conexiones: " + ex.Message);
        }
    }

    public void Save()
    {
        TradingHub.Common.AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Profiles, Json), keepBackup: true);
        Changed?.Invoke();
    }

    public string GetSecret(ConnectionProfile p) => Keychain.Get(p.SecretAccount);

    public void SetSecret(ConnectionProfile p, string? secret) => Keychain.Set(p.SecretAccount, secret);

    public string GetSecret(ConnectionProfile p, string name) => Keychain.Get(p.SecretAccountFor(name));

    public void SetSecret(ConnectionProfile p, string name, string? secret) => Keychain.Set(p.SecretAccountFor(name), secret);

    /// <summary>Borra todos los secretos de una conexión (al eliminarla).</summary>
    public void ClearSecrets(ConnectionProfile p)
    {
        SetSecret(p, null);
        foreach (var name in new[] { "apisecret", "token", "refresh", "passphrase" }) SetSecret(p, name, null);
    }

    /// <summary>Cambió la configuración de una conexión (las de Rithmic avisan para que su sesión de órdenes también se actualice).</summary>
    public event Action<ConnectionProfile>? Reconfigured;

    /// <summary>Descarta el feed creado (por ejemplo, tras cambiar la configuración).</summary>
    public void Invalidate(ConnectionProfile p)
    {
        // Rithmic: el mismo feed vuelve a entrar con los datos nuevos. Descartarlo dejaba la sesión vieja andando
        // en los gráficos abiertos y la nueva le cortaba la conexión (Rithmic deja una sola sesión por usuario).
        IMarketDataFeed? existing;
        lock (_feedsLock) _feeds.TryGetValue(p.Id, out existing);
        if (p.IsRithmic && existing is RithmicFeed rf)
        {
            rf.Reconfigure(RithmicSettingsOf(p));
            Reconfigured?.Invoke(p);
            return;
        }

        // Exchanges cripto públicos y el simulador: los datos de mercado no dependen de la cuenta (las claves solo sirven para operar).
        // Descartar el feed dejaba los gráficos abiertos con uno cerrado («Cannot access a disposed object» al pedir historia)
        if (p.Kind == ConnectionKind.Simulator || p.IsPublicCryptoVenue)
        {
            Reconfigured?.Invoke(p);
            return;
        }

        IMarketDataFeed? removed = null;
        lock (_feedsLock)
        {
            if (_feeds.Remove(p.Id, out var f)) removed = f;
        }

        if (removed != null)
        {
            try { removed.Dispose(); }
            catch { /* ignorar */ }
        }

        Reconfigured?.Invoke(p);
    }

    public IMarketDataFeed GetFeed(string profileId)
    {
        var p = Find(profileId) ?? throw new KeyNotFoundException($"No existe la conexión {profileId}");
        lock (_feedsLock)
        {
            if (_feeds.TryGetValue(p.Id, out var f)) return f;
            f = p.Kind switch
            {
                ConnectionKind.Simulator => new SimulatedFeed(),
                ConnectionKind.BinanceFutures => new BinanceFeed(futures: true),
                ConnectionKind.BinanceSpot => new BinanceFeed(futures: false),
                ConnectionKind.Bybit => new BybitFeed(),
                ConnectionKind.Rithmic or ConnectionKind.AmpFutures => new RithmicFeed(RithmicSettingsOf(p)),
                ConnectionKind.Tradovate => TradovateFeedOf(p),
                ConnectionKind.CTrader => CTraderFeedOf(p),
                ConnectionKind.Oanda => new TradingHub.Feeds.Oanda.OandaFeed(OandaSettingsOf(p)),
                ConnectionKind.Alpaca => new TradingHub.Feeds.Alpaca.AlpacaFeed(AlpacaSettingsOf(p)),
                ConnectionKind.Databento => throw new NotSupportedException("Databento no da datos en vivo: se usa desde Datos para bajar historia de futuros."),
                ConnectionKind.OptionsData or ConnectionKind.EtfFlows => throw new NotSupportedException("Esta conexión da datos a los indicadores (opciones o ETF), no un mercado para gráficos."),
                ConnectionKind.Longbridge => LongbridgeFeedOf(p),
                ConnectionKind.Aggregate => AggregateFeedOf(p),
                ConnectionKind.Exness => new ExnessFeed(ExnessSettingsOf(p), p.MarketDataId),
                ConnectionKind.OkxSwap => new OkxFeed(spot: false),
                ConnectionKind.OkxSpot => new OkxFeed(spot: true),
                ConnectionKind.BitgetFutures => new BitgetFeed(spot: false),
                ConnectionKind.BitgetSpot => new BitgetFeed(spot: true),
                ConnectionKind.GateFutures => new GateFeed(),
                ConnectionKind.BybitSpot => new BybitFeed(spot: true),
                ConnectionKind.Coinbase => new CoinbaseFeed(),
                ConnectionKind.Kraken => new KrakenFeed(),
                ConnectionKind.Hyperliquid => new HyperliquidFeed(),
                ConnectionKind.Deribit => new DeribitFeed(),
                ConnectionKind.Mexc => new MexcFeed(),
                ConnectionKind.Tradier => new TradierFeed(TradierSettingsOf(p)),
                ConnectionKind.InteractiveBrokers when p.IbMode == IbMode.ClientPortal => new IbClientPortalFeed(IbSettingsOf(p), p.MarketDataId),
                _ => throw new NotSupportedException("Interactive Brokers en modo TWS/Gateway solo verifica la conexión. Cambiá a Client Portal API para ver datos y operar."),
            };
            _feeds[p.Id] = f;
            return f;
        }
    }

    public RithmicSettings RithmicSettingsOf(ConnectionProfile p) => new()
    {
        Uri = p.RithmicUri,
        System = p.RithmicSystem,
        User = p.RithmicUser,
        Password = GetSecret(p),
        AppName = p.RithmicAppName,
        Products = p.RithmicProducts,
        AggregatedQuotes = p.RithmicAggregatedQuotes,
        TimeoutMs = p.RithmicTimeoutMs,
    };

    public TradingHub.Feeds.Tradovate.TradovateSettings TradovateSettingsOf(ConnectionProfile p) => new()
    {
        Live = !p.Testnet,
        User = p.TradovateUser,
        Password = GetSecret(p),
        Cid = p.TradovateCid,
        Sec = GetSecret(p, "apisecret"),
        AppId = string.IsNullOrWhiteSpace(p.TradovateAppId) ? "TradingHub" : p.TradovateAppId,
        AppVersion = "1.0",
        DeviceId = p.DeviceId,
        Products = p.TradovateProducts,
        RestUrl = Environment.GetEnvironmentVariable("TRADINGHUB_TRADOVATE_REST") is { Length: > 0 } r ? r : null,
        UserSocketUrl = Environment.GetEnvironmentVariable("TRADINGHUB_TRADOVATE_WS") is { Length: > 0 } w ? w : null,
        MdSocketUrl = Environment.GetEnvironmentVariable("TRADINGHUB_TRADOVATE_MD") is { Length: > 0 } m ? m : null,
    };

    private TradingHub.Feeds.Tradovate.TradovateFeed TradovateFeedOf(ConnectionProfile p)
    {
        // los secretos se leen una vez (cada lectura del Llavero es un proceso)
        var settings = TradovateSettingsOf(p);
        return new TradingHub.Feeds.Tradovate.TradovateFeed(() => settings);
    }

    public TradingHub.Feeds.CTrader.CTraderSettings CTraderSettingsOf(ConnectionProfile p) => new()
    {
        Live = !p.Testnet,
        ClientId = p.CTraderClientId,
        ClientSecret = GetSecret(p),
        AccessToken = GetSecret(p, "token"),
        RefreshToken = GetSecret(p, "refresh"),
        TraderLogin = p.CTraderLogin,
        Url = Environment.GetEnvironmentVariable("TRADINGHUB_CTRADER_URL") is { Length: > 0 } u ? u : null,
    };

    private TradingHub.Feeds.CTrader.CTraderFeed CTraderFeedOf(ConnectionProfile p)
    {
        var settings = CTraderSettingsOf(p);
        var feed = new TradingHub.Feeds.CTrader.CTraderFeed(() => settings, p.MarketDataId);
        // la Open API renueva el token: se guarda el nuevo en el Llavero
        feed.Session.TokensRefreshed += (access, refresh) =>
        {
            settings.AccessToken = access;
            settings.RefreshToken = refresh;
            SetSecret(p, "token", access);
            SetSecret(p, "refresh", refresh);
        };
        return feed;
    }

    public TradingHub.Feeds.Oanda.OandaSettings OandaSettingsOf(ConnectionProfile p) => new()
    {
        Practice = p.Testnet,
        Token = GetSecret(p),
        AccountId = p.OandaAccount,
        RestUrl = Environment.GetEnvironmentVariable("TRADINGHUB_OANDA_REST") is { Length: > 0 } r ? r : null,
        StreamUrl = Environment.GetEnvironmentVariable("TRADINGHUB_OANDA_STREAM") is { Length: > 0 } s ? s : null,
    };

    public AlpacaSettings AlpacaSettingsOf(ConnectionProfile p) => new()
    {
        Paper = p.Testnet,
        KeyId = p.ApiKey,
        Secret = GetSecret(p),
        LiveFeed = p.AlpacaLiveFeed is "sip" ? "sip" : "iex",
        DataUrl = Environment.GetEnvironmentVariable("TRADINGHUB_ALPACA_DATA") is { Length: > 0 } d ? d : null,
        TradingUrl = Environment.GetEnvironmentVariable("TRADINGHUB_ALPACA_TRADING") is { Length: > 0 } t ? t : null,
        StreamUrl = Environment.GetEnvironmentVariable("TRADINGHUB_ALPACA_STREAM") is { Length: > 0 } st ? st : null,
    };

    public ExnessSettings ExnessSettingsOf(ConnectionProfile p) => new()
    {
        Mode = p.ExnessMode,
        BridgeUrl = string.IsNullOrWhiteSpace(p.ExnessBridgeUrl) ? ExnessSettings.DefaultBridgeUrl : p.ExnessBridgeUrl,
        MetaApiRegion = string.IsNullOrWhiteSpace(p.ExnessMetaApiRegion) ? "new-york" : p.ExnessMetaApiRegion,
        MetaApiBaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_METAAPI_URL") is { Length: > 0 } u ? u : null,
        MetaApiAccountId = p.ExnessMetaApiAccountId,
        Token = GetSecret(p, "token"),
        Mt5Login = p.ExnessMt5Login,
        Mt5Server = p.ExnessMt5Server,
        IsReal = !p.Testnet,
    };

    public OkxAccountSettings OkxSettingsOf(ConnectionProfile p) => new()
    {
        Spot = p.Kind == ConnectionKind.OkxSpot,
        Demo = p.Testnet,
        ApiKey = p.ApiKey,
        ApiSecret = GetSecret(p),
        Passphrase = GetSecret(p, "passphrase"),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_OKX_URL") is { Length: > 0 } u ? u : string.IsNullOrWhiteSpace(p.VenueServer) ? null : p.VenueServer,
    };

    public BitgetAccountSettings BitgetSettingsOf(ConnectionProfile p) => new()
    {
        Spot = p.Kind == ConnectionKind.BitgetSpot,
        Demo = p.Testnet,
        ApiKey = p.ApiKey,
        ApiSecret = GetSecret(p),
        Passphrase = GetSecret(p, "passphrase"),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_BITGET_URL") is { Length: > 0 } u ? u : string.IsNullOrWhiteSpace(p.VenueServer) ? null : p.VenueServer,
    };

    public GateAccountSettings GateSettingsOf(ConnectionProfile p) => new()
    {
        Testnet = p.Testnet,
        ApiKey = p.ApiKey,
        ApiSecret = GetSecret(p),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_GATE_URL") is { Length: > 0 } u ? u : string.IsNullOrWhiteSpace(p.VenueServer) ? null : p.VenueServer,
    };

    public IbSettings IbSettingsOf(ConnectionProfile p) => new()
    {
        Host = string.IsNullOrWhiteSpace(p.IbHost) ? "127.0.0.1" : p.IbHost,
        Port = p.IbPort > 0 ? p.IbPort : 5000,
        AccountId = p.IbAccountId,
        Paper = p.Testnet,
        Symbols = p.IbSymbols.Count > 0 ? new List<string>(p.IbSymbols) : new List<string>(IbSettings.DefaultSymbols),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_IB_URL") is { Length: > 0 } u ? u : null,
    };

    public TradierSettings TradierSettingsOf(ConnectionProfile p) => new()
    {
        Sandbox = p.Testnet,
        Token = GetSecret(p),
        AccountId = p.TradierAccount,
        Symbols = p.TradierSymbols.Count > 0 ? new List<string>(p.TradierSymbols) : new List<string>(TradierSettings.DefaultSymbols),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_TRADIER_URL") is { Length: > 0 } u ? u : null,
    };

    /// <summary>Busca el script del puente local MT5 (junto al ejecutable o en el árbol del proyecto).</summary>
    public static string? FindMt5BridgeScript()
    {
        string rel = Path.Combine("tools", "mt5-bridge", "kvp_mt5_bridge.py");
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, rel);
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        return null;
    }

    /// <summary>Lanza el puente local MT5 en segundo plano pasando contraseña y token solo por variables de entorno.</summary>
    public async Task<(bool Ok, string Message)> StartLocalMt5BridgeAsync(ConnectionProfile p)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "El puente local MT5 requiere Windows (el paquete oficial MetaTrader5 solo corre en Windows). En macOS/Linux usá MetaApi.");

        string? script = FindMt5BridgeScript();
        if (script == null)
            return (false, "No se encontró tools/mt5-bridge/kvp_mt5_bridge.py junto al ejecutable.");

        string host = "127.0.0.1";
        int port = 18555;
        if (Uri.TryCreate(string.IsNullOrWhiteSpace(p.ExnessBridgeUrl) ? ExnessSettings.DefaultBridgeUrl : p.ExnessBridgeUrl.Trim(), UriKind.Absolute, out var uri))
        {
            if (!IbSettings.IsLoopbackHost(uri.Host))
                return (false, $"La URL {uri.Host} no es local. Iniciá kvp_mt5_bridge.py manualmente en tu servidor/VPS.");
            host = uri.Host;
            if (uri.Port > 0) port = uri.Port;
        }

        lock (_feedsLock)
        {
            if (_mt5Bridge != null && !_mt5Bridge.HasExited)
                return (true, $"El puente local MT5 ya está corriendo (PID {_mt5Bridge.Id}). Tocá «Probar conexión».");
            _mt5Bridge?.Dispose();
            _mt5Bridge = null;
        }

        string password = GetSecret(p);
        string token = GetSecret(p, "token");
        foreach (var (exe, prefix) in new[] { ("py", new[] { "-3" }), ("python", Array.Empty<string>()) })
        {
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(script) ?? AppContext.BaseDirectory,
                };
                foreach (var a in prefix) psi.ArgumentList.Add(a);
                psi.ArgumentList.Add(script);
                psi.ArgumentList.Add("--host");
                psi.ArgumentList.Add(host);
                psi.ArgumentList.Add("--port");
                psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!string.IsNullOrWhiteSpace(p.ExnessMt5Login))
                {
                    psi.ArgumentList.Add("--login");
                    psi.ArgumentList.Add(p.ExnessMt5Login.Trim());
                }

                if (!string.IsNullOrWhiteSpace(p.ExnessMt5Server))
                {
                    psi.ArgumentList.Add("--server");
                    psi.ArgumentList.Add(p.ExnessMt5Server.Trim());
                }

                if (!string.IsNullOrWhiteSpace(password)) psi.Environment["KVP_MT5_PASSWORD"] = password;
                if (!string.IsNullOrWhiteSpace(token)) psi.Environment["KVP_MT5_TOKEN"] = token;

                var proc = Process.Start(psi);
                if (proc == null) continue;
                var tail = new Queue<string>();
                void Append(string? line)
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    lock (tail)
                    {
                        tail.Enqueue(line.Trim());
                        while (tail.Count > 6) tail.Dequeue();
                    }
                }

                proc.OutputDataReceived += (_, e) => Append(e.Data);
                proc.ErrorDataReceived += (_, e) => Append(e.Data);
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                await Task.Delay(1200).ConfigureAwait(false);
                if (proc.HasExited)
                {
                    string err;
                    lock (tail) err = string.Join(" | ", tail);
                    proc.Dispose();
                    return (false, string.IsNullOrEmpty(err)
                        ? "El puente MT5 se cerró al iniciar. Verificá que MetaTrader 5 esté abierto y ejecutá: pip install MetaTrader5"
                        : $"El puente MT5 se cerró al iniciar: {err}");
                }

                lock (_feedsLock) _mt5Bridge = proc;
                return (true, $"Puente MT5 iniciado en http://{host}:{port} (PID {proc.Id}). Tocá «Probar conexión».");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // probar el siguiente ejecutable de Python
            }
            catch (Exception ex)
            {
                return (false, $"No se pudo iniciar Python: {ex.Message}");
            }
        }

        return (false, "No se encontró Python 3 en el sistema. Instalá Python 3 y ejecutá: pip install MetaTrader5");
    }

    public TradingHub.Feeds.Longbridge.LongbridgeSettings LongbridgeSettingsOf(ConnectionProfile p) => new()
    {
        ClientId = p.LongbridgeClientId,
        Region = p.LongbridgeRegion == "cn" ? "cn" : "global",
        AccessToken = GetSecret(p, "token"),
        RefreshToken = GetSecret(p, "refresh"),
        ExpiresAt = p.LongbridgeExpiresAt,
        Symbols = p.LongbridgeSymbols.Count > 0 ? new List<string>(p.LongbridgeSymbols) : new List<string>(TradingHub.Feeds.Longbridge.LongbridgeOAuth.DefaultSymbols),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_LONGBRIDGE_URL") is { Length: > 0 } u ? u : null,
        QuoteWsUrl = Environment.GetEnvironmentVariable("TRADINGHUB_LONGBRIDGE_WS") is { Length: > 0 } w ? w : null,
    };

    private TradingHub.Feeds.Longbridge.LongbridgeFeed LongbridgeFeedOf(ConnectionProfile p)
    {
        var settings = LongbridgeSettingsOf(p);
        // los tokens se renuevan solos: el nuevo va al Llavero y el vencimiento al perfil
        settings.TokensRefreshed = s =>
        {
            SetSecret(p, "token", s.AccessToken);
            SetSecret(p, "refresh", s.RefreshToken);
            p.LongbridgeExpiresAt = s.ExpiresAt;
            Save();
        };
        return new TradingHub.Feeds.Longbridge.LongbridgeFeed(settings);
    }

    private readonly Dictionary<string, IMarketDataFeed> _publicVenues = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Un mercado público para el agregado (uno por exchange, compartido por todas las conexiones agregadas).</summary>
    private IMarketDataFeed PublicVenue(TradingHub.Feeds.Venues.CryptoVenues.Entry v)
    {
        lock (_publicVenues)
        {
            if (!_publicVenues.TryGetValue(v.Id, out var f)) _publicVenues[v.Id] = f = v.Create();
            return f;
        }
    }

    /// <summary>Cripto agregado: suma las operaciones y velas de los mercados elegidos (Binance Futures + Bybit por defecto).</summary>
    private AggregateFeed AggregateFeedOf(ConnectionProfile p)
    {
        var sources = new List<IMarketDataFeed>();
        foreach (var id in p.AggregateSources)
        {
            var src = Profiles.FirstOrDefault(x => x.MarketDataId == id && x.IsPublicCryptoVenue);
            if (src != null)
            {
                sources.Add(GetFeed(src.Id));
                continue;
            }

            // sin perfil: los mercados públicos se crean igual (no necesitan cuenta)
            if (TradingHub.Feeds.Venues.CryptoVenues.Find(id) is { } v) sources.Add(PublicVenue(v));
        }

        // spot / perpetuos / ambos (como el filtro de LiquidityMapperFast); si el filtro deja todo afuera, se usan todos
        var filtered = p.AggregateMarkets switch
        {
            AggregateMarkets.Spot => sources.Where(f => f is TradingHub.Feeds.Venues.ICryptoVenue { IsSpot: true }).ToList(),
            AggregateMarkets.Perpetual => sources.Where(f => f is not TradingHub.Feeds.Venues.ICryptoVenue { IsSpot: true }).ToList(),
            _ => sources,
        };
        if (filtered.Count > 0) sources = filtered;
        if (sources.Count > TradingHub.Feeds.AggregateFeed.SourceSlots) sources = sources.Take(TradingHub.Feeds.AggregateFeed.SourceSlots).ToList();

        if (sources.Count == 0) sources.Add(new BinanceFeed(futures: true));
        return new AggregateFeed(sources) { AggregateBook = p.AggregateBook };
    }

    /// <summary>Los subyacentes que escribió el usuario (BTC, ETH, SPY…), en mayúsculas.</summary>
    public static IReadOnlyList<string> UnderlyingsOf(ConnectionProfile p) =>
        p.ExternalUnderlyings.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(u => u.Trim().ToUpperInvariant()).ToList();

    /// <summary>El proveedor de opciones de una conexión (null si falta la dirección de la API propia).</summary>
    public TradingHub.Feeds.External.IOptionsProvider? OptionsProviderOf(ConnectionProfile p) => p.OptionsSource switch
    {
        OptionsSource.Deribit => new TradingHub.Feeds.External.DeribitOptions(),
        _ => string.IsNullOrWhiteSpace(p.ExternalUrl) ? null : new TradingHub.Feeds.External.JsonOptionsApi(p.ExternalUrl.Trim(), p.ExternalHeader, GetSecret(p), UnderlyingsOf(p)),
    };

    /// <summary>El proveedor de flujos de ETF de una conexión (null si falta la dirección).</summary>
    public TradingHub.Feeds.External.IEtfFlowsProvider? EtfProviderOf(ConnectionProfile p) =>
        string.IsNullOrWhiteSpace(p.ExternalUrl) ? null : new TradingHub.Feeds.External.JsonEtfFlowsApi(p.ExternalUrl.Trim(), p.ExternalHeader, GetSecret(p));

    private string _externalKey = "";

    /// <summary>
    /// Conecta los datos de afuera de los indicadores (la primera conexión activa de opciones y de ETF). Sin conexión, los
    /// indicadores dicen que no hay datos; cuando se agrega una, empiezan a andar solos.
    /// </summary>
    public void ApplyExternalData()
    {
        var opt = Enabled.FirstOrDefault(p => p.Kind == ConnectionKind.OptionsData);
        var etf = Enabled.FirstOrDefault(p => p.Kind == ConnectionKind.EtfFlows);
        string Sig(ConnectionProfile? p) => p == null ? "-" : string.Join("|", p.Id, p.OptionsSource, p.ExternalUrl, p.ExternalHeader, p.ExternalUnderlyings, GetSecret(p).GetHashCode());
        string key = Sig(opt) + "#" + Sig(etf);
        if (key == _externalKey) return;
        _externalKey = key;
        TradingHub.Feeds.External.OptionsData.Provider = opt == null ? null : OptionsProviderOf(opt);
        TradingHub.Feeds.External.EtfFlows.Provider = etf == null ? null : EtfProviderOf(etf);
    }

    /// <summary>Cliente de Databento con la API key de la conexión (TRADINGHUB_DATABENTO_URL lo apunta a otro servidor).</summary>
    public TradingHub.Feeds.Databento.DatabentoClient DatabentoOf(ConnectionProfile p) =>
        new(GetSecret(p), Environment.GetEnvironmentVariable("TRADINGHUB_DATABENTO_URL") is { Length: > 0 } u ? u : null);

    public TradingHub.Feeds.Bybit.BybitAccountSettings BybitSettingsOf(ConnectionProfile p) => new()
    {
        Environment = p.BybitEnv,
        ApiKey = p.ApiKey,
        ApiSecret = GetSecret(p),
        BaseUrl = Environment.GetEnvironmentVariable("TRADINGHUB_BYBIT_URL") is { Length: > 0 } u ? u : string.IsNullOrWhiteSpace(p.BybitServer) ? null : p.BybitServer,
    };

    public BinanceAccountSettings BinanceSettingsOf(ConnectionProfile p) => new()
    {
        Futures = p.Kind == ConnectionKind.BinanceFutures,
        Testnet = p.Testnet,
        ApiKey = p.ApiKey,
        ApiSecret = GetSecret(p),
    };

    /// <summary>Prueba una conexión y devuelve un mensaje para mostrar.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(ConnectionProfile p, CancellationToken ct)
    {
        try
        {
            switch (p.Kind)
            {
                case ConnectionKind.Simulator:
                    return (true, "El simulador no necesita conexión.");
                case ConnectionKind.BinanceFutures:
                case ConnectionKind.BinanceSpot:
                {
                    using var feed = new BinanceFeed(p.Kind == ConnectionKind.BinanceFutures);
                    var inst = await feed.GetInstrumentsAsync(ct);
                    using var acc = new BinanceAccountClient(BinanceSettingsOf(p));
                    var (ok, msg) = await acc.TestAsync(ct);
                    return (ok, $"{inst.Count} instrumentos disponibles. {msg}");
                }
                case ConnectionKind.Bybit:
                {
                    using var feed = new BybitFeed();
                    var inst = await feed.GetInstrumentsAsync(ct);
                    if (string.IsNullOrWhiteSpace(p.ApiKey)) return (true, $"{inst.Count} perpetuos disponibles (datos públicos). Sin API key: solo datos.");
                    using var acc = new TradingHub.Feeds.Bybit.BybitAccountClient(BybitSettingsOf(p));
                    var (ok, msg) = await acc.TestAsync(ct);
                    return (ok, $"{inst.Count} perpetuos disponibles. {msg}");
                }
                case ConnectionKind.Rithmic:
                case ConnectionKind.AmpFutures:
                {
                    var systems = await RithmicClient.ListSystemsAsync(p.RithmicUri, ct);
                    if (string.IsNullOrWhiteSpace(p.RithmicUser))
                        return (true, $"Servidor OK: {systems.Count} sistemas disponibles. Completá usuario y contraseña para iniciar sesión.");
                    // con la misma sesión de los gráficos: un login aparte cortaría la que está andando
                    var (ok, message) = await ((RithmicFeed)GetFeed(p.Id)).TestAsync(ct);
                    return (ok, ok ? $"Conectado a {p.RithmicSystem}. {message}" : message);
                }
                case ConnectionKind.InteractiveBrokers:
                    return p.IbMode == IbMode.ClientPortal
                        ? await ((IbClientPortalFeed)GetFeed(p.Id)).TestAsync(ct)
                        : await IbProbe.TestAsync(p.IbHost, p.IbPort, ct);
                case ConnectionKind.Tradovate:
                    return await ((TradingHub.Feeds.Tradovate.TradovateFeed)GetFeed(p.Id)).TestAsync(ct);
                case ConnectionKind.CTrader:
                    return await ((TradingHub.Feeds.CTrader.CTraderFeed)GetFeed(p.Id)).TestAsync(ct);
                case ConnectionKind.Oanda:
                {
                    var (ok, msg) = await ((OandaFeed)GetFeed(p.Id)).TestAsync(ct);
                    if (!ok) return (false, msg);
                    using var acc = new OandaAccountClient(OandaSettingsOf(p));
                    var (_, amsg) = await acc.TestAsync(ct);
                    return (true, $"{msg} {amsg}");
                }
                case ConnectionKind.Alpaca:
                {
                    var (ok, msg) = await ((AlpacaFeed)GetFeed(p.Id)).TestAsync(ct);
                    if (!ok) return (false, msg);
                    using var acc = new AlpacaAccountClient(AlpacaSettingsOf(p));
                    var (aok, amsg) = await acc.TestAsync(ct);
                    return (aok, $"{msg} {amsg}");
                }
                case ConnectionKind.Exness:
                {
                    using var feed = new ExnessFeed(ExnessSettingsOf(p), p.MarketDataId);
                    var (ok, msg) = await feed.TestAsync(ct);
                    if (!ok) return (false, msg);
                    var inst = await feed.GetInstrumentsAsync(ct);
                    return (true, $"{inst.Count} símbolos disponibles. {msg}");
                }
                case ConnectionKind.OkxSwap:
                case ConnectionKind.OkxSpot:
                {
                    var inst = await GetFeed(p.Id).GetInstrumentsAsync(ct);
                    if (string.IsNullOrWhiteSpace(p.ApiKey)) return (true, $"{inst.Count} instrumentos disponibles (datos públicos + velas). Sin API key: solo datos.");
                    using var acc = new OkxAccountClient(OkxSettingsOf(p));
                    var (ok, msg) = await acc.TestAsync(ct);
                    return (ok, $"{inst.Count} instrumentos disponibles. {msg}");
                }
                case ConnectionKind.BitgetFutures:
                case ConnectionKind.BitgetSpot:
                {
                    var inst = await GetFeed(p.Id).GetInstrumentsAsync(ct);
                    if (string.IsNullOrWhiteSpace(p.ApiKey)) return (true, $"{inst.Count} instrumentos disponibles (datos públicos + velas). Sin API key: solo datos.");
                    using var acc = new BitgetAccountClient(BitgetSettingsOf(p));
                    var (ok, msg) = await acc.TestAsync(ct);
                    return (ok, $"{inst.Count} instrumentos disponibles. {msg}");
                }
                case ConnectionKind.GateFutures:
                {
                    var inst = await GetFeed(p.Id).GetInstrumentsAsync(ct);
                    if (string.IsNullOrWhiteSpace(p.ApiKey)) return (true, $"{inst.Count} perpetuos disponibles (datos públicos + velas). Sin API key: solo datos.");
                    using var acc = new GateAccountClient(GateSettingsOf(p));
                    var (ok, msg) = await acc.TestAsync(ct);
                    return (ok, $"{inst.Count} perpetuos disponibles. {msg}");
                }
                case ConnectionKind.BybitSpot:
                case ConnectionKind.Coinbase:
                case ConnectionKind.Kraken:
                case ConnectionKind.Hyperliquid:
                case ConnectionKind.Deribit:
                case ConnectionKind.Mexc:
                {
                    var inst = await GetFeed(p.Id).GetInstrumentsAsync(ct);
                    return (true, $"{inst.Count} instrumentos disponibles (datos públicos + velas, sin cuenta).");
                }
                case ConnectionKind.Tradier:
                {
                    using var acc = new TradierAccountClient(TradierSettingsOf(p));
                    return await acc.TestAsync(ct);
                }
                case ConnectionKind.Longbridge:
                    return await ((TradingHub.Feeds.Longbridge.LongbridgeFeed)GetFeed(p.Id)).TestAsync(ct);
                case ConnectionKind.Aggregate:
                {
                    var inst = await GetFeed(p.Id).GetInstrumentsAsync(ct);
                    return (true, $"{inst.Count} instrumentos en común entre los mercados elegidos (datos públicos, sin cuenta).");
                }
                case ConnectionKind.OptionsData:
                {
                    var provider = OptionsProviderOf(p);
                    if (provider == null) return (false, "Falta la dirección de la API.");
                    string under = UnderlyingsOf(p).FirstOrDefault() ?? "BTC";
                    var chain = await provider.ChainAsync(under, ct);
                    if (chain == null || chain.Contracts.Count == 0) return (false, $"{provider.Name} no devolvió opciones de {under}.");
                    int expiries = chain.Contracts.Select(c => c.Expiry).Distinct().Count();
                    return (true, $"{provider.Name}: {chain.Contracts.Count} contratos de {under} en {expiries} vencimientos (subyacente {chain.Spot:0.##}). Los indicadores de opciones ya los usan.");
                }
                case ConnectionKind.EtfFlows:
                {
                    var provider = EtfProviderOf(p);
                    if (provider == null) return (false, "Falta la dirección de la API.");
                    string asset = UnderlyingsOf(p).FirstOrDefault() ?? "BTC";
                    var days = await provider.DailyAsync(asset, DateTime.UtcNow.AddDays(-14), DateTime.UtcNow, ct);
                    if (days.Count == 0) return (false, $"La API no devolvió días de {asset} en las últimas dos semanas.");
                    var lastDay = days.OrderBy(d => d.Date).Last();
                    return (true, $"{days.Count} días de {asset}; el último ({lastDay.Date:dd/MM}) {lastDay.NetUsd / 1e6:+0.0;-0.0} M USD.");
                }
                case ConnectionKind.Databento:
                {
                    if (string.IsNullOrWhiteSpace(GetSecret(p))) return (false, "Falta la API key de Databento.");
                    using var db = DatabentoOf(p);
                    var (start, end) = await db.RangeAsync(ct);
                    // costo de un día de NQ, para que se vea cuánto rinden los créditos (no baja nada)
                    var day = DateOnly.FromDateTime(end.AddDays(-3));
                    while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(-1);
                    decimal cost = await db.CostAsync("NQ", day, day, ct);
                    return (true, $"API key OK. Globex desde {start:dd/MM/yyyy} hasta {end:dd/MM/yyyy}. Un día de NQ tick a tick cuesta ≈ US$ {cost:0.00} de tus créditos.");
                }
            }
        }
        catch (Exception ex)
        {
            return (false, NetworkProxy.Explain(ex));
        }

        return (false, "Tipo de conexión desconocido");
    }

    public void DisposeAll()
    {
        IMarketDataFeed[] feeds;
        lock (_feedsLock)
        {
            feeds = _feeds.Values.ToArray();
            _feeds.Clear();
        }

        foreach (var f in feeds)
        {
            try { f.Dispose(); }
            catch { /* ignorar */ }
        }

        lock (_publicVenues)
        {
            foreach (var f in _publicVenues.Values)
            {
                try { f.Dispose(); }
                catch { /* ignorar */ }
            }

            _publicVenues.Clear();
        }

        Process? bridge;
        lock (_feedsLock)
        {
            bridge = _mt5Bridge;
            _mt5Bridge = null;
        }

        if (bridge != null)
        {
            try
            {
                if (!bridge.HasExited) bridge.Kill(entireProcessTree: true);
            }
            catch { /* ignorar */ }
            finally { bridge.Dispose(); }
        }
    }
}
