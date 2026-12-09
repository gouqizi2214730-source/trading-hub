using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using TradingHub.Rendering.Context;
using TradingHub.Rendering.Tools;

namespace TradingHub.Indicators.Native;

/// <summary>
/// Perfil de volumen por sesión (o por semana) dibujado sobre las velas, con POC, VAH y VAL. Reemplazado por
/// <see cref="VpUltimate.VpProfile"/> (que lo incluye): queda oculto de la biblioteca para abrir los gráficos guardados.
/// </summary>
[Browsable(false)]
[DisplayName("Perfil de volumen por sesión")]
[Category(IndicatorCategories.VolumeProfile)]
public class SessionVolumeProfile : Indicator
{
    public enum ProfilePeriod
    {
        [Display(Name = "Sesión (día)")] Session,
        [Display(Name = "Semana")] Week,
        [Display(Name = "Toda la historia visible")] Visible,
    }

    public enum ProfileKind
    {
        [Display(Name = "Volumen")] Volume,
        [Display(Name = "Delta")] Delta,
        [Display(Name = "Bid / Ask")] BidAsk,
    }

    public enum RowSizing
    {
        [Display(Name = "Ticks por fila")] Ticks,
        [Display(Name = "Cantidad de filas")] Rows,
    }

    private sealed class Profile
    {
        public int StartBar;
        public int EndBar;
        public int CommittedEnd = -1;
        // Indexado por tick entero (long) para evitar hash decimal y árboles SortedDictionary intermedios
        public readonly Dictionary<long, (decimal Bid, decimal Ask)> Committed = new(512);
        public long MinTick = long.MaxValue;
        public long MaxTick = long.MinValue;

        // las filas que se dibujan: los niveles juntados de a RowSize (precio = el de abajo de cada fila)
        public SortedDictionary<decimal, (decimal Bid, decimal Ask)> Rows = new();
        public decimal RowSize;
        public decimal Poc;
        public decimal Vah;
        public decimal Val;
        public decimal MaxVolume;
        public decimal Total;

        /// <summary>Sesión cerrada y calculada (no se vuelve a tocar).</summary>
        public bool Final;
    }

    /// <summary>Lo calculado de una sesión cerrada (se reusa mientras sus velas no cambien).</summary>
    private sealed record Done(string Fingerprint, SortedDictionary<decimal, (decimal Bid, decimal Ask)> Rows, decimal RowSize, decimal Poc, decimal Vah, decimal Val, decimal MaxVolume, decimal Total);

    // compartido entre gráficos y recálculos (al cargar más historia, cambiar de pestaña…): las sesiones cerradas no se
    // vuelven a calcular si sus velas son las mismas
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Done> DoneCache = new();
    private const int MaxCached = 20_000;

    private readonly List<Profile> _profiles = new();
    private ProfilePeriod _period = ProfilePeriod.Session;
    private int _valueArea = 70;
    private RowSizing _rowSizing = RowSizing.Ticks;
    private int _ticksPerRow = 1;
    private int _rowCount = 60;

    public SessionVolumeProfile() : base(true)
    {
        DataSeries[0].IsHidden = true;
        ((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;
        EnableCustomDrawing = true;
        SubscribeToDrawingEvents(DrawingLayouts.Final);
        DrawAbovePrice = false;
    }

    [Display(Name = "Período", GroupName = "Cálculo", Order = 10)]
    public ProfilePeriod Period { get => _period; set { _period = value; RecalculateValues(); } }

    [Display(Name = "Área de valor (%)", GroupName = "Cálculo", Order = 20)]
    [Range(10, 100)]
    public int ValueAreaPercent { get => _valueArea; set { _valueArea = Math.Clamp(value, 10, 100); RecalculateValues(); } }

    [Display(Name = "Tamaño de las filas", GroupName = "Filas", Order = 22)]
    public RowSizing RowMode { get => _rowSizing; set { _rowSizing = value; RecalculateValues(); } }

    [Display(Name = "Ticks por fila", GroupName = "Filas", Order = 24)]
    [Range(1, 10000)]
    public int TicksPerRow { get => _ticksPerRow; set { _ticksPerRow = Math.Clamp(value, 1, 10000); RecalculateValues(); } }

    [Display(Name = "Cantidad de filas (aprox.)", GroupName = "Filas", Order = 26)]
    [Range(5, 1000)]
    public int RowCount { get => _rowCount; set { _rowCount = Math.Clamp(value, 5, 1000); RecalculateValues(); } }

    [Display(Name = "Tipo", GroupName = "Visualización", Order = 30)]
    public ProfileKind Kind { get; set; } = ProfileKind.Volume;

    [Display(Name = "Ancho máximo (% de la sesión)", GroupName = "Visualización", Order = 40)]
    [Range(5, 100)]
    public int WidthPercent { get; set; } = 70;

    [Display(Name = "Color del perfil", GroupName = "Visualización", Order = 50)]
    public Color ProfileColor { get; set; } = Color.FromArgb(70, 110, 140, 190);

    [Display(Name = "Color del área de valor", GroupName = "Visualización", Order = 60)]
    public Color ValueAreaColor { get; set; } = Color.FromArgb(110, 120, 160, 220);

    [Display(Name = "Color del POC", GroupName = "Visualización", Order = 70)]
    public Color PocColor { get; set; } = Color.FromArgb(255, 255, 196, 0);

    [Display(Name = "Extender POC hasta tocar", GroupName = "Visualización", Order = 80)]
    public bool ExtendPoc { get; set; } = true;

    [Display(Name = "Mostrar VAH / VAL", GroupName = "Visualización", Order = 90)]
    public bool ShowValueAreaLines { get; set; } = true;

    [Display(Name = "Grosor del POC", GroupName = "Líneas", Order = 100)]
    [Range(1, 10)]
    public int PocWidth { get; set; } = 1;

    [Display(Name = "Estilo del POC", GroupName = "Líneas", Order = 105)]
    public LineDashStyle PocStyle { get; set; } = LineDashStyle.Solid;

    [Display(Name = "Grosor de VAH / VAL", GroupName = "Líneas", Order = 110)]
    [Range(1, 10)]
    public int ValueAreaLineWidth { get; set; } = 1;

    [Display(Name = "Estilo de VAH / VAL", GroupName = "Líneas", Order = 115)]
    public LineDashStyle ValueAreaLineStyle { get; set; } = LineDashStyle.Dash;

    [Display(Name = "Color de VAH / VAL", GroupName = "Líneas", Order = 120)]
    public Color ValueAreaLineColor { get; set; } = Color.FromArgb(110, 120, 160, 220);

    protected override void OnRecalculate() => _profiles.Clear();

    protected override void OnCalculate(int bar, decimal value)
    {
        bool newProfile = bar == 0 || _profiles.Count == 0 || _period switch
        {
            ProfilePeriod.Session => IsNewSession(bar),
            ProfilePeriod.Week => IsNewWeek(bar),
            _ => false,
        };

        if (newProfile && (_profiles.Count == 0 || _profiles[^1].StartBar != bar))
        {
            // la sesión anterior se cerró: se calcula (o se toma de lo ya calculado) una sola vez
            if (_profiles.Count > 0) Finalize(_profiles[^1]);
            _profiles.Add(new Profile { StartBar = bar, EndBar = bar, CommittedEnd = bar - 1 });
        }

        var p = _profiles[^1];
        p.EndBar = bar;
        // en la historia solo se anota hasta dónde llega la sesión; el cálculo se hace al cerrarla o en la última vela
        if (bar < CurrentBar - 1) return;

        // las barras cerradas se acumulan una sola vez; la barra actual se suma aparte en cada tick
        while (p.CommittedEnd < bar - 1)
        {
            p.CommittedEnd++;
            AddTo(p.Committed, p.CommittedEnd, ref p.MinTick, ref p.MaxTick);
        }

        Finish(p, liveBar: bar);
    }

    /// <summary>Clave de lo que cambia el resultado de una sesión: el instrumento, los ajustes y sus velas.</summary>
    private string Fingerprint(Profile p)
    {
        decimal vol = 0, delta = 0;
        for (int b = p.StartBar; b <= p.EndBar; b++)
        {
            var c = GetCandle(b);
            vol += c.Volume;
            delta += c.Delta;
        }

        return string.Join("|", InstrumentInfo?.Instrument ?? "", Tick, _period, _rowSizing, _ticksPerRow, _rowCount, _valueArea,
            GetCandle(p.StartBar).Time.Ticks, GetCandle(p.EndBar).Time.Ticks, p.EndBar - p.StartBar, vol, delta);
    }

    /// <summary>Calcula una sesión cerrada (o la toma de lo ya calculado si sus velas no cambiaron).</summary>
    private void Finalize(Profile p)
    {
        if (p.Final) return;
        string key = Fingerprint(p);
        if (p.CommittedEnd < p.StartBar && (DoneCache.TryGetValue(key, out var d) || (d = FromDisk(key)) != null))
        {
            p.Rows = d.Rows;
            p.RowSize = d.RowSize;
            p.Poc = d.Poc;
            p.Vah = d.Vah;
            p.Val = d.Val;
            p.MaxVolume = d.MaxVolume;
            p.Total = d.Total;
            p.Final = true;
            return;
        }

        while (p.CommittedEnd < p.EndBar)
        {
            p.CommittedEnd++;
            AddTo(p.Committed, p.CommittedEnd, ref p.MinTick, ref p.MaxTick);
        }

        Finish(p, liveBar: -1);
        p.Committed.Clear(); // ya no hace falta: libera memoria
        p.Final = true;
        if (DoneCache.Count > MaxCached) DoneCache.Clear();
        var done = new Done(key, p.Rows, p.RowSize, p.Poc, p.Vah, p.Val, p.MaxVolume, p.Total);
        DoneCache[key] = done;
        ToDisk(done);
    }

    // en disco (ResultCache): al volver a abrir Trading Hub, o después de actualizarla, las sesiones cerradas no se
    // recalculan
    private string DiskBucket => string.Join("|", "svp1", InstrumentInfo?.Instrument ?? "", Tick, _period, _rowSizing, _ticksPerRow, _rowCount, _valueArea);

    private Done? FromDisk(string key)
    {
        if (!ResultCache.TryGet(DiskBucket, key, out var bytes)) return null;
        try
        {
            using var r = new BinaryReader(new MemoryStream(bytes));
            decimal rowSize = r.ReadDecimal(), poc = r.ReadDecimal(), vah = r.ReadDecimal(), val = r.ReadDecimal(), max = r.ReadDecimal(), total = r.ReadDecimal();
            int n = r.ReadInt32();
            var rows = new SortedDictionary<decimal, (decimal Bid, decimal Ask)>();
            for (int i = 0; i < n; i++) rows[r.ReadDecimal()] = (r.ReadDecimal(), r.ReadDecimal());
            var d = new Done(key, rows, rowSize, poc, vah, val, max, total);
            DoneCache[key] = d;
            return d;
        }
        catch
        {
            return null;
        }
    }

    private void ToDisk(Done d)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(d.RowSize);
            w.Write(d.Poc);
            w.Write(d.Vah);
            w.Write(d.Val);
            w.Write(d.MaxVolume);
            w.Write(d.Total);
            w.Write(d.Rows.Count);
            foreach (var (price, (bid, ask)) in d.Rows)
            {
                w.Write(price);
                w.Write(bid);
                w.Write(ask);
            }
        }

        ResultCache.Put(DiskBucket, d.Fingerprint, ms.ToArray());
    }

    private decimal UnitTick => Tick > 0 ? Tick : 0.00000001m;

    private void AddTo(Dictionary<long, (decimal Bid, decimal Ask)> dict, int bar, ref long minTick, ref long maxTick)
    {
        long minT = minTick, maxT = maxTick;
        VisitTickLevels(bar, (k, bid, ask, between) =>
        {
            if (bid + ask + between <= 0) return;
            if (k < minT) minT = k;
            if (k > maxT) maxT = k;
            dict.TryGetValue(k, out var v);
            decimal half = between / 2m;
            dict[k] = (v.Bid + bid + half, v.Ask + ask + (between - half));
        });
        minTick = minT;
        maxTick = maxT;
    }

    private decimal Tick => InstrumentInfo is { InstrumentTickSize: > 0 } ii ? ii.InstrumentTickSize
        : InstrumentInfo is { TickSize: > 0 } i ? i.TickSize : 0;

    /// <summary>El alto de cada fila del perfil en precio (múltiplo del tick).</summary>
    private decimal RowSizeFor(long minTick, long maxTick)
    {
        decimal tick = Tick;
        if (tick <= 0 || minTick > maxTick) return tick;
        if (_rowSizing == RowSizing.Ticks) return tick * _ticksPerRow;
        long spanTicks = maxTick - minTick + 1;
        long ticks = (long)Math.Ceiling((double)spanTicks / _rowCount);
        return tick * Math.Max(1, ticks);
    }

    private readonly Dictionary<long, (decimal Bid, decimal Ask)> _rowScratch = new(256);

    private void Finish(Profile p, int liveBar)
    {
        decimal unit = UnitTick;
        long minT = p.MinTick, maxT = p.MaxTick;
        List<(long TickIdx, decimal Bid, decimal Ask)>? liveLevels = null;
        if (liveBar >= 0)
        {
            liveLevels = new List<(long, decimal, decimal)>(32);
            VisitTickLevels(liveBar, (k, bid, ask, between) =>
            {
                if (bid + ask + between <= 0) return;
                if (k < minT) minT = k;
                if (k > maxT) maxT = k;
                decimal half = between / 2m;
                liveLevels.Add((k, bid + half, ask + (between - half)));
            });
        }

        p.RowSize = RowSizeFor(minT, maxT);
        long rowTicks = p.RowSize > 0 && unit > 0 ? Math.Max(1L, (long)Math.Round(p.RowSize / unit)) : 1L;
        _rowScratch.Clear();

        static long FloorRow(long tickIdx, long step)
        {
            long q = tickIdx / step;
            return (tickIdx ^ step) < 0 && q * step != tickIdx ? q - 1 : q;
        }

        foreach (var (k, v) in p.Committed)
        {
            long rk = rowTicks > 1 ? FloorRow(k, rowTicks) * rowTicks : k;
            _rowScratch.TryGetValue(rk, out var r);
            _rowScratch[rk] = (r.Bid + v.Bid, r.Ask + v.Ask);
        }

        if (liveLevels != null)
        {
            foreach (var (k, b, a) in liveLevels)
            {
                long rk = rowTicks > 1 ? FloorRow(k, rowTicks) * rowTicks : k;
                _rowScratch.TryGetValue(rk, out var r);
                _rowScratch[rk] = (r.Bid + b, r.Ask + a);
            }
        }

        p.MaxVolume = 0;
        p.Total = 0;
        int n = _rowScratch.Count;
        if (n == 0)
        {
            p.Rows = new SortedDictionary<decimal, (decimal Bid, decimal Ask)>();
            return;
        }

        // Ordenar ticks enteros en arreglo plano contiguo (cero árbol RB durante agregación)
        var tickKeys = new long[n];
        int ki = 0;
        foreach (var k in _rowScratch.Keys) tickKeys[ki++] = k;
        Array.Sort(tickKeys, 0, n);

        var rows = new SortedDictionary<decimal, (decimal Bid, decimal Ask)>();
        var prices = new decimal[n];
        var vols = new decimal[n];
        int pocIdx = 0;
        for (int idx = 0; idx < n; idx++)
        {
            long tk = tickKeys[idx];
            var v = _rowScratch[tk];
            decimal price = tk * unit;
            rows[price] = v;
            decimal vol = v.Bid + v.Ask;
            prices[idx] = price;
            vols[idx] = vol;
            p.Total += vol;
            if (vol > p.MaxVolume)
            {
                p.MaxVolume = vol;
                p.Poc = price;
                pocIdx = idx;
            }
        }

        p.Rows = rows;

        int up = pocIdx, dn = pocIdx;
        decimal acc = vols[pocIdx];
        decimal target = p.Total * _valueArea / 100m;
        while (acc < target && (up < n - 1 || dn > 0))
        {
            decimal vu = up < n - 1 ? vols[up + 1] : -1;
            decimal vd = dn > 0 ? vols[dn - 1] : -1;
            if (vu >= vd) acc += vols[++up];
            else acc += vols[--dn];
        }

        p.Vah = prices[up];
        p.Val = prices[dn];
    }

    /// <summary>Lo que dibuja, para las alertas: el POC (hasta que lo tocan, si se extiende), VAH y VAL de las últimas sesiones.</summary>
    public override IEnumerable<IndicatorLevel> GetAlertLevels()
    {
        for (int i = Math.Max(0, _profiles.Count - 30); i < _profiles.Count; i++)
        {
            var p = _profiles[i];
            if (p.MaxVolume <= 0 || p.StartBar < 0 || p.StartBar >= CurrentBar) continue;
            decimal top = p.RowSize > 0 && Tick > 0 ? p.RowSize - Tick : 0;
            var t = GetCandle(p.StartBar).Time;
            string id = "svp@" + t.Ticks, when = p.Final ? t.ToString("dd/MM") : TradingHub.Rendering.UiText.Tr("en formación");
            int to = p.EndBar;
            if (ExtendPoc && p.Final)
            {
                to = int.MaxValue;
                for (int b = p.EndBar + 1; b < CurrentBar; b++)
                {
                    var c = GetCandle(b);
                    if (c.Low <= p.Poc + top && c.High >= p.Poc)
                    {
                        to = b;
                        break;
                    }
                }
            }

            yield return new IndicatorLevel(id + ".poc", "POC " + when, p.Poc + top / 2, p.StartBar, to);
            if (!ShowValueAreaLines) continue;
            yield return new IndicatorLevel(id + ".vah", "VAH " + when, p.Vah + top, p.StartBar, p.EndBar);
            yield return new IndicatorLevel(id + ".val", "VAL " + when, p.Val, p.StartBar, p.EndBar);
        }
    }

    protected override void OnRender(RenderContext context, DrawingLayouts layout)
    {
        if (ChartInfo == null || _profiles.Count == 0) return;
        int first = FirstVisibleBarNumber, last = LastVisibleBarNumber;
        var container = ChartInfo.PriceChartContainer;
        int rowH = Math.Max(1, (int)Math.Round(container.PriceRowHeight));
        var font = new RenderFont("Arial", 7);

        foreach (var p in _profiles)
        {
            if (p.EndBar < first || p.StartBar > last || p.MaxVolume <= 0) continue;
            int x0 = ChartInfo.GetXByBar(p.StartBar, true);
            int x1 = ChartInfo.GetXByBar(p.EndBar, true) + container.BarsWidth;
            int maxW = Math.Max(10, (x1 - x0) * WidthPercent / 100);

            // lo de arriba de cada fila es su último tick
            decimal top = p.RowSize > 0 && Tick > 0 ? p.RowSize - Tick : 0;
            foreach (var (price, v) in p.Rows)
            {
                decimal vol = v.Bid + v.Ask;
                int y = ChartInfo.GetYByPrice(price + top, true);
                int h = Math.Max(1, ChartInfo.GetYByPrice(price, true) + rowH - y - 1);
                bool inVa = price <= p.Vah && price >= p.Val;
                switch (Kind)
                {
                    case ProfileKind.Delta:
                    {
                        decimal d = v.Ask - v.Bid;
                        int w = (int)(maxW * Math.Abs(d) / p.MaxVolume);
                        context.FillRectangle(d >= 0 ? Color.FromArgb(120, 73, 209, 73) : Color.FromArgb(120, 232, 69, 72), new Rectangle(x0, y, Math.Max(1, w), h));
                        break;
                    }
                    case ProfileKind.BidAsk:
                    {
                        int wb = (int)(maxW * v.Bid / p.MaxVolume), wa = (int)(maxW * v.Ask / p.MaxVolume);
                        context.FillRectangle(Color.FromArgb(120, 232, 69, 72), new Rectangle(x0, y, Math.Max(1, wb), h));
                        context.FillRectangle(Color.FromArgb(120, 73, 209, 73), new Rectangle(x0 + wb, y, Math.Max(1, wa), h));
                        break;
                    }
                    default:
                    {
                        int w = (int)(maxW * vol / p.MaxVolume);
                        context.FillRectangle(price == p.Poc ? PocColor : inVa ? ValueAreaColor : ProfileColor, new Rectangle(x0, y, Math.Max(1, w), h));
                        break;
                    }
                }
            }

            // POC (se extiende hasta que el precio lo toca en sesiones posteriores)
            int yPoc = ChartInfo.GetYByPrice(p.Poc + top / 2, false);
            int xEnd = x1;
            if (ExtendPoc)
            {
                xEnd = ChartInfo.GetXByBar(Math.Min(CurrentBar - 1, last), false);
                for (int b = p.EndBar + 1; b < CurrentBar; b++)
                {
                    var c = GetCandle(b);
                    if (c.Low <= p.Poc + top && c.High >= p.Poc)
                    {
                        xEnd = ChartInfo.GetXByBar(b, false);
                        break;
                    }
                }
            }

            context.DrawLine(new RenderPen(PocColor, Math.Clamp(PocWidth, 1, 10), Rendering.Settings.PenSettings.ToDash(PocStyle)), x0, yPoc, Math.Max(x1, xEnd), yPoc);
            if (ShowValueAreaLines)
            {
                var pen = new RenderPen(ValueAreaLineColor, Math.Clamp(ValueAreaLineWidth, 1, 10), Rendering.Settings.PenSettings.ToDash(ValueAreaLineStyle));
                int yVah = ChartInfo.GetYByPrice(p.Vah + top, true);
                int yVal = ChartInfo.GetYByPrice(p.Val, true) + rowH;
                context.DrawLine(pen, x0, yVah, x1, yVah);
                context.DrawLine(pen, x0, yVal, x1, yVal);
            }
        }
    }
}
