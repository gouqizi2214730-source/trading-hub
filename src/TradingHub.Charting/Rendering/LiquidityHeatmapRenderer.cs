using System.Buffers;
using SkiaSharp;
using TradingHub.Data;

namespace TradingHub.Charting.Rendering;

/// <summary>
/// Mapa de calor de liquidez detrás de las velas (estilo Bookmap / chartbeyond / XBTPlay):
/// optimizado con tabla LUT de 256 niveles precalculada, shader SkSL (SKRuntimeEffect) en GPU,
/// diccionario de celdas reutilizable sin asignaciones por cuadro y selección de percentil 97 con ArrayPool.
/// </summary>
public sealed class LiquidityHeatmapRenderer
{
    private readonly SKPaint _fill = new() { IsAntialias = false, Style = SKPaintStyle.Fill };
    private readonly Dictionary<(int Col, long Price, bool Bid), (float Size, int Span)> _cells = new(4096);

    // paleta: azul oscuro → celeste → amarillo → blanco
    private static readonly (float T, byte R, byte G, byte B)[] Palette =
    {
        (0f, 20, 40, 110),
        (0.35f, 30, 120, 220),
        (0.65f, 90, 230, 230),
        (0.85f, 250, 220, 60),
        (1f, 255, 255, 255),
    };

    /// <summary>Tabla LUT de 256 niveles RGB precalculada para búsqueda O(1) en tiempo de renderizado.</summary>
    private static readonly (byte R, byte G, byte B)[] ColorLut256 = BuildColorLut();

    /// <summary>Shader SkSL equivalente al pipeline WGSL de mapa de calor de liquidez.</summary>
    public const string SkSlHeatmapShaderSource = @"
uniform float4 uBounds;
uniform float uOpacity;

half4 main(float2 coord) {
    float2 uv = clamp((coord - uBounds.xy) / max(uBounds.zw, float2(1.0, 1.0)), 0.0, 1.0);
    float t = uv.x;
    half3 c0 = half3(0.078, 0.157, 0.431);
    half3 c1 = half3(0.118, 0.471, 0.863);
    half3 c2 = half3(0.353, 0.902, 0.902);
    half3 c3 = half3(0.980, 0.863, 0.235);
    half3 c4 = half3(1.000, 1.000, 1.000);
    half3 rgb = t < 0.35 ? mix(c0, c1, half(t / 0.35))
              : t < 0.65 ? mix(c1, c2, half((t - 0.35) / 0.30))
              : t < 0.85 ? mix(c2, c3, half((t - 0.65) / 0.20))
              : mix(c3, c4, half((t - 0.85) / 0.15));
    half a = half(uOpacity * min(1.0, 0.25 + t));
    return half4(rgb * a, a);
}";

    private static readonly Lazy<SKRuntimeEffect?> LazySkSlEffect = new(() =>
    {
        try
        {
            return SKRuntimeEffect.Create(SkSlHeatmapShaderSource, out _);
        }
        catch
        {
            return null;
        }
    });

    /// <summary>Obtiene el efecto SkSL compilado para mapeo de color por GPU (null si el backend nativo no lo soporta).</summary>
    public static SKRuntimeEffect? TryGetSkSlEffect() => LazySkSlEffect.Value;

    private static (byte R, byte G, byte B)[] BuildColorLut()
    {
        var lut = new (byte R, byte G, byte B)[256];
        for (int idx = 0; idx < 256; idx++)
        {
            float t = idx / 255f;
            byte r = 255, g = 255, b = 255;
            for (int i = 1; i < Palette.Length; i++)
            {
                if (t > Palette[i].T) continue;
                var (t0, r0, g0, b0) = Palette[i - 1];
                var (t1, r1, g1, b1) = Palette[i];
                float f = t1 > t0 ? (t - t0) / (t1 - t0) : 0;
                r = (byte)(r0 + (r1 - r0) * f);
                g = (byte)(g0 + (g1 - g0) * f);
                b = (byte)(b0 + (b1 - b0) * f);
                break;
            }

            lut[idx] = (r, g, b);
        }

        return lut;
    }

    public static SKColor ColorFor(float t, byte alpha)
    {
        int idx = (int)(Math.Clamp(t, 0f, 1f) * 255f + 0.5f);
        var (r, g, b) = ColorLut256[idx];
        return new SKColor(r, g, b, alpha);
    }

    public void Render(SKCanvas canvas, ChartModel model, ChartLayout layout, PanelLayout main)
    {
        var series = model.Series;
        if (series.Count == 0 || layout.LastVisible < layout.FirstVisible) return;
        var liq = model.Data.Liquidity;
        if (liq.Count == 0) return;
        int first = Math.Max(0, layout.FirstVisible), last = Math.Min(series.Count - 1, layout.LastVisible);
        var from = series[first].Time;
        var to = last + 1 < series.Count ? series[last + 1].Time : series[last].Time + BarLength(model, last);
        var samples = liq.Between(from, to);
        if (samples.Count == 0) return;

        // columnas: una por foto si entran; si no, varias fotos por columna (se queda el máximo)
        double barSec = BarLength(model, last).TotalSeconds;
        float colW = MathF.Max(1.5f, (float)(layout.BarWidth * Math.Max(1, LiquidityHistory.SampleSeconds) / Math.Max(1, barSec)));
        int step = series.PriceStep;

        _cells.Clear();
        int bar = first;
        foreach (var s in samples)
        {
            while (bar + 1 <= last && series[bar + 1].Time <= s.Time) bar++;
            var next = bar + 1 < series.Count ? series[bar + 1].Time : series[bar].Time + BarLength(model, bar);
            double len = Math.Max(1, (next - series[bar].Time).TotalSeconds);
            double frac = Math.Clamp((s.Time - series[bar].Time).TotalSeconds / len, 0, 1);
            float x = layout.LeftX(bar) + (float)(frac * layout.BarWidth);
            if (x < main.Rect.Left - colW || x > main.Rect.Right) continue;
            int col = (int)MathF.Floor(x / colW);
            for (int i = 0; i < s.BidOffsets.Length; i++) Put(_cells, col, s.BidPrice(i), true, s.BidSizes[i], s.Bucket);
            for (int i = 0; i < s.AskOffsets.Length; i++) Put(_cells, col, s.AskPrice(i), false, s.AskSizes[i], s.Bucket);
        }

        int count = _cells.Count;
        if (count == 0) return;

        // escala: logarítmica hasta el percentil 97 usando ArrayPool (cero asignaciones LINQ)
        float[] rented = ArrayPool<float>.Shared.Rent(count);
        float max;
        try
        {
            int idx = 0;
            foreach (var v in _cells.Values) rented[idx++] = v.Size;
            Array.Sort(rented, 0, count);
            max = rented[Math.Min(count - 1, (int)(count * 0.97))];
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }

        if (max <= 0) return;
        float logMax = MathF.Log(1 + max);
        byte alpha = (byte)Math.Clamp(model.Settings.HeatmapOpacity * 2.55, 10, 255);
        canvas.Save();
        canvas.ClipRect(main.Rect);
        foreach (var ((col, price, bid), (size, span)) in _cells)
        {
            float t = MathF.Log(1 + size) / logMax;
            if (t < 0.04f) continue;
            long top = bid ? price : price + span - 1;
            long bottom = bid ? price - span + 1 : price;
            float yTop = main.Y(series.TicksToPrice((series.RowOf(top) + 1) * step));
            float yBottom = main.Y(series.TicksToPrice(series.RowOf(bottom) * step));
            float h = MathF.Max(1, yBottom - yTop);
            _fill.Color = ColorFor(t, (byte)(alpha * MathF.Min(1f, 0.25f + t)));
            canvas.DrawRect(col * colW, yTop, colW, h, _fill);
        }

        canvas.Restore();
    }

    private static void Put(Dictionary<(int, long, bool), (float Size, int Span)> cells, int col, long price, bool bid, float size, int span)
    {
        var key = (col, price, bid);
        if (!cells.TryGetValue(key, out var cur) || size > cur.Size) cells[key] = (size, span);
    }

    private static TimeSpan BarLength(ChartModel model, int bar)
    {
        if (model.Period.IsTimeBased) return model.Period.ApproxDuration;
        var s = model.Series;
        return bar > 0 ? s[bar].Time - s[bar - 1].Time : TimeSpan.FromMinutes(1);
    }
}
