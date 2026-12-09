using System.ComponentModel.DataAnnotations;

namespace TradingHub.Charting;

public enum ChartStyle
{
    [Display(Name = "Velas")] Candles,
    [Display(Name = "Barras OHLC")] Bars,
    [Display(Name = "Línea")] Line,
    [Display(Name = "Footprint (clusters)")] Footprint,
    [Display(Name = "Heikin Ashi")] HeikinAshi,
}

/// <summary>Cómo se colorean las celdas.</summary>
public enum ClusterColorScheme
{
    [Display(Name = "Proporcional al volumen")] VolumeProportion,
    [Display(Name = "Por delta")] Delta,
    [Display(Name = "Bid / Ask")] BidAsk,
    [Display(Name = "Mapa de calor")] Heatmap,
    [Display(Name = "Sólido")] Solid,
    [Display(Name = "Sin fondo")] None,
}

/// <summary>Configuración visual de un gráfico.</summary>
/// <summary>Trazo de la línea entre la entrada y la salida de una operación.</summary>
public enum TradeLineStyle
{
    [Display(Name = "Rayas")] Dashed,
    [Display(Name = "Continua")] Solid,
    [Display(Name = "Puntos")] Dotted,
}

public sealed class ChartSettings
{
    public ChartStyle Style { get; set; } = ChartStyle.Footprint;

    /// <summary>Cómo se arma cada vela del footprint (columnas elegidas por el usuario).</summary>
    public FootprintLayout Layout { get; set; } = FootprintLayout.Presets[0].Clone();

    /// <summary>Sombrear el área de valor (70%) de cada vela.</summary>
    public bool ShowValueArea { get; set; }

    public bool ShowGrid { get; set; } = true;
    public bool ShowSessionLines { get; set; } = true;

    /// <summary>Mapa de calor de liquidez (fotos del libro de órdenes) detrás de las velas.</summary>
    public bool ShowLiquidityHeatmap { get; set; }

    /// <summary>Opacidad del mapa de calor (0-100).</summary>
    public int HeatmapOpacity { get; set; } = 75;

    /// <summary>
    /// La rueda acerca y aleja el gráfico entero (tiempo y precio en la misma proporción, alrededor del mouse, como una
    /// imagen). Apagado: la rueda solo cambia el ancho de las velas y el precio se ajusta solo.
    /// </summary>
    public bool ZoomBothAxes { get; set; } = true;
    public bool ShowInfoPanel { get; set; } = true;

    /// <summary>Nombre del instrumento arriba a la izquierda del gráfico (ya está en la barra; por defecto no).</summary>
    public bool ShowLegendTitle { get; set; }

    /// <summary>
    /// Replay a ciegas: no se muestran el instrumento ni las fechas (el eje de tiempo cuenta días desde el inicio), para
    /// practicar sin saber qué mercado ni qué día es.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BlindReplay { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime BlindReplayStart { get; set; }

    /// <summary>Valores de la vela (Ap, Máx, Mín, Cie, Vol, Δ) en la leyenda.</summary>
    public bool ShowLegendValues { get; set; } = true;

    /// <summary>Nombres de los indicadores en el gráfico (la flechita de la leyenda los pliega, como en TradingView).</summary>
    public bool ShowIndicatorNames { get; set; } = true;
    public bool ShowLastPriceLine { get; set; } = true;

    /// <summary>Marcar las operaciones propias (ejecuciones y operaciones cerradas).</summary>
    public bool ShowTradeMarks { get; set; } = true;

    /// <summary>Ocultar todos los dibujos del gráfico (siguen guardados y sus alertas siguen andando).</summary>
    public bool HideDrawings { get; set; }

    /// <summary>Bloquear todos los dibujos: se pueden elegir, pero no mover ni estirar.</summary>
    public bool LockDrawings { get; set; }

    /// <summary>Grosor de la línea de la entrada a la salida de cada operación (las propias y las de las estrategias).</summary>
    public double TradeLineWidth { get; set; } = 1.5;

    public TradeLineStyle TradeLineStyle { get; set; } = TradeLineStyle.Dashed;

    /// <summary>Ticks por fila del footprint. 0 = automático.</summary>
    public int PriceStep { get; set; }

    /// <summary>Huso horario para mostrar las horas (null = el de la computadora).</summary>
    public string? TimeZoneId { get; set; }

    /// <summary>Colores propios de este gráfico (fondo, velas, ejes…), por nombre del color del tema. Null = los de siempre.</summary>
    public Dictionary<string, uint>? Colors { get; set; }

    private string? _cachedTzId;
    private TimeZoneInfo? _cachedTz;

    public TimeZoneInfo TimeZone
    {
        get
        {
            var id = TimeZoneId;
            if (string.IsNullOrEmpty(id)) return TimeZoneInfo.Local;
            if (_cachedTz != null && string.Equals(_cachedTzId, id, StringComparison.Ordinal)) return _cachedTz;
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
                _cachedTzId = id;
                _cachedTz = tz;
                return tz;
            }
            catch
            {
                _cachedTzId = id;
                _cachedTz = TimeZoneInfo.Local;
                return TimeZoneInfo.Local;
            }
        }
    }

    public ChartSettings Clone()
    {
        var c = (ChartSettings)MemberwiseClone();
        c.Layout = Layout.Clone();
        c.Colors = Colors == null ? null : new Dictionary<string, uint>(Colors);
        return c;
    }
}
