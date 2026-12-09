using System.Threading.Channels;
using TradingHub.Market;

namespace TradingHub.Data;

/// <summary>
/// Una foto del libro de órdenes: los mejores niveles de cada lado, guardados como desplazamiento (en ticks) desde el
/// mejor precio y tamaño. Compacta: miles por hora caben en memoria y en disco.
/// </summary>
public sealed class DepthSample
{
    public DepthSample(DateTime time, long bestBid, long bestAsk, int[] bidOffsets, float[] bidSizes, int[] askOffsets, float[] askSizes, int bucket = 1)
    {
        Time = time;
        BestBid = bestBid;
        BestAsk = bestAsk;
        BidOffsets = bidOffsets;
        BidSizes = bidSizes;
        AskOffsets = askOffsets;
        AskSizes = askSizes;
        Bucket = Math.Max(1, bucket);
    }

    public DateTime Time { get; }
    public long BestBid { get; }
    public long BestAsk { get; }

    /// <summary>
    /// Ticks que abarca cada nivel guardado: 1 = al tick; más cuando el libro era muy profundo y se resumió (cada nivel
    /// suma los órdenes de <see cref="Bucket"/> ticks: el bid hacia abajo desde su precio, el ask hacia arriba).
    /// </summary>
    public int Bucket { get; }

    /// <summary>Niveles del bid: precio = BestBid − desplazamiento.</summary>
    public int[] BidOffsets { get; }
    public float[] BidSizes { get; }

    /// <summary>Niveles del ask: precio = BestAsk + desplazamiento.</summary>
    public int[] AskOffsets { get; }
    public float[] AskSizes { get; }

    public long BidPrice(int i) => BestBid - BidOffsets[i];
    public long AskPrice(int i) => BestAsk + AskOffsets[i];

    /// <summary>Bytes aproximados que ocupa esta muestra en memoria RAM (incluyendo encabezados de arreglos).</summary>
    public long EstimatedBytes => 128L + (BidOffsets.Length + AskOffsets.Length) * 8L;

    /// <summary>Liquidez total de cada lado hasta <paramref name="withinTicks"/> ticks del mejor precio.</summary>
    public (double Bid, double Ask) Within(int withinTicks)
    {
        double b = 0, a = 0;
        for (int i = 0; i < BidOffsets.Length; i++)
            if (BidOffsets[i] <= withinTicks) b += BidSizes[i];
        for (int i = 0; i < AskOffsets.Length; i++)
            if (AskOffsets[i] <= withinTicks) a += AskSizes[i];
        return (b, a);
    }
}

/// <summary>
/// Historia del libro de órdenes de un instrumento: arquitectura de dos niveles (alta resolución reciente +
/// compactación en bloques de resumen para historia más antigua) y presupuesto máximo de memoria (MaxMemoryBytes).
/// </summary>
public sealed class LiquidityHistory : IDisposable
{
    /// <summary>Carpeta raíz ({raíz}/Liquidez/{feed}/{símbolo}/{día}.liq); null = no se guarda en disco.</summary>
    public static string? Root { get; set; }

    public static bool Enabled { get; set; } = true;

    /// <summary>RAM total detectada en la máquina en GiB (para escalar automáticamente en equipos de 64 GB+).</summary>
    public static double DetectedRamGiB { get; } = DetectSystemRamGiB();

    private static double DetectSystemRamGiB()
    {
        try
        {
            long bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? bytes / (double)(1L << 30) : 16.0;
        }
        catch
        {
            return 16.0;
        }
    }

    /// <summary>Niveles guardados por lado; en equipos de 64 GB+ sube a 250 niveles por lado (500 en total).</summary>
    public static int LevelsPerSide { get; set; } = DetectedRamGiB >= 48 ? 250 : DetectedRamGiB >= 24 ? 150 : 100;
    public static int SampleSeconds { get; set; } = DetectedRamGiB >= 48 ? 2 : 3;

    /// <summary>Horas que se mantienen en memoria (72 h = 3 días en equipos de 64 GB+).</summary>
    public static int KeepHours { get; set; } = DetectedRamGiB >= 48 ? 72 : DetectedRamGiB >= 24 ? 24 : 12;

    /// <summary>
    /// Minutos recientes que se conservan a resolución completa (SampleSeconds); en equipos de 64 GB+ se conservan
    /// 1440 minutos (24 horas completas) en alta resolución antes de compactar en bloques de <see cref="OverviewBucketSeconds"/> s.
    /// </summary>
    public static int HighResMinutes { get; set; } = DetectedRamGiB >= 48 ? 1440 : DetectedRamGiB >= 24 ? 360 : 180;

    /// <summary>Intervalo en segundos de cada bloque compactado de vista general (overview).</summary>
    public static int OverviewBucketSeconds { get; set; } = DetectedRamGiB >= 48 ? 15 : 30;

    /// <summary>Presupuesto máximo de memoria RAM por instrumento para fotos del libro (1 GiB por instrumento en equipos de 64 GB+).</summary>
    public static long MaxMemoryBytes { get; set; } = DetectedRamGiB >= 48
        ? 1024L * 1024 * 1024
        : DetectedRamGiB >= 24
            ? 256L * 1024 * 1024
            : 64L * 1024 * 1024;

    /// <summary>Presupuesto global combinado entre todos los instrumentos abiertos (evita N gráficos × 1 GiB).</summary>
    public static long GlobalMaxMemoryBytes { get; set; } = DetectedRamGiB >= 48
        ? 4L * 1024 * 1024 * 1024
        : DetectedRamGiB >= 24
            ? 1024L * 1024 * 1024
            : 256L * 1024 * 1024;

    private readonly List<DepthSample> _samples = new();
    private readonly object _lock = new();
    private readonly object _ioGate = new();
    private readonly object _streamLock = new();
    private readonly Instrument _instrument;
    private DateTime _lastSample = DateTime.MinValue;
    private DateTime _lastCompaction = DateTime.MinValue;
    private DateTime _fileDay = DateTime.MinValue;
    private FileStream? _file;
    private BinaryWriter? _writer;
    private Channel<(string Root, DepthSample Sample)>? _writeChannel;
    private Task? _writeTask;
    private CancellationTokenSource? _writeCts;
    private bool _closed;
    private long _generation;

    public LiquidityHistory(Instrument instrument) => _instrument = instrument;

    /// <summary>Cambia cada vez que entra o se carga algo (para que el gráfico vuelva a dibujar).</summary>
    public long Generation => Volatile.Read(ref _generation);

    public int Count
    {
        get
        {
            lock (_lock) return _samples.Count;
        }
    }

    /// <summary>Memoria estimada actual en bytes ocupada por las muestras del libro.</summary>
    public long EstimatedMemoryBytes
    {
        get
        {
            lock (_lock)
            {
                long total = 0;
                for (int i = 0; i < _samples.Count; i++) total += _samples[i].EstimatedBytes;
                return total;
            }
        }
    }

    /// <summary>Copia de las fotos entre dos instantes (ordenadas).</summary>
    public List<DepthSample> Between(DateTime fromUtc, DateTime toUtc)
    {
        lock (_lock)
        {
            int i = IndexAtOrAfter(fromUtc);
            var res = new List<DepthSample>();
            for (; i < _samples.Count && _samples[i].Time < toUtc; i++) res.Add(_samples[i]);
            return res;
        }
    }

    /// <summary>La última foto (o null).</summary>
    public DepthSample? Latest
    {
        get
        {
            lock (_lock) return _samples.Count > 0 ? _samples[^1] : null;
        }
    }

    /// <summary>La última foto anterior a un instante (o null).</summary>
    public DepthSample? Before(DateTime utc)
    {
        lock (_lock)
        {
            int i = IndexAtOrAfter(utc) - 1;
            return i >= 0 ? _samples[i] : null;
        }
    }

    private int IndexAtOrAfter(DateTime t)
    {
        int lo = 0, hi = _samples.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_samples[mid].Time < t) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }

    public static string DayPath(string root, string feedId, string symbol, DateOnly day)
    {
        static string Clean(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(root, "Liquidez", Clean(feedId), Clean(symbol), day.ToString("yyyy-MM-dd") + ".liq");
    }

    /// <summary>Toma una foto si pasó el intervalo (se llama con cada actualización del libro).</summary>
    public void Sample(DepthSnapshot snap, bool persist)
    {
        if (!Enabled || snap.Bids.Length == 0 || snap.Asks.Length == 0) return;
        var now = snap.Time == DateTime.MinValue ? DateTime.UtcNow : snap.Time;
        if (now - _lastSample < TimeSpan.FromSeconds(Math.Max(1, SampleSeconds))) return;
        _lastSample = now;
        var s = Make(snap, now, LevelsPerSide);
        lock (_lock)
        {
            if (_samples.Count > 0 && s.Time <= _samples[^1].Time) return;
            _samples.Add(s);
            Trim();
        }

        Interlocked.Increment(ref _generation);
        if (persist && Root is { } root) EnqueueWrite(root, s);
    }

    /// <summary>Recorta muestras antiguas para ajustar el instrumento a un presupuesto temporal (gobernanza global).</summary>
    public void TrimToBudget(long maxBytes)
    {
        if (maxBytes <= 0) return;
        bool changed = false;
        lock (_lock)
        {
            if (_samples.Count <= 1) return;
            long totalBytes = 0;
            int keepFrom = _samples.Count;
            for (int i = _samples.Count - 1; i >= 0; i--)
            {
                long b = _samples[i].EstimatedBytes;
                if (totalBytes + b > maxBytes && keepFrom < _samples.Count) break;
                totalBytes += b;
                keepFrom = i;
            }

            if (keepFrom > 0)
            {
                _samples.RemoveRange(0, keepFrom);
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _generation);
    }

    /// <summary>
    /// Compacta un grupo de muestras contiguas en una sola muestra de resumen (overview) conservando el pico de liquidez
    /// en cada nivel de precio relativo al último BestBid / BestAsk del grupo.
    /// </summary>
    public static DepthSample CoalesceOverview(IReadOnlyList<DepthSample> group)
    {
        if (group.Count == 1) return group[0];
        var last = group[^1];
        int bucket = 1;
        for (int i = 0; i < group.Count; i++)
            if (group[i].Bucket > bucket) bucket = group[i].Bucket;

        int levels = Math.Max(1, LevelsPerSide);
        Span<float> bidBins = levels <= 512 ? stackalloc float[levels] : new float[levels];
        Span<float> askBins = levels <= 512 ? stackalloc float[levels] : new float[levels];
        bidBins.Clear();
        askBins.Clear();

        long refBid = last.BestBid;
        long refAsk = last.BestAsk;

        for (int sIdx = 0; sIdx < group.Count; sIdx++)
        {
            var s = group[sIdx];
            for (int i = 0; i < s.BidOffsets.Length; i++)
            {
                long px = s.BidPrice(i);
                int k = (int)((refBid - px) / bucket);
                if ((uint)k < (uint)levels && s.BidSizes[i] > bidBins[k])
                    bidBins[k] = s.BidSizes[i];
            }

            for (int i = 0; i < s.AskOffsets.Length; i++)
            {
                long px = s.AskPrice(i);
                int k = (int)((px - refAsk) / bucket);
                if ((uint)k < (uint)levels && s.AskSizes[i] > askBins[k])
                    askBins[k] = s.AskSizes[i];
            }
        }

        int nb = 0, na = 0;
        for (int k = 0; k < levels; k++)
        {
            if (bidBins[k] > 0) nb++;
            if (askBins[k] > 0) na++;
        }

        var bo = new int[nb];
        var bs = new float[nb];
        int jb = 0;
        for (int k = 0; k < levels; k++)
        {
            if (bidBins[k] <= 0) continue;
            bo[jb] = k * bucket;
            bs[jb++] = bidBins[k];
        }

        var ao = new int[na];
        var asz = new float[na];
        int ja = 0;
        for (int k = 0; k < levels; k++)
        {
            if (askBins[k] <= 0) continue;
            ao[ja] = k * bucket;
            asz[ja++] = askBins[k];
        }

        return new DepthSample(last.Time, refBid, refAsk, bo, bs, ao, asz, bucket);
    }

    private void Trim()
    {
        if (_samples.Count == 0) return;
        var newest = _samples[^1].Time;
        var limit = newest.AddHours(-Math.Max(1, KeepHours));
        int n = 0;
        while (n < _samples.Count && _samples[n].Time < limit) n++;
        if (n > 0) _samples.RemoveRange(0, n);

        // Compactación de dos niveles (Overview): las muestras anteriores a HighResMinutes se agrupan por OverviewBucketSeconds
        int bucketSec = Math.Max(1, OverviewBucketSeconds);
        if (HighResMinutes > 0 && bucketSec > SampleSeconds && (newest - _lastCompaction).TotalSeconds >= bucketSec)
        {
            var highResCutoff = newest.AddMinutes(-HighResMinutes);
            int cutoffIdx = IndexAtOrAfter(highResCutoff);
            if (cutoffIdx > 32)
            {
                long bucketTicks = TimeSpan.FromSeconds(bucketSec).Ticks;
                var compacted = new List<DepthSample>(_samples.Count);
                var group = new List<DepthSample>(16);
                long curBucket = -1;
                for (int i = 0; i < cutoffIdx; i++)
                {
                    var s = _samples[i];
                    long b = s.Time.Ticks / bucketTicks;
                    if (group.Count > 0 && b != curBucket)
                    {
                        compacted.Add(CoalesceOverview(group));
                        group.Clear();
                    }

                    curBucket = b;
                    group.Add(s);
                }

                if (group.Count > 0) compacted.Add(CoalesceOverview(group));
                if (compacted.Count < cutoffIdx)
                {
                    for (int i = cutoffIdx; i < _samples.Count; i++) compacted.Add(_samples[i]);
                    _samples.Clear();
                    _samples.AddRange(compacted);
                }
            }

            _lastCompaction = newest;
        }

        // Control de presupuesto de memoria (MaxMemoryBytes)
        long maxBytes = MaxMemoryBytes;
        if (maxBytes > 0 && _samples.Count > 1)
        {
            long totalBytes = 0;
            int keepFrom = _samples.Count;
            for (int i = _samples.Count - 1; i >= 0; i--)
            {
                long b = _samples[i].EstimatedBytes;
                if (totalBytes + b > maxBytes && keepFrom < _samples.Count) break;
                totalBytes += b;
                keepFrom = i;
            }

            if (keepFrom > 0) _samples.RemoveRange(0, keepFrom);
        }
    }

    public static DepthSample Make(DepthSnapshot snap, DateTime time, int levels)
    {
        levels = Math.Max(1, levels);
        long bestBid = snap.Bids[0].PriceTicks, bestAsk = snap.Asks[0].PriceTicks;
        // cuántos ticks abarca el libro: si no entra en «levels» niveles al tick, cada nivel resume un tramo
        long spanBid = bestBid - snap.Bids[^1].PriceTicks, spanAsk = snap.Asks[^1].PriceTicks - bestAsk;
        long span = Math.Max(spanBid, spanAsk) + 1;
        int bucket = (int)Math.Max(1, (span + levels - 1) / levels);
        if (bucket == 1 && snap.Bids.Length <= levels && snap.Asks.Length <= levels)
        {
            var bo1 = new int[snap.Bids.Length];
            var bs1 = new float[snap.Bids.Length];
            for (int i = 0; i < bo1.Length; i++)
            {
                bo1[i] = (int)Math.Clamp(bestBid - snap.Bids[i].PriceTicks, 0, int.MaxValue);
                bs1[i] = (float)snap.Bids[i].Size;
            }

            var ao1 = new int[snap.Asks.Length];
            var as1 = new float[snap.Asks.Length];
            for (int i = 0; i < ao1.Length; i++)
            {
                ao1[i] = (int)Math.Clamp(snap.Asks[i].PriceTicks - bestAsk, 0, int.MaxValue);
                as1[i] = (float)snap.Asks[i].Size;
            }

            return new DepthSample(time, bestBid, bestAsk, bo1, bs1, ao1, as1, 1);
        }

        // Acumulación O(1) en arreglo contiguo (stackalloc) sin SortedDictionary ni nodos en el heap
        Span<float> bids = levels <= 512 ? stackalloc float[levels] : new float[levels];
        Span<float> asks = levels <= 512 ? stackalloc float[levels] : new float[levels];
        bids.Clear();
        asks.Clear();

        foreach (var l in snap.Bids)
        {
            int k = (int)Math.Clamp((bestBid - l.PriceTicks) / bucket, 0, int.MaxValue);
            if (k >= levels) break;
            bids[k] += (float)l.Size;
        }

        foreach (var l in snap.Asks)
        {
            int k = (int)Math.Clamp((l.PriceTicks - bestAsk) / bucket, 0, int.MaxValue);
            if (k >= levels) break;
            asks[k] += (float)l.Size;
        }

        int nbCount = 0, naCount = 0;
        for (int k = 0; k < levels; k++)
        {
            if (bids[k] > 0) nbCount++;
            if (asks[k] > 0) naCount++;
        }

        var bo = new int[nbCount];
        var bs = new float[nbCount];
        int j = 0;
        for (int k = 0; k < levels; k++)
        {
            if (bids[k] <= 0) continue;
            bo[j] = k * bucket;
            bs[j++] = bids[k];
        }

        var ao = new int[naCount];
        var asz = new float[naCount];
        j = 0;
        for (int k = 0; k < levels; k++)
        {
            if (asks[k] <= 0) continue;
            ao[j] = k * bucket;
            asz[j++] = asks[k];
        }

        return new DepthSample(time, bestBid, bestAsk, bo, bs, ao, asz, bucket);
    }

    // ===================================================================== disco (asíncrono fuera del hilo de UI)

    private void EnqueueWrite(string root, DepthSample s)
    {
        Channel<(string Root, DepthSample Sample)> ch;
        lock (_ioGate)
        {
            if (_closed) return;
            if (_writeChannel == null)
            {
                _writeChannel = Channel.CreateBounded<(string, DepthSample)>(new BoundedChannelOptions(4096)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest,
                });
                _writeCts = new CancellationTokenSource();
                var reader = _writeChannel.Reader;
                var ct = _writeCts.Token;
                _writeTask = Task.Run(() => WriteLoopAsync(reader, ct));
            }

            ch = _writeChannel;
        }

        ch.Writer.TryWrite((root, s));
    }

    private async Task WriteLoopAsync(ChannelReader<(string Root, DepthSample Sample)> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                int batch = 0;
                while (!ct.IsCancellationRequested && reader.TryRead(out var item))
                {
                    WriteSync(item.Root, item.Sample);
                    if (++batch >= 32)
                    {
                        FlushSync();
                        batch = 0;
                    }
                }

                if (batch > 0) FlushSync();
            }
        }
        catch
        {
            // cierre
        }
        finally
        {
            CloseStreams();
        }
    }

    private void WriteSync(string root, DepthSample s)
    {
        lock (_streamLock)
        {
            if (_closed && _writeCts?.IsCancellationRequested == true) return;
            try
            {
                var day = s.Time.Date;
                if (_writer == null || day != _fileDay)
                {
                    CloseStreamsLocked();
                    var path = DayPath(root, _instrument.FeedId, _instrument.Symbol, DateOnly.FromDateTime(day));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 15);
                    _writer = new BinaryWriter(_file);
                    _fileDay = day;
                }

                WriteOne(_writer!, s);
            }
            catch
            {
                CloseStreamsLocked();
            }
        }
    }

    private void FlushSync()
    {
        lock (_streamLock)
        {
            try { _writer?.Flush(); }
            catch { CloseStreamsLocked(); }
        }
    }

    private void CloseStreams()
    {
        lock (_streamLock) CloseStreamsLocked();
    }

    private void CloseStreamsLocked()
    {
        var w = _writer;
        var f = _file;
        _writer = null;
        _file = null;
        try { w?.Flush(); } catch { }
        try { w?.Dispose(); } catch { }
        try { f?.Dispose(); } catch { }
    }

    public static void WriteOne(BinaryWriter w, DepthSample s)
    {
        w.Write(s.Time.Ticks);
        w.Write(s.BestBid);
        w.Write(s.BestAsk);
        w.Write((ushort)s.BidOffsets.Length);
        w.Write((ushort)s.AskOffsets.Length);
        w.Write(s.Bucket);
        for (int i = 0; i < s.BidOffsets.Length; i++)
        {
            w.Write(s.BidOffsets[i]);
            w.Write(s.BidSizes[i]);
        }

        for (int i = 0; i < s.AskOffsets.Length; i++)
        {
            w.Write(s.AskOffsets[i]);
            w.Write(s.AskSizes[i]);
        }
    }

    /// <summary>Lee un archivo de día (lo que se pueda: una cola rota se ignora).</summary>
    public static List<DepthSample> ReadFile(string path)
    {
        var list = new List<DepthSample>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new BinaryReader(fs);
            while (fs.Position + 32 <= fs.Length)
            {
                long ticks = r.ReadInt64();
                long bb = r.ReadInt64(), ba = r.ReadInt64();
                int nb = r.ReadUInt16(), na = r.ReadUInt16();
                int bucket = r.ReadInt32();
                if (bucket < 1 || bucket > 1_000_000 || fs.Position + (nb + na) * 8L > fs.Length) break;
                var bo = new int[nb];
                var bs = new float[nb];
                for (int i = 0; i < nb; i++)
                {
                    bo[i] = r.ReadInt32();
                    bs[i] = r.ReadSingle();
                }

                var ao = new int[na];
                var asz = new float[na];
                for (int i = 0; i < na; i++)
                {
                    ao[i] = r.ReadInt32();
                    asz[i] = r.ReadSingle();
                }

                list.Add(new DepthSample(new DateTime(ticks, DateTimeKind.Utc), bb, ba, bo, bs, ao, asz, bucket));
            }
        }
        catch (Exception)
        {
            // archivo dañado: lo leído sirve igual
        }

        return list;
    }

    /// <summary>Carga de disco lo guardado de las últimas <see cref="KeepHours"/> horas (al abrir el instrumento).</summary>
    public void Load()
    {
        if (Root == null) return;
        var since = DateTime.UtcNow.AddHours(-Math.Max(1, KeepHours));
        var loaded = new List<DepthSample>();
        for (var day = DateOnly.FromDateTime(since); day <= DateOnly.FromDateTime(DateTime.UtcNow); day = day.AddDays(1))
        {
            var path = DayPath(Root, _instrument.FeedId, _instrument.Symbol, day);
            if (!File.Exists(path)) continue;
            foreach (var s in ReadFile(path))
                if (s.Time >= since) loaded.Add(s);
        }

        if (loaded.Count == 0) return;
        lock (_lock)
        {
            // lo de disco va antes de lo que ya entró en vivo
            var live = _samples.Where(s => loaded.Count == 0 || s.Time > loaded[^1].Time).ToList();
            _samples.Clear();
            _samples.AddRange(loaded);
            _samples.AddRange(live);
            Trim();
        }

        Interlocked.Increment(ref _generation);
    }

    /// <summary>Días con fotos guardadas (para Datos).</summary>
    public static List<DateOnly> AvailableDays(string root, string feedId, string symbol)
    {
        var dir = Path.GetDirectoryName(DayPath(root, feedId, symbol, DateOnly.MinValue))!;
        if (!Directory.Exists(dir)) return new List<DateOnly>();
        return Directory.EnumerateFiles(dir, "*.liq").Select(f => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", out var d) ? d : (DateOnly?)null)
            .Where(d => d != null).Select(d => d!.Value).OrderBy(d => d).ToList();
    }

    public void Close()
    {
        Task? waitTask = null;
        CancellationTokenSource? cts = null;
        lock (_ioGate)
        {
            _closed = true;
            if (_writeChannel != null)
            {
                _writeChannel.Writer.TryComplete();
                waitTask = _writeTask;
                cts = _writeCts;
                _writeChannel = null;
                _writeTask = null;
                _writeCts = null;
            }
        }

        if (waitTask != null)
        {
            try
            {
                if (!waitTask.Wait(3000))
                {
                    try { cts?.Cancel(); } catch { }
                    try { waitTask.Wait(500); } catch { }
                }
            }
            catch { }
        }

        CloseStreams();
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose() => Close();
}
