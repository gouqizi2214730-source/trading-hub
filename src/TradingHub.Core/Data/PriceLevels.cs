using System.Runtime.InteropServices;

namespace TradingHub.Data;

/// <summary>Datos de un nivel de precio dentro de una vela (una fila del footprint).</summary>
public struct LevelData
{
    /// <summary>Volumen vendido agresivamente (pegó contra el bid).</summary>
    public decimal Bid;

    /// <summary>Volumen comprado agresivamente (pegó contra el ask).</summary>
    public decimal Ask;

    /// <summary>Volumen sin lado conocido.</summary>
    public decimal Between;

    /// <summary>Cantidad de operaciones.</summary>
    public int Trades;

    /// <summary>Hora (UTC, ticks) de la última operación en el nivel.</summary>
    public long LastTimeTicks;

    public readonly decimal Volume => Bid + Ask + Between;
    public readonly decimal Delta => Ask - Bid;
    public readonly bool IsEmpty => Trades == 0;
}

/// <summary>
/// Niveles de precio de una vela, indexados por fila (precio en ticks / paso de fila).
/// Arquitectura híbrida: arreglo denso (&lt;= 1024 filas, máx. 64 KB — nunca toca el LOH) para velas normales,
/// con promoción automática a mapa disperso O(1) (via CollectionsMarshal) para rangos amplios o picos extremos,
/// eliminando cualquier riesgo de asignación gigabyte en LOH/OOM.
/// </summary>
public sealed class PriceLevels
{
    /// <summary>Máximo de filas en modo denso (1024 × 64 B = 64 KB &lt; umbral LOH de 85 KB).</summary>
    public const int MaxDenseSpan = 1024;

    private LevelData[] _items = Array.Empty<LevelData>();
    private Dictionary<long, LevelData>? _sparse;
    private long _base;          // fila de _items[0] en modo denso
    private long _minRow = long.MaxValue;
    private long _maxRow = long.MinValue;

    public bool IsEmpty => _minRow > _maxRow;
    public bool IsDense => _sparse == null;
    public long MinRow => _minRow;
    public long MaxRow => _maxRow;

    /// <summary>Cantidad de filas entre la mínima y la máxima (acotada a int.MaxValue sin desborde).</summary>
    public int Span
    {
        get
        {
            if (IsEmpty) return 0;
            long d = _maxRow - _minRow + 1;
            return d >= int.MaxValue ? int.MaxValue : (int)d;
        }
    }

    /// <summary>Cantidad aproximada de entradas ocupadas (útil para predimensionar buffers de render).</summary>
    public int SparseCount => _sparse?.Count ?? Span;

    public ref LevelData GetOrAdd(long row)
    {
        if (_sparse != null)
        {
            if (row < _minRow) _minRow = row;
            if (row > _maxRow) _maxRow = row;
            return ref CollectionsMarshal.GetValueRefOrAddDefault(_sparse, row, out _);
        }

        if (_items.Length == 0)
        {
            _items = new LevelData[16];
            _base = row - 8;
        }
        else if (row < _base || row >= _base + _items.Length)
        {
            if (!TryGrowDense(row))
            {
                PromoteToSparse();
                if (row < _minRow) _minRow = row;
                if (row > _maxRow) _maxRow = row;
                return ref CollectionsMarshal.GetValueRefOrAddDefault(_sparse!, row, out _);
            }
        }

        if (row < _minRow) _minRow = row;
        if (row > _maxRow) _maxRow = row;
        return ref _items[row - _base];
    }

    private bool TryGrowDense(long row)
    {
        long newMin = Math.Min(_base, row);
        long newMax = Math.Max(_base + _items.Length - 1, row);
        long needed = newMax - newMin + 1;
        if (needed <= 0 || needed > MaxDenseSpan) return false;
        long size = Math.Min(MaxDenseSpan, Math.Max(needed + needed / 2, _items.Length * 2L));
        var arr = new LevelData[size];
        long pad = size - needed;
        long newBase = row < _base ? newMin - pad : newMin;
        Array.Copy(_items, 0, arr, _base - newBase, _items.Length);
        _items = arr;
        _base = newBase;
        return true;
    }

    private void PromoteToSparse()
    {
        var dict = new Dictionary<long, LevelData>(Math.Min(MaxDenseSpan, Math.Max(16, _items.Length)));
        if (!IsEmpty && _items.Length > 0)
        {
            for (long r = _minRow; r <= _maxRow; r++)
            {
                var d = _items[r - _base];
                if (!d.IsEmpty) dict[r] = d;
            }
        }

        _sparse = dict;
        _items = Array.Empty<LevelData>();
    }

    public bool TryGet(long row, out LevelData data)
    {
        if (IsEmpty || row < _minRow || row > _maxRow)
        {
            data = default;
            return false;
        }

        if (_sparse != null)
            return _sparse.TryGetValue(row, out data) && !data.IsEmpty;

        long i = row - _base;
        if ((ulong)i >= (ulong)_items.Length)
        {
            data = default;
            return false;
        }

        data = _items[i];
        return !data.IsEmpty;
    }

    public LevelData Get(long row)
    {
        TryGet(row, out var d);
        return d;
    }

    /// <summary>Recorre las filas con operaciones, de menor a mayor precio.</summary>
    public IEnumerable<(long Row, LevelData Data)> Enumerate()
    {
        if (IsEmpty) yield break;
        if (_sparse == null)
        {
            for (long r = _minRow; r <= _maxRow; r++)
            {
                var d = _items[r - _base];
                if (!d.IsEmpty) yield return (r, d);
            }

            yield break;
        }

        var keys = new long[_sparse.Count];
        int n = 0;
        foreach (var k in _sparse.Keys) keys[n++] = k;
        Array.Sort(keys, 0, n);
        for (int i = 0; i < n; i++)
        {
            var d = _sparse[keys[i]];
            if (!d.IsEmpty) yield return (keys[i], d);
        }
    }

    /// <summary>
    /// Recorrido sin asignaciones de enumerador para render y agregación (en modo denso va en orden exacto;
    /// en modo disperso recorre todas las entradas no vacías).
    /// </summary>
    public void ForEachUnordered(Action<long, LevelData> visit)
    {
        if (IsEmpty) return;
        if (_sparse == null)
        {
            for (long r = _minRow; r <= _maxRow; r++)
            {
                ref readonly var d = ref _items[r - _base];
                if (!d.IsEmpty) visit(r, d);
            }

            return;
        }

        foreach (var kv in _sparse)
            if (!kv.Value.IsEmpty) visit(kv.Key, kv.Value);
    }

    /// <summary>Copia las filas no vacías ordenadas a un buffer reutilizable (sin asignaciones por cuadro en modo denso).</summary>
    public int CopyNonEmptyTo(List<(long Row, LevelData Data)> dest, bool sortIfSparse = true)
    {
        dest.Clear();
        if (IsEmpty) return 0;
        if (_sparse == null)
        {
            for (long r = _minRow; r <= _maxRow; r++)
            {
                ref readonly var d = ref _items[r - _base];
                if (!d.IsEmpty) dest.Add((r, d));
            }

            return dest.Count;
        }

        foreach (var kv in _sparse)
            if (!kv.Value.IsEmpty) dest.Add((kv.Key, kv.Value));
        if (sortIfSparse && dest.Count > 1)
            dest.Sort(static (a, b) => a.Row.CompareTo(b.Row));
        return dest.Count;
    }

    /// <summary>Acceso directo sin chequeo para el render (solo en modo denso, r entre MinRow y MaxRow).</summary>
    public ref readonly LevelData UnsafeAt(long row) => ref _items[row - _base];

    public void Clear()
    {
        _items = Array.Empty<LevelData>();
        _sparse?.Clear();
        _sparse = null;
        _minRow = long.MaxValue;
        _maxRow = long.MinValue;
    }
}
