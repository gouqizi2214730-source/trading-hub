using System.Buffers;
using System.Runtime.InteropServices;
using SkiaSharp;
using TradingHub.Data;

namespace TradingHub.Charting.Rendering;

/// <summary>
/// Mapa de calor de liquidez detrás de las velas (estilo Bookmap / chartbeyond / XBTPlay):
/// rasteriza los niveles visibles (con recorte vertical Y antes de acumular) a una textura cacheada
/// (SKImage / shader SkSL de textura 2D en GPU con LUT de 256 niveles), emitiendo 1 sola llamada de textura
/// por cuadro en lugar de decenas de miles de DrawRect.
/// </summary>
public sealed class LiquidityHeatmapRenderer : IDisposable
{
    private readonly SKPaint _fill = new() { IsAntialias = false, Style = SKPaintStyle.Fill };
    private readonly Dictionary<(int Col, long Price, bool Bid), (float Size, int Span)> _cells = new(4096);
    private SKImage? _cachedImage;
    private HeatmapCacheKey _cachedKey;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private byte[] _intensityBuffer = Array.Empty<byte>();
    private bool _disposed;

    private readonly record struct HeatmapCacheKey(
        long LiqGeneration, int FirstVisible, int LastVisible, int SeriesCount, int PriceStep,
        long FirstTimeTicks, long LastTimeTicks, long BarLengthTicks,
        int RectLeftBits, int RectTopBits, int RectWidthBits, int RectHeightBits,
        long MainTopBits, long MainBottomBits, long BarWidthBits, long ScrollBarsBits, int Opacity);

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

    /// <summary>Shader SkSL 2D que muestrea una textura de intensidad (canal alfa) y aplica la rampa de color en GPU.</summary>
    public const string SkSlTextureShaderSource = @"
uniform shader uIntensity;
uniform float uOpacity;

half4 main(float2 coord) {
    float t = float(uIntensity.eval(coord).a);
    if (t < 0.04) return half4(0.0);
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
        try { return SKRuntimeEffect.Create(SkSlHeatmapShaderSource, out _); }
        catch { return null; }
    });

    private static readonly Lazy<SKRuntimeEffect?> LazySkSlTextureEffect = new(() =>
    {
        try { return SKRuntimeEffect.Create(SkSlTextureShaderSource, out _); }
        catch { return null; }
    });

    /// <summary>Obtiene el efecto SkSL compilado para mapeo de color por GPU (null si el backend nativo no lo soporta).</summary>
    public static SKRuntimeEffect? TryGetSkSlEffect() => LazySkSlEffect.Value;

    /// <summary>Obtiene el efecto SkSL de muestreo de textura 2D para renderizado de mapa de calor en GPU.</summary>
    public static SKRuntimeEffect? TryGetSkSlTextureEffect() => LazySkSlTextureEffect.Value;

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
        if (_disposed) return;
        var series = model.Series;
        if (series.Count == 0 || layout.LastVisible < layout.FirstVisible) return;
        if (main.Rect.Width < 2 || main.Rect.Height < 2) return;
        var liq = model.Data.Liquidity;
        long gen = liq.Generation;
        if (gen == 0 && liq.Count == 0) return;

        int first = Math.Max(0, layout.FirstVisible), last = Math.Min(series.Count - 1, layout.LastVisible);
        int opacity = Math.Clamp(model.Settings.HeatmapOpacity, 0, 100);
        var lastBarLen = BarLength(model, last);
        var key = new HeatmapCacheKey(
            gen, first, last, series.Count, series.PriceStep,
            series[first].Time.Ticks, series[last].Time.Ticks, lastBarLen.Ticks,
            BitConverter.SingleToInt32Bits(main.Rect.Left), BitConverter.SingleToInt32Bits(main.Rect.Top),
            BitConverter.SingleToInt32Bits(main.Rect.Width), BitConverter.SingleToInt32Bits(main.Rect.Height),
            BitConverter.DoubleToInt64Bits(main.Top), BitConverter.DoubleToInt64Bits(main.Bottom),
            BitConverter.DoubleToInt64Bits(layout.BarWidth), BitConverter.DoubleToInt64Bits(layout.ScrollBars),
            opacity);

        if (_cachedImage != null && key == _cachedKey)
        {
            DrawTexture(canvas, _cachedImage, main.Rect);
            return;
        }

        var from = series[first].Time;
        var to = last + 1 < series.Count ? series[last + 1].Time : series[last].Time + lastBarLen;
        var samples = liq.Between(from, to);
        if (samples.Count == 0)
        {
            _cachedImage?.Dispose();
            _cachedImage = null;
            _cachedKey = key;
            return;
        }

        // recorte vertical en ticks antes de insertar en el diccionario
        var inst = series.Instrument;
        long visMinTick = inst.TickSize > 0 ? inst.ToTicks((decimal)main.Bottom) : long.MinValue;
        long visMaxTick = inst.TickSize > 0 ? inst.ToTicks((decimal)main.Top) : long.MaxValue;
        if (visMinTick > visMaxTick) (visMinTick, visMaxTick) = (visMaxTick, visMinTick);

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
            long margin = Math.Max(step, s.Bucket) * 2L;
            long loTick = visMinTick == long.MinValue ? long.MinValue : visMinTick - margin;
            long hiTick = visMaxTick == long.MaxValue ? long.MaxValue : visMaxTick + margin;

            var bidOff = s.BidOffsets;
            var bidSz = s.BidSizes;
            for (int i = 0; i < bidOff.Length; i++)
            {
                long p = s.BestBid - bidOff[i];
                if (p < loTick) break; // bidOffsets están ordenados de mejor a peor precio
                if (p > hiTick) continue;
                Put(_cells, col, p, true, bidSz[i], s.Bucket);
            }

            var askOff = s.AskOffsets;
            var askSz = s.AskSizes;
            for (int i = 0; i < askOff.Length; i++)
            {
                long p = s.BestAsk + askOff[i];
                if (p > hiTick) break; // askOffsets están ordenados de mejor a peor precio
                if (p < loTick) continue;
                Put(_cells, col, p, false, askSz[i], s.Bucket);
            }
        }

        int count = _cells.Count;
        if (count == 0)
        {
            _cachedImage?.Dispose();
            _cachedImage = null;
            _cachedKey = key;
            return;
        }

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

        if (max <= 0)
        {
            _cachedImage?.Dispose();
            _cachedImage = null;
            _cachedKey = key;
            return;
        }

        // rasterizamos la grilla compacta en memoria y la subimos como textura 2D única (1 llamada GPU)
        int texW = Math.Clamp((int)MathF.Ceiling(main.Rect.Width), 1, 1280);
        int texH = Math.Clamp((int)MathF.Ceiling(main.Rect.Height), 1, 720);
        float sx = texW / main.Rect.Width;
        float sy = texH / main.Rect.Height;
        float originX = main.Rect.Left;
        float originY = main.Rect.Top;
        float logMax = MathF.Log(1f + max);

        // Siempre rasterizamos a BGRA8888 premultiplicado con ColorLut256 (1 llamada DrawImage):
        // evita SkVM/SIGILL en superficies CPU/SKPictureRecorder de SkiaSharp 2.88.9 y funciona igual en Windows y Linux.
        int intLen = texW * texH;
        if (_intensityBuffer.Length < intLen) _intensityBuffer = new byte[intLen];
        Array.Clear(_intensityBuffer, 0, intLen);

        foreach (var ((col, price, bid), (size, span)) in _cells)
        {
            float t = MathF.Log(1f + size) / logMax;
            if (t < 0.04f) continue;
            byte level = (byte)Math.Clamp((int)(t * 255f + 0.5f), 11, 255);

            float x0 = col * colW;
            float x1 = x0 + colW;
            int px0 = Math.Clamp((int)MathF.Floor((x0 - originX) * sx), 0, texW);
            int px1 = Math.Clamp((int)MathF.Ceiling((x1 - originX) * sx), px0, texW);
            if (px1 <= px0) continue;

            long top = bid ? price : price + span - 1;
            long bottom = bid ? price - span + 1 : price;
            float yTop = main.Y(series.TicksToPrice((series.RowOf(top) + 1) * step));
            float yBottom = main.Y(series.TicksToPrice(series.RowOf(bottom) * step));
            if (yBottom - yTop < 1f) yBottom = yTop + 1f;

            int py0 = Math.Clamp((int)MathF.Floor((yTop - originY) * sy), 0, texH);
            int py1 = Math.Clamp((int)MathF.Ceiling((yBottom - originY) * sy), py0, texH);
            if (py1 == py0 && py0 < texH) py1 = py0 + 1;
            if (py1 <= py0) continue;

            for (int py = py0; py < py1; py++)
            {
                int rowOff = py * texW;
                for (int px = px0; px < px1; px++)
                {
                    int off = rowOff + px;
                    if (level > _intensityBuffer[off]) _intensityBuffer[off] = level;
                }
            }
        }

        _cachedImage?.Dispose();
        int rgbaLen = intLen * 4;
        if (_pixelBuffer.Length < rgbaLen) _pixelBuffer = new byte[rgbaLen];
        float alphaBase = Math.Clamp(opacity * 2.55f, 10f, 255f);
        for (int i = 0; i < intLen; i++)
        {
            byte lv = _intensityBuffer[i];
            int p = i << 2;
            if (lv == 0)
            {
                _pixelBuffer[p] = 0;
                _pixelBuffer[p + 1] = 0;
                _pixelBuffer[p + 2] = 0;
                _pixelBuffer[p + 3] = 0;
                continue;
            }

            float t = lv / 255f;
            var (r, g, b) = ColorLut256[lv];
            int a = (int)(alphaBase * MathF.Min(1f, 0.25f + t));
            // premultiplicado BGRA8888
            _pixelBuffer[p] = (byte)(b * a / 255);
            _pixelBuffer[p + 1] = (byte)(g * a / 255);
            _pixelBuffer[p + 2] = (byte)(r * a / 255);
            _pixelBuffer[p + 3] = (byte)a;
        }

        var info = new SKImageInfo(texW, texH, SKColorType.Bgra8888, SKAlphaType.Premul);
        _cachedImage = SKImage.FromPixelCopy(info, _pixelBuffer.AsSpan(0, rgbaLen), texW * 4);

        _cachedKey = key;
        if (_cachedImage != null) DrawTexture(canvas, _cachedImage, main.Rect);
    }

    private static void DrawTexture(SKCanvas canvas, SKImage img, SKRect dest) =>
        canvas.DrawImage(img, dest);

    private static void Put(Dictionary<(int, long, bool), (float Size, int Span)> cells, int col, long price, bool bid, float size, int span)
    {
        var key = (col, price, bid);
        ref var cur = ref CollectionsMarshal.GetValueRefOrAddDefault(cells, key, out bool exists);
        if (!exists || size > cur.Size) cur = (size, span);
    }

    private static TimeSpan BarLength(ChartModel model, int bar)
    {
        if (model.Period.IsTimeBased) return model.Period.ApproxDuration;
        var s = model.Series;
        return bar > 0 ? s[bar].Time - s[bar - 1].Time : TimeSpan.FromMinutes(1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cachedImage?.Dispose();
        _cachedImage = null;
        _fill.Shader = null;
        _fill.Dispose();
    }
}
