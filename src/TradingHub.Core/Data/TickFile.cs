using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using TradingHub.Common;
using TradingHub.Market;

namespace TradingHub.Data;

/// <summary>
/// Formato binario compacto para guardar operaciones (≈6 bytes por tick).
/// Un archivo por instrumento y día UTC: {raíz}/{feed}/{símbolo}/{yyyy-MM-dd}.vtk
///
/// VTK2 (actual): bloques enmarcados (hasta 4096 ticks) con encabezado de índice temporal [minMs, maxMs] y suma CRC32:
/// permite lectura en streaming saltando bloques fuera de rango sin cargar el archivo entero en LOH y verifica integridad
/// exacta por CRC32 (eliminando la heurística falsa de saltos de precio &gt; 3 %).
/// Mantiene lector transparente para archivos VTK1 heredados.
/// </summary>
public static class TickFile
{
    private static readonly byte[] MagicV1 = "VTK1"u8.ToArray();
    private static readonly byte[] MagicV2 = "VTK2"u8.ToArray();
    private const uint FrameMarker = 0x324B5456u; // "VTK2"
    private const int FrameMaxTrades = 4096;

    // compuerta en proceso por (feed, símbolo) para serializar escrituras entre TickRecorder y HistoricalData.WriteDay
    private static readonly ConcurrentDictionary<string, object> SymbolGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, List<Action<DateOnly?>>> WriterInvalidators = new(StringComparer.OrdinalIgnoreCase);

    private static string SymbolKey(string feedId, string symbol) => feedId + "|" + symbol;

    public static object SymbolGate(string feedId, string symbol) =>
        SymbolGates.GetOrAdd(SymbolKey(feedId, symbol), static _ => new object());

    internal static IDisposable RegisterWriterInvalidator(string feedId, string symbol, Action<DateOnly?> onInvalidate)
    {
        string key = SymbolKey(feedId, symbol);
        lock (SymbolGate(feedId, symbol))
        {
            var list = WriterInvalidators.GetOrAdd(key, static _ => new List<Action<DateOnly?>>());
            list.Add(onInvalidate);
        }

        return new InvalidatorRegistration(feedId, symbol, onInvalidate);
    }

    /// <summary>
    /// Must be invoked while holding <see cref="SymbolGate(string, string)"/> before reading/replacing a day's .vtk file,
    /// forcing any active <see cref="TickRecorder"/> writer on that day to flush and close its handle.
    /// </summary>
    internal static void InvalidateWriters(string feedId, string symbol, DateOnly? day)
    {
        if (!WriterInvalidators.TryGetValue(SymbolKey(feedId, symbol), out var list)) return;
        for (int i = 0; i < list.Count; i++)
        {
            try { list[i](day); }
            catch { /* best effort */ }
        }
    }

    private sealed class InvalidatorRegistration(string feedId, string symbol, Action<DateOnly?> callback) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (SymbolGate(feedId, symbol))
            {
                if (WriterInvalidators.TryGetValue(SymbolKey(feedId, symbol), out var list))
                    list.Remove(callback);
            }
        }
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[i] = c;
        }

        return t;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        var table = CrcTable;
        for (int i = 0; i < data.Length; i++)
            c = table[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    public static string DayPath(string root, string feedId, string symbol, DateOnly day) =>
        Path.Combine(root, Sanitize(feedId), Sanitize(symbol), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".vtk");

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    public static IEnumerable<DateOnly> AvailableDays(string root, string feedId, string symbol)
    {
        var dir = Path.Combine(root, Sanitize(feedId), Sanitize(symbol));
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*.vtk").OrderBy(x => x))
        {
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                yield return d;
        }
    }

    /// <summary>Escritor en modo append VTK2 con bloques indexados y CRC32 (sin carrera TOCTOU en el encabezado).</summary>
    public sealed class Writer : IDisposable
    {
        private readonly FileStream _fs;
        private readonly Instrument _instrument;
        private readonly MemoryStream _frameBuf = new(1 << 15);
        private readonly bool _v1Mode;
        private int _frameCount;
        private long _minMs = long.MaxValue, _maxMs = long.MinValue;
        private bool _hasPrev;
        private long _prevId, _prevMs, _prevPrice;
        private int _sinceKey;
        private bool _disposed;

        public int PendingCount => _v1Mode ? (_frameBuf.Length > 0 ? 1 : 0) : _frameCount;

        public Writer(string path, Instrument instrument)
        {
            _instrument = instrument;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // OpenOrCreate + check Length under the open handle eliminates File.Exists TOCTOU
            _fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
            if (_fs.Length == 0)
            {
                WriteV2Header();
            }
            else
            {
                Span<byte> hdr = stackalloc byte[4];
                int n = _fs.Read(hdr);
                if (n == 4 && hdr.SequenceEqual(MagicV1))
                {
                    _v1Mode = true;
                    _fs.Seek(0, SeekOrigin.End);
                }
                else if (n == 4 && hdr.SequenceEqual(MagicV2))
                {
                    int tsLen = _fs.ReadByte();
                    if (tsLen <= 0 || tsLen > 64 || 5 + tsLen > _fs.Length)
                    {
                        _fs.SetLength(0);
                        _fs.Position = 0;
                        WriteV2Header();
                    }
                    else
                    {
                        long lastGoodPos = 5 + tsLen;
                        Span<byte> fhdr = stackalloc byte[32];
                        while (lastGoodPos + 32 <= _fs.Length)
                        {
                            _fs.Position = lastGoodPos;
                            if (ReadFully(_fs, fhdr) < 32) break;
                            uint marker = BinaryPrimitives.ReadUInt32LittleEndian(fhdr[0..4]);
                            int count = BinaryPrimitives.ReadInt32LittleEndian(fhdr[4..8]);
                            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(fhdr[24..28]);
                            if (marker != FrameMarker || count <= 0 || count > 1_000_000 || payloadLen <= 0 || payloadLen > 64 << 20)
                                break;
                            if (lastGoodPos + 32 + payloadLen > _fs.Length)
                                break;
                            lastGoodPos += 32 + payloadLen;
                        }

                        if (lastGoodPos < _fs.Length)
                        {
                            _fs.SetLength(lastGoodPos);
                            _fs.Flush();
                        }

                        _fs.Seek(lastGoodPos, SeekOrigin.Begin);
                    }
                }
                else
                {
                    _fs.SetLength(0);
                    _fs.Position = 0;
                    WriteV2Header();
                }
            }
        }

        private void WriteV2Header()
        {
            _fs.Write(MagicV2);
            var ts = Encoding.UTF8.GetBytes(_instrument.TickSize.ToString(CultureInfo.InvariantCulture));
            _fs.WriteByte((byte)ts.Length);
            _fs.Write(ts);
            _fs.Flush();
        }

        public void Write(in Trade t)
        {
            long ms = new DateTimeOffset(t.Time).ToUnixTimeMilliseconds();
            long price = _instrument.ToTicks(t.Price);
            var (mantissa, scale) = SplitDecimal(t.Volume);

            if (_v1Mode)
            {
                WriteV1Record(in t, ms, price, mantissa, scale);
                return;
            }

            bool key = _frameCount == 0 || !_hasPrev || ms < _prevMs || t.Id < _prevId;
            byte flags = (byte)(((byte)t.Side & 0x3) | (key ? 0x4 : 0) | ((scale & 0x1F) << 3));
            Span<byte> buf = stackalloc byte[48];
            int n = 0;
            buf[n++] = flags;
            if (key)
            {
                n += WriteVarint(buf[n..], (ulong)t.Id);
                n += WriteVarint(buf[n..], (ulong)ms);
                n += WriteVarint(buf[n..], ZigZag(price));
            }
            else
            {
                n += WriteVarint(buf[n..], ZigZag(t.Id - _prevId));
                n += WriteVarint(buf[n..], (ulong)(ms - _prevMs));
                n += WriteVarint(buf[n..], ZigZag(price - _prevPrice));
            }

            n += WriteVarint(buf[n..], mantissa);
            _frameBuf.Write(buf[..n]);
            if (ms < _minMs) _minMs = ms;
            if (ms > _maxMs) _maxMs = ms;
            _frameCount++;
            _hasPrev = true;
            _prevId = t.Id;
            _prevMs = ms;
            _prevPrice = price;

            if (_frameCount >= FrameMaxTrades) FlushFrame();
        }

        private void WriteV1Record(in Trade t, long ms, long price, ulong mantissa, int scale)
        {
            bool key = !_hasPrev || ms < _prevMs || _sinceKey >= 4096 || t.Id < _prevId;
            byte flags = (byte)(((byte)t.Side & 0x3) | (key ? 0x4 : 0) | ((scale & 0x1F) << 3));
            Span<byte> buf = stackalloc byte[48];
            int n = 0;
            buf[n++] = flags;
            if (key)
            {
                n += WriteVarint(buf[n..], (ulong)t.Id);
                n += WriteVarint(buf[n..], (ulong)ms);
                n += WriteVarint(buf[n..], ZigZag(price));
                _sinceKey = 0;
            }
            else
            {
                n += WriteVarint(buf[n..], ZigZag(t.Id - _prevId));
                n += WriteVarint(buf[n..], (ulong)(ms - _prevMs));
                n += WriteVarint(buf[n..], ZigZag(price - _prevPrice));
                _sinceKey++;
            }

            n += WriteVarint(buf[n..], mantissa);
            _frameBuf.Write(buf[..n]);
            _hasPrev = true;
            _prevId = t.Id;
            _prevMs = ms;
            _prevPrice = price;
            if (_frameBuf.Length >= 32768)
            {
                _fs.Write(_frameBuf.GetBuffer(), 0, (int)_frameBuf.Length);
                _frameBuf.SetLength(0);
            }
        }

        private void FlushFrame()
        {
            if (_v1Mode)
            {
                if (_frameBuf.Length > 0)
                {
                    _fs.Write(_frameBuf.GetBuffer(), 0, (int)_frameBuf.Length);
                    _frameBuf.SetLength(0);
                }

                return;
            }

            if (_frameCount == 0) return;
            int payloadLen = (int)_frameBuf.Length;
            var payload = _frameBuf.GetBuffer().AsSpan(0, payloadLen);
            Span<byte> header = stackalloc byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], FrameMarker);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..8], _frameCount);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..16], _minMs);
            BinaryPrimitives.WriteInt64LittleEndian(header[16..24], _maxMs);
            BinaryPrimitives.WriteInt32LittleEndian(header[24..28], payloadLen);
            BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], Crc32(payload));
            _fs.Write(header);
            _fs.Write(payload);

            _frameBuf.SetLength(0);
            _frameCount = 0;
            _minMs = long.MaxValue;
            _maxMs = long.MinValue;
            _hasPrev = false;
        }

        public void Flush()
        {
            if (_disposed) return;
            FlushFrame();
            _fs.Flush();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                FlushFrame();
                _fs.Flush();
            }
            finally
            {
                _frameBuf.Dispose();
                _fs.Dispose();
            }
        }
    }

    /// <summary>Tamaño del tick guardado en el encabezado del archivo (null si no se puede leer).</summary>
    public static decimal? ReadTickSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) != 4 || (!magic.SequenceEqual(MagicV2) && !magic.SequenceEqual(MagicV1))) return null;
            int len = fs.ReadByte();
            if (len <= 0 || len > 64) return null;
            Span<byte> buf = stackalloc byte[len];
            fs.ReadExactly(buf);
            return decimal.Parse(Encoding.UTF8.GetString(buf), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Lee un archivo completo. Devuelve las operaciones en el orden guardado, sin los tramos dañados.</summary>
    public static List<Trade> Read(string path) => Read(path, out _);

    /// <summary>Lee solo el rango [fromUtc, toUtc) en streaming (en VTK2 salta bloques enteros sin decodificarlos).</summary>
    public static List<Trade> ReadRange(string path, DateTime fromUtc, DateTime toUtc, out int dropped)
    {
        var fromNorm = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
        var toNorm = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc);
        long fromMs = new DateTimeOffset(fromNorm).ToUnixTimeMilliseconds();
        long toMs = new DateTimeOffset(toNorm).ToUnixTimeMilliseconds();
        if (toNorm.Ticks % TimeSpan.TicksPerMillisecond != 0 && toMs < long.MaxValue) toMs++;
        return ReadCore(path, fromMs, toMs, out dropped);
    }

    public static List<Trade> Read(string path, out int dropped) => ReadCore(path, long.MinValue, long.MaxValue, out dropped);

    private static List<Trade> ReadCore(string path, long rangeFromMs, long rangeToMs, out int dropped)
    {
        dropped = 0;
        var result = new List<Trade>();
        if (!File.Exists(path)) return result;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        if (fs.Length < 5)
        {
            if (fs.Length > 0) dropped = 1;
            return result;
        }
        Span<byte> magic = stackalloc byte[4];
        if (fs.Read(magic) != 4) return result;
        int tsLen = fs.ReadByte();
        if (tsLen <= 0 || tsLen > 64 || fs.Position + tsLen > fs.Length)
        {
            dropped = 1;
            return result;
        }
        Span<byte> tsBuf = stackalloc byte[tsLen];
        fs.ReadExactly(tsBuf);
        if (!decimal.TryParse(Encoding.UTF8.GetString(tsBuf), NumberStyles.Float, CultureInfo.InvariantCulture, out var tickSize) || tickSize <= 0)
        {
            dropped = 1;
            return result;
        }

        if (magic.SequenceEqual(MagicV2))
            return ReadV2Streaming(fs, tickSize, rangeFromMs, rangeToMs, out dropped);
        if (magic.SequenceEqual(MagicV1))
            return ReadV1Legacy(fs, path, tickSize, rangeFromMs, rangeToMs, out dropped);
        dropped = 1;
        return result;
    }

    private static List<Trade> ReadV2Streaming(FileStream fs, decimal tickSize, long rangeFromMs, long rangeToMs, out int dropped)
    {
        dropped = 0;
        var result = new List<Trade>();
        Span<byte> header = stackalloc byte[32];
        byte[] payloadBuf = Array.Empty<byte>();
        bool filterRange = rangeFromMs != long.MinValue || rangeToMs != long.MaxValue;

        while (fs.Position + 32 <= fs.Length)
        {
            long frameStart = fs.Position;
            int hr = ReadFully(fs, header);
            if (hr < 32) break;
            uint marker = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
            long minMs = BinaryPrimitives.ReadInt64LittleEndian(header[8..16]);
            long maxMs = BinaryPrimitives.ReadInt64LittleEndian(header[16..24]);
            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header[24..28]);
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header[28..32]);

            if (marker != FrameMarker || count <= 0 || count > 1_000_000 || payloadLen <= 0 || payloadLen > 64 << 20)
            {
                dropped++;
                if (TryResyncNextFrame(fs, frameStart + 1, fs.Length, out long nextPos))
                {
                    fs.Position = nextPos;
                    continue;
                }

                fs.Position = fs.Length;
                break; // encabezado de bloque corrupto o truncado
            }

            if (fs.Position + payloadLen > fs.Length)
            {
                dropped += count;
                if (TryResyncNextFrame(fs, frameStart + 1, fs.Length, out long nextPos))
                {
                    fs.Position = nextPos;
                    continue;
                }

                fs.Position = fs.Length;
                break; // último bloque truncado por corte de energía
            }

            long frameEnd = frameStart + 32 + payloadLen;

            // salto O(1) por índice temporal del bloque sin leer ni decodificar
            if (filterRange && (maxMs < rangeFromMs || minMs >= rangeToMs))
            {
                fs.Seek(payloadLen, SeekOrigin.Current);
                continue;
            }

            if (payloadBuf.Length < payloadLen) payloadBuf = new byte[Math.Max(payloadLen, payloadBuf.Length * 2)];
            int pr = ReadFully(fs, payloadBuf.AsSpan(0, payloadLen));
            if (pr < payloadLen)
            {
                dropped += count;
                break;
            }

            if (Crc32(payloadBuf.AsSpan(0, payloadLen)) != expectedCrc)
            {
                dropped += count;
                // si un bloque truncado fue seguido por otro válido, re-sincronizar dentro de la región dañada
                if (TryResyncNextFrame(fs, frameStart + 1, frameEnd, out long nextPos))
                    fs.Position = nextPos;
                else
                    fs.Position = frameEnd;
                continue; // bloque dañado verificado por CRC32: descartar solo este bloque
            }

            int pos = 0;
            long prevId = 0, prevMs = 0, prevPrice = 0;
            try
            {
                for (int i = 0; i < count && pos < payloadLen; i++)
                {
                    byte flags = payloadBuf[pos++];
                    int sideBits = flags & 0x3;
                    bool key = (flags & 0x4) != 0;
                    int scale = (flags >> 3) & 0x1F;
                    long id, ms, price;
                    if (key)
                    {
                        id = (long)ReadVarint(payloadBuf, ref pos);
                        ms = (long)ReadVarint(payloadBuf, ref pos);
                        price = UnZigZag(ReadVarint(payloadBuf, ref pos));
                    }
                    else
                    {
                        id = prevId + UnZigZag(ReadVarint(payloadBuf, ref pos));
                        ms = prevMs + (long)ReadVarint(payloadBuf, ref pos);
                        price = prevPrice + UnZigZag(ReadVarint(payloadBuf, ref pos));
                    }

                    ulong mant = ReadVarint(payloadBuf, ref pos);
                    prevId = id;
                    prevMs = ms;
                    prevPrice = price;
                    if (sideBits == 3 || scale > 28 || price <= 0) continue;
                    if (filterRange && (ms < rangeFromMs || ms >= rangeToMs)) continue;
                    var vol = new decimal((int)(mant & 0xFFFFFFFF), (int)(mant >> 32), 0, false, (byte)scale);
                    result.Add(new Trade(id, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, price * tickSize, vol, (TradeSide)sideBits));
                }
            }
            catch (IndexOutOfRangeException)
            {
                dropped++;
            }
        }

        if (fs.Position < fs.Length) dropped++;
        return result;
    }

    private static bool TryResyncNextFrame(FileStream fs, long startPos, long searchLimit, out long foundPos)
    {
        foundPos = -1;
        long limit = Math.Min(searchLimit, fs.Length - 32);
        if (startPos > limit) return false;
        const int chunk = 64 * 1024;
        var buf = new byte[chunk + 3];
        Span<byte> hdr = stackalloc byte[32];
        byte[]? crcBuf = null;
        long pos = startPos;
        while (pos <= limit)
        {
            fs.Position = pos;
            int toRead = (int)Math.Min(buf.Length, (fs.Length - pos));
            int read = ReadFully(fs, buf.AsSpan(0, toRead));
            if (read < 4) break;
            int scanEnd = Math.Min(read - 4, (int)Math.Min(int.MaxValue, limit - pos));
            for (int i = 0; i <= scanEnd; i++)
            {
                if (buf[i] == (byte)'V' && buf[i + 1] == (byte)'T' && buf[i + 2] == (byte)'K' && buf[i + 3] == (byte)'2')
                {
                    long cand = pos + i;
                    fs.Position = cand;
                    if (ReadFully(fs, hdr) < 32) continue;
                    int count = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
                    int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr[24..28]);
                    uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(hdr[28..32]);
                    if (count <= 0 || count > 1_000_000 || payloadLen <= 0 || payloadLen > 64 << 20 || cand + 32 + payloadLen > fs.Length)
                        continue;
                    if (crcBuf == null || crcBuf.Length < payloadLen) crcBuf = new byte[payloadLen];
                    if (ReadFully(fs, crcBuf.AsSpan(0, payloadLen)) == payloadLen && Crc32(crcBuf.AsSpan(0, payloadLen)) == expectedCrc)
                    {
                        foundPos = cand;
                        return true;
                    }
                }
            }

            if (read <= 3) break;
            pos += read - 3;
        }

        return false;
    }

    private static int ReadFully(FileStream fs, Span<byte> dest)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int r = fs.Read(dest[total..]);
            if (r <= 0) break;
            total += r;
        }

        return total;
    }

    private static List<Trade> ReadV1Legacy(FileStream fs, string path, decimal tickSize, long rangeFromMs, long rangeToMs, out int dropped)
    {
        dropped = 0;
        var result = new List<Trade>();
        long rem = fs.Length - fs.Position;
        if (rem <= 0) return result;
        var data = new byte[rem];
        int actual = ReadFully(fs, data);
        int pos = 0;

        long minMs = long.MinValue, maxMs = long.MaxValue;
        if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            minMs = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds() - 60_000;
            maxMs = minMs + 86_400_000 + 120_000;
        }

        var keys = new List<int>();
        List<int>? bad = null;
        long prevId = 0, prevMs = 0, prevPrice = 0;
        long firstId = -1;
        try
        {
            while (pos < actual)
            {
                byte flags = data[pos++];
                int sideBits = flags & 0x3;
                bool key = (flags & 0x4) != 0;
                int scale = (flags >> 3) & 0x1F;
                long id, ms, price, dId = 1, dPrice = 0;
                if (key)
                {
                    id = (long)ReadVarint(data, ref pos);
                    ms = (long)ReadVarint(data, ref pos);
                    price = UnZigZag(ReadVarint(data, ref pos));
                }
                else
                {
                    dId = UnZigZag(ReadVarint(data, ref pos));
                    id = prevId + dId;
                    ms = prevMs + (long)ReadVarint(data, ref pos);
                    dPrice = UnZigZag(ReadVarint(data, ref pos));
                    price = prevPrice + dPrice;
                }

                ulong mant = ReadVarint(data, ref pos);
                if (pos > actual) break;
                if (firstId < 0) firstId = id;

                // En VTK1 heredado eliminamos la falsa heurística de salto > 3 % que borraba gaps reales de apertura/noticias;
                // mantenemos solo validaciones estructurales fuertes (lado, escala, signo, ventana del día, monotonía de id).
                bool ok = sideBits != 3 && scale <= 28 && price > 0 && ms >= minMs && ms < maxMs
                          && (!key || firstId < 1L << 28 || (id > firstId / 64 && id / 64 < firstId))
                          && (key || dId > 0 || (dId == 0 && dPrice == 0));
                if (key) keys.Add(result.Count);
                if (ok)
                {
                    var vol = new decimal((int)(mant & 0xFFFFFFFF), (int)(mant >> 32), 0, false, (byte)scale);
                    result.Add(new Trade(id, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, price * tickSize, vol, (TradeSide)sideBits));
                }
                else
                {
                    (bad ??= new List<int>()).Add(result.Count);
                    result.Add(default);
                }

                prevId = id;
                prevMs = ms;
                prevPrice = price;
            }
        }
        catch (IndexOutOfRangeException)
        {
            // último registro incompleto
        }

        if (bad != null || !Increasing(result, null))
        {
            var drop = Zones(bad, keys, result.Count);
            if (!Increasing(result, drop))
            {
                int n = result.Count;
                var dist = new int[n];
                int lastDrop = int.MinValue / 2;
                for (int i = 0; i < n; i++)
                {
                    if (drop[i]) lastDrop = i;
                    dist[i] = i - lastDrop;
                }

                int nextDrop = int.MaxValue / 2;
                for (int i = n - 1; i >= 0; i--)
                {
                    if (drop[i]) nextDrop = i;
                    dist[i] = Math.Min(dist[i], nextDrop - i);
                }

                var extra = new List<int>();
                var seen = new Dictionary<long, int>(n);
                for (int i = 0; i < n; i++)
                {
                    if (drop[i]) continue;
                    var t = result[i];
                    if (!seen.TryGetValue(t.Id, out int j))
                    {
                        seen[t.Id] = i;
                        continue;
                    }

                    var o = result[j];
                    if (o.Time == t.Time && o.Price == t.Price && o.Volume == t.Volume) continue;
                    if (dist[i] <= dist[j]) extra.Add(i);
                    if (dist[j] <= dist[i]) extra.Add(j);
                    if (dist[j] > dist[i]) seen[t.Id] = j; else seen[t.Id] = i;
                }

                if (extra.Count > 0)
                {
                    var all = new List<int>(bad ?? new List<int>());
                    all.AddRange(extra);
                    all.Sort();
                    drop = Zones(all, keys, n);
                }
            }

            var clean = new List<Trade>(result.Count);
            for (int i = 0; i < result.Count; i++)
            {
                if (drop[i]) dropped++;
                else clean.Add(result[i]);
            }

            result = clean;
        }

        if (rangeFromMs != long.MinValue || rangeToMs != long.MaxValue)
        {
            var fromUtc = DateTimeOffset.FromUnixTimeMilliseconds(rangeFromMs).UtcDateTime;
            var toUtc = DateTimeOffset.FromUnixTimeMilliseconds(rangeToMs).UtcDateTime;
            result = result.Where(t => t.Time >= fromUtc && t.Time < toUtc).ToList();
        }

        return result;
    }

    private static bool Increasing(List<Trade> list, bool[]? drop)
    {
        long last = long.MinValue;
        for (int i = 0; i < list.Count; i++)
        {
            if (drop != null && drop[i]) continue;
            if (list[i].Id <= last) return false;
            last = list[i].Id;
        }

        return true;
    }

    private static bool[] Zones(List<int>? bad, List<int> keys, int count)
    {
        var drop = new bool[count];
        if (bad == null) return drop;
        for (int b = 0; b < bad.Count;)
        {
            int first = bad[b], last = first;
            while (b + 1 < bad.Count && bad[b + 1] - last <= 4096) last = bad[++b];
            b++;
            int k = keys.BinarySearch(first);
            int from = k >= 0 ? (k > 0 ? keys[k - 1] : 0) : (~k > 0 ? keys[~k - 1] : 0);
            int next = keys.BinarySearch(last + 1);
            int to = next >= 0 ? keys[next] : ~next < keys.Count ? keys[~next] : count;
            for (int i = from; i < to; i++) drop[i] = true;
        }

        return drop;
    }

    /// <summary>
    /// Reescribe un archivo sin los tramos dañados en formato VTK2 atómicamente.
    /// Devuelve cuántos registros se sacaron.
    /// </summary>
    public static int Repair(string path, Instrument instrument)
    {
        lock (SymbolGate(instrument.FeedId, instrument.Symbol))
        {
            DateOnly? day = DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            InvalidateWriters(instrument.FeedId, instrument.Symbol, day);
            var trades = Read(path, out int dropped);
            if (dropped == 0) return 0;
            var tmp = AtomicFile.TempPath(path);
            try
            {
                using (var w = new Writer(tmp, instrument))
                    foreach (var t in trades) w.Write(t);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }

            return dropped;
        }
    }

    /// <summary>
    /// Permiso exclusivo para grabar un instrumento: un solo proceso escribe sus archivos (dos escritores
    /// mezclan los registros y dañan el archivo). Devuelve null si otro ya lo tiene; se libera al cerrar.
    /// </summary>
    public static FileStream? TryLock(string root, string feedId, string symbol)
    {
        var dir = Path.Combine(root, Sanitize(feedId), Sanitize(symbol));
        try
        {
            Directory.CreateDirectory(dir);
            return new FileStream(Path.Combine(dir, ".grabando.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Ordena por id y elimina duplicados si hace falta.</summary>
    public static List<Trade> SortAndDedupe(List<Trade> trades)
    {
        bool sorted = true;
        for (int i = 1; i < trades.Count; i++)
        {
            if (trades[i].Id <= trades[i - 1].Id)
            {
                sorted = false;
                break;
            }
        }

        if (sorted) return trades;
        trades.Sort((a, b) => a.Id.CompareTo(b.Id));
        var res = new List<Trade>(trades.Count);
        long last = long.MinValue;
        foreach (var t in trades)
        {
            if (t.Id == last) continue;
            res.Add(t);
            last = t.Id;
        }

        return res;
    }

    internal static (ulong Mantissa, int Scale) SplitDecimal(decimal d)
    {
        d = Math.Abs(d) / 1.0000000000000000000000000000m; // normaliza (quita ceros)
        var bits = decimal.GetBits(d);
        int scale = (bits[3] >> 16) & 0xFF;
        if (bits[2] != 0 || scale > 28)
        {
            d = Math.Round(d, 8);
            bits = decimal.GetBits(d);
            scale = (bits[3] >> 16) & 0xFF;
        }

        ulong mant = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
        return (mant, Math.Min(scale, 31));
    }

    private static ulong ZigZag(long v) => (ulong)((v << 1) ^ (v >> 63));
    private static long UnZigZag(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);

    private static int WriteVarint(Span<byte> buf, ulong v)
    {
        int n = 0;
        while (v >= 0x80)
        {
            buf[n++] = (byte)(v | 0x80);
            v >>= 7;
        }

        buf[n++] = (byte)v;
        return n;
    }

    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 63) throw new IndexOutOfRangeException();
        }

        return result;
    }
}
