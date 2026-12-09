using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using TradingHub.Common;

namespace TradingHub.Indicators;

/// <summary>
/// Resultados ya calculados de los indicadores (perfiles de sesiones cerradas, por ejemplo), guardados en disco para que
/// al volver a abrir KVP no se vuelvan a calcular.
///
/// Arquitectura: caché LRU acotada en RAM (MaxMemoryBytes) + escritor en disco asíncrono en segundo plano (nunca bloquea
/// el hilo de UI con reescrituras de 256 MiB) + compactación atómica ordenada por uso más reciente (LRU real).
/// </summary>
public static class ResultCache
{
    /// <summary>Carpeta de la caché (la fija la app al arrancar; null = solo en memoria).</summary>
    public static string? Root { get; set; }

    /// <summary>Presupuesto máximo total en RAM entre todos los cajones (por defecto 128 MiB).</summary>
    public static long MaxMemoryBytes { get; set; } = 128L << 20;

    private const int MaxFileBytes = 512 << 20;

    private sealed class Entry
    {
        public byte[] Data;
        public long LastUsed;

        public Entry(byte[] data, long seq)
        {
            Data = data;
            LastUsed = seq;
        }
    }

    private sealed class BucketState
    {
        public readonly ConcurrentDictionary<string, Entry> Map = new(StringComparer.Ordinal);
        public long LastTouched;
        public long ApproxBytes;
    }

    private readonly record struct WriteJob(string RootDir, string Bucket, string Key, byte[] Data, BucketState State);

    private static readonly ConcurrentDictionary<string, BucketState> Loaded = new(StringComparer.Ordinal);
    private static readonly object WriteLock = new();
    private static long _seq;
    private static readonly Channel<WriteJob> WriteQueue = Channel.CreateBounded<WriteJob>(
        new BoundedChannelOptions(8192)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        },
        static _ => Interlocked.Decrement(ref _pendingWrites));

    private static int _workerStarted;
    private static int _pendingWrites;

    private static void EnsureWorker()
    {
        if (Interlocked.CompareExchange(ref _workerStarted, 1, 0) == 0)
            _ = Task.Run(WriteWorkerAsync);
    }

    private static async Task WriteWorkerAsync()
    {
        var reader = WriteQueue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var job))
            {
                try
                {
                    PersistJob(job);
                }
                catch
                {
                    // sin disco: queda en memoria
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingWrites);
                }
            }
        }
    }

    private static void PersistJob(WriteJob job)
    {
        lock (WriteLock)
        {
            Directory.CreateDirectory(job.RootDir);
            var path = FileFor(job.RootDir, job.Bucket);
            if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes)
                Rewrite(path, job.State);
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 15);
            using var w = new BinaryWriter(fs);
            Write(w, job.Key, job.Data);
        }
    }

    private static string FileFor(string rootDir, string bucket)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bucket)))[..24].ToLowerInvariant();
        return Path.Combine(rootDir, hash + ".cache");
    }

    private static BucketState Bucket(string bucket)
    {
        long now = Interlocked.Increment(ref _seq);
        if (!Loaded.TryGetValue(bucket, out var state))
        {
            var created = LoadBucket(bucket);
            state = Loaded.GetOrAdd(bucket, created);
            if (ReferenceEquals(state, created))
                EnforceRamBudget(keepBucket: bucket);
        }

        Volatile.Write(ref state.LastTouched, now);
        return state;
    }

    private static BucketState LoadBucket(string bucket)
    {
        var state = new BucketState { LastTouched = Interlocked.Increment(ref _seq) };
        var root = Root;
        if (root == null) return state;
        try
        {
            var path = FileFor(root, bucket);
            lock (WriteLock)
            {
                if (!File.Exists(path)) return state;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                using var r = new BinaryReader(fs);
                long bytes = 0;
                while (fs.Position < fs.Length)
                {
                    int kl = r.ReadInt32();
                    if (kl <= 0 || kl > 1 << 16 || fs.Position + kl > fs.Length) break;
                    var key = Encoding.UTF8.GetString(r.ReadBytes(kl));
                    int dl = r.ReadInt32();
                    if (dl < 0 || fs.Position + dl > fs.Length) break;
                    var data = r.ReadBytes(dl);
                    long seq = Interlocked.Increment(ref _seq);
                    if (state.Map.TryGetValue(key, out var prev))
                    {
                        bytes -= prev.Data.Length;
                        prev.Data = data;
                        prev.LastUsed = seq;
                    }
                    else
                    {
                        state.Map[key] = new Entry(data, seq);
                        bytes += kl + 64;
                    }

                    bytes += dl;
                }

                Volatile.Write(ref state.ApproxBytes, bytes);
            }
        }
        catch
        {
            // caché dañada: se recalcula
        }

        return state;
    }

    private static void EnforceRamBudget(string? keepBucket)
    {
        long cap = MaxMemoryBytes;
        if (cap <= 0) return;
        long total = 0;
        foreach (var kv in Loaded)
            total += Math.Max(0, Volatile.Read(ref kv.Value.ApproxBytes));
        if (total <= cap) return;
        long target = cap * 3 / 4;
        var candidates = Loaded
            .Where(kv => kv.Key != keepBucket)
            .OrderBy(kv => Volatile.Read(ref kv.Value.LastTouched))
            .ToList();
        foreach (var (k, _) in candidates)
        {
            if (total <= target) break;
            if (Loaded.TryRemove(k, out var removed))
                total -= Math.Max(0, Volatile.Read(ref removed.ApproxBytes));
        }
    }

    /// <summary>Espera brevemente a que terminen las escrituras pendientes (al cerrar o en pruebas).</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Volatile.Read(ref _pendingWrites) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(5);
    }

    /// <summary>Olvida lo cargado en memoria (se vuelve a leer del disco): para pruebas.</summary>
    public static void ClearMemory()
    {
        Flush(2000);
        Loaded.Clear();
    }

    public static bool TryGet(string bucket, string key, out byte[] data)
    {
        var state = Bucket(bucket);
        if (state.Map.TryGetValue(key, out var e))
        {
            Volatile.Write(ref e.LastUsed, Interlocked.Increment(ref _seq));
            data = e.Data;
            return true;
        }

        data = Array.Empty<byte>();
        return false;
    }

    public static void Put(string bucket, string key, byte[] data)
    {
        var state = Bucket(bucket);
        long seq = Interlocked.Increment(ref _seq);
        if (state.Map.TryGetValue(key, out var old))
        {
            if (old.Data.AsSpan().SequenceEqual(data))
            {
                Volatile.Write(ref old.LastUsed, seq);
                return;
            }

            long diff = data.Length - old.Data.Length;
            old.Data = data;
            Volatile.Write(ref old.LastUsed, seq);
            Interlocked.Add(ref state.ApproxBytes, diff);
        }
        else
        {
            state.Map[key] = new Entry(data, seq);
            long add = data.Length + key.Length + 64;
            Interlocked.Add(ref state.ApproxBytes, add);
        }

        EnforceRamBudget(keepBucket: bucket);
        var root = Root;
        if (root == null) return;
        EnsureWorker();
        Interlocked.Increment(ref _pendingWrites);
        if (!WriteQueue.Writer.TryWrite(new WriteJob(root, bucket, key, data, state)))
            Interlocked.Decrement(ref _pendingWrites);
    }

    private static void Write(BinaryWriter w, string key, byte[] data)
    {
        var kb = Encoding.UTF8.GetBytes(key);
        w.Write(kb.Length);
        w.Write(kb);
        w.Write(data.Length);
        w.Write(data);
    }

    /// <summary>Reescribe el cajón conservando exactamente la mitad más usada/reciente (LRU real) y podando RAM.</summary>
    private static void Rewrite(string path, BucketState state)
    {
        var ordered = state.Map
            .Select(kv => (kv.Key, Entry: kv.Value, Seq: Volatile.Read(ref kv.Value.LastUsed)))
            .OrderByDescending(x => x.Seq)
            .ToArray();
        var tmp = AtomicFile.TempPath(path);
        var keptKeys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var w = new BinaryWriter(fs))
            {
                long bytes = 0;
                for (int i = 0; i < ordered.Length && bytes < MaxFileBytes / 2; i++)
                {
                    var item = ordered[i];
                    Write(w, item.Key, item.Entry.Data);
                    keptKeys.Add(item.Key);
                    bytes += item.Entry.Data.Length + item.Key.Length + 8;
                }
            }

            File.Move(tmp, path, overwrite: true);
            foreach (var item in ordered)
            {
                if (!keptKeys.Contains(item.Key) && state.Map.TryRemove(item.Key, out var evicted))
                {
                    long sub = evicted.Data.Length + item.Key.Length + 64;
                    Interlocked.Add(ref state.ApproxBytes, -sub);
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
