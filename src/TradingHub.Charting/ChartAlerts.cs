using System.ComponentModel.DataAnnotations;
using SkiaSharp;
using TradingHub.Indicators;
using TradingHub.Rendering.Context;

namespace TradingHub.Charting;

/// <summary>Condición de una alerta (como en TradingView).</summary>
public enum AlertCondition
{
    [Display(Name = "Cruza")] Crossing,
    [Display(Name = "Cruza hacia arriba")] CrossingUp,
    [Display(Name = "Cruza hacia abajo")] CrossingDown,
    [Display(Name = "Toca")] Touching,
    [Display(Name = "Mayor que")] GreaterThan,
    [Display(Name = "Menor que")] LessThan,
    [Display(Name = "Entra en el canal")] EnteringChannel,
    [Display(Name = "Sale del canal")] ExitingChannel,
    [Display(Name = "Dentro del canal")] InsideChannel,
    [Display(Name = "Fuera del canal")] OutsideChannel,
    [Display(Name = "Sube más de un % (en N velas)")] MovingUpPercent,
    [Display(Name = "Baja más de un % (en N velas)")] MovingDownPercent,
}

/// <summary>Cada cuánto puede dispararse.</summary>
public enum AlertFrequency
{
    [Display(Name = "Una sola vez")] Once,
    [Display(Name = "Una vez por vela")] OncePerBar,
    [Display(Name = "Una vez por vela, al cierre")] OncePerBarClose,
    [Display(Name = "Cada vez que se cumple")] EveryTime,
}

/// <summary>
/// Un lado de la condición: el precio de la vela (cierre, máximo, mínimo, apertura), una línea de un indicador del gráfico
/// (por ejemplo, el VWAP) o un valor fijo.
/// </summary>
public sealed class AlertOperand
{
    /// <summary>Indicador del gráfico: «tipo completo#n» (el n-ésimo de ese tipo). Null = el precio o un valor fijo.</summary>
    public string? Indicator { get; set; }

    /// <summary>Línea del indicador (Id de su serie), o del precio: close, high, low, open. Null con <see cref="Value"/> = valor fijo.</summary>
    public string? Series { get; set; }

    public decimal? Value { get; set; }

    /// <summary>Dibujo del gráfico (su Id): una línea, un rayo, un rectángulo o un canal; <see cref="Series"/> dice cuál de sus líneas.</summary>
    public string? Drawing { get; set; }

    /// <summary>Cómo se muestra (nombre del indicador y de la línea).</summary>
    public string Label { get; set; } = "";

    /// <summary>
    /// Una línea que dibujó el indicador (capturada del gráfico, sin que el indicador la declare): su forma, que se va
    /// poniendo al día cada vez que el indicador la vuelve a dibujar.
    /// </summary>
    public DrawnLine? Line { get; set; }

    [System.Text.Json.Serialization.JsonIgnore] internal int LineGeneration = -1;

    public static AlertOperand Price(string series = "close", string label = "Precio") => new() { Series = series, Label = label };

    public static AlertOperand Fixed(decimal value) => new() { Value = value, Label = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    public bool IsFixed => Indicator == null && Series == null && Drawing == null;

    /// <summary>El precio de la vela (cierre, máximo…), no una línea ni un valor.</summary>
    public bool IsPrice => Indicator == null && Drawing == null && Series != null;

    public AlertOperand Copy() => new() { Indicator = Indicator, Series = Series, Value = Value, Drawing = Drawing, Label = Label, Line = Line?.Clone() };
}

/// <summary>Alerta de un gráfico sobre el precio o las líneas de sus indicadores.</summary>
public sealed class ChartAlert
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public AlertOperand Left { get; set; } = AlertOperand.Price();
    public AlertCondition Condition { get; set; } = AlertCondition.Crossing;
    public AlertOperand Right { get; set; } = new();

    /// <summary>Borde de abajo del canal (para las condiciones de canal, <see cref="Right"/> es el de arriba).</summary>
    public AlertOperand? Lower { get; set; }

    public AlertFrequency Frequency { get; set; } = AlertFrequency.OncePerBar;

    /// <summary>«Sube / baja más de un %»: en cuántas velas (1 = desde la anterior).</summary>
    public int Bars { get; set; } = 1;
    public string Message { get; set; } = "";
    public bool Active { get; set; } = true;
    public DateTime? ExpiresUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    // estado de la evaluación (no se guarda)
    internal long FiredBar = long.MinValue;
    internal bool? LastState;
    internal long ClosedBar = long.MinValue;

    public static bool IsChannel(AlertCondition c) => c is AlertCondition.EnteringChannel or AlertCondition.ExitingChannel or AlertCondition.InsideChannel or AlertCondition.OutsideChannel;

    public static bool IsPercent(AlertCondition c) => c is AlertCondition.MovingUpPercent or AlertCondition.MovingDownPercent;

    /// <summary>Si la alerta usa un dibujo (para borrarla con él).</summary>
    public bool Uses(string drawingId) => Left.Drawing == drawingId || Right.Drawing == drawingId || Lower?.Drawing == drawingId;

    public string Describe()
    {
        string cond = Condition switch
        {
            AlertCondition.Crossing => "cruza",
            AlertCondition.CrossingUp => "cruza hacia arriba",
            AlertCondition.CrossingDown => "cruza hacia abajo",
            AlertCondition.Touching => "toca",
            AlertCondition.MovingUpPercent => "sube más de",
            AlertCondition.MovingDownPercent => "baja más de",
            AlertCondition.GreaterThan => "mayor que",
            AlertCondition.LessThan => "menor que",
            AlertCondition.EnteringChannel => "entra en el canal",
            AlertCondition.ExitingChannel => "sale del canal",
            AlertCondition.InsideChannel => "dentro del canal",
            _ => "fuera del canal",
        };
        if (IsPercent(Condition)) return $"{Left.Label} {cond} {Right.Label} % en {Math.Max(1, Bars)} vela{(Bars > 1 ? "s" : "")}";
        return IsChannel(Condition) ? $"{Left.Label} {cond} {Lower?.Label} – {Right.Label}" : $"{Left.Label} {cond} {Right.Label}";
    }
}

/// <summary>Evaluación de las alertas de un gráfico (en el hilo de la interfaz, con cada actualización).</summary>
public static class ChartAlertEngine
{
    /// <summary>Clave de un indicador del gráfico (tipo y cuál de los de ese tipo es).</summary>
    public static string KeyOf(ChartModel model, IndicatorSlot slot)
    {
        var t = slot.Indicator.GetType().FullName!;
        int n = 0;
        foreach (var s in model.Indicators)
        {
            if (ReferenceEquals(s, slot)) break;
            if (s.Indicator.GetType().FullName == t) n++;
        }

        return t + "#" + n;
    }

    public static IndicatorSlot? SlotOf(ChartModel model, string key)
    {
        int hash = key.LastIndexOf('#');
        string t = hash > 0 ? key[..hash] : key;
        int n = hash > 0 && int.TryParse(key[(hash + 1)..], out var k) ? k : 0;
        foreach (var s in model.Indicators)
        {
            var type = s.Indicator.GetType();
            var name = type.FullName;
            // un indicador editado reemplaza al original con otro tipo: cuenta como el mismo
            var replaced = Indicator.ReplacedIndicatorOf(type);
            if (name != t && replaced != t) continue;
            if (n-- == 0) return s;
        }

        return null;
    }

    /// <summary>Asegura que las líneas dibujadas por indicadores custom del panel de precio estén capturadas bajo demanda.</summary>
    internal static void EnsureDrawnLinesCaptured(ChartModel model)
    {
        var layout = model.LastLayout;
        if (layout == null) return;
        var panel = layout.Main;
        long ver = model.StaticRenderVersion;
        bool needed = false;
        for (int i = 0; i < model.Indicators.Count; i++)
        {
            var s = model.Indicators[i];
            if (s.Panel == null && s.Visible && s.Indicator.EnableCustomDrawing && s.Indicator.SubscribedLayouts != DrawingLayouts.None && s.CapturedStaticVersion != ver)
            {
                needed = true;
                break;
            }
        }

        if (!needed) return;
        using var rec = new SKPictureRecorder();
        var dummy = rec.BeginRecording(layout.Bounds);
        var clipRect = new SKRect(panel.Rect.Left, panel.Rect.Top, layout.PriceAxis.Right, panel.Rect.Bottom);
        using var ctx = new RenderContext(dummy, new System.Drawing.Rectangle(0, 0, (int)layout.Bounds.Width, (int)layout.Bounds.Height));
        foreach (var slot in model.Indicators)
        {
            var ind = slot.Indicator;
            if (slot.Panel != null || !slot.Visible || !ind.EnableCustomDrawing || ind.SubscribedLayouts == DrawingLayouts.None) continue;
            if (slot.CapturedStaticVersion == ver) continue;
            var capture = new DrawnLineCapture(model, layout, panel);
            dummy.Save();
            dummy.ClipRect(clipRect);
            ctx.Reset(dummy, new System.Drawing.Rectangle(0, 0, (int)layout.Bounds.Width, (int)layout.Bounds.Height));
            ctx.LineRecorder = capture.Line;
            ctx.TextRecorder = capture.Text;
            panel.YRecorder = capture.Convert;
            try
            {
                if ((ind.SubscribedLayouts & DrawingLayouts.Historical) != 0) ind.HostRender(ctx, DrawingLayouts.Historical);
                if ((ind.SubscribedLayouts & DrawingLayouts.LatestBar) != 0) ind.HostRender(ctx, DrawingLayouts.LatestBar);
                if ((ind.SubscribedLayouts & DrawingLayouts.Final) != 0) ind.HostRender(ctx, DrawingLayouts.Final);
                ctx.ResetClip();
                slot.DrawnLines = capture.Finish();
                slot.DrawnGeneration++;
                slot.CapturedStaticVersion = ver;
            }
            catch
            {
                slot.DrawnLines = Array.Empty<DrawnLine>();
                slot.CapturedStaticVersion = ver;
            }
            finally
            {
                ctx.LineRecorder = null;
                ctx.TextRecorder = null;
                panel.YRecorder = null;
                dummy.Restore();
            }
        }
    }

    /// <summary>Las líneas de los indicadores del gráfico que se pueden alertar: (operando, nombre).</summary>
    public static List<AlertOperand> Lines(ChartModel model)
    {
        EnsureDrawnLinesCaptured(model);
        var res = new List<AlertOperand>();
        foreach (var slot in model.Indicators)
        {
            string key = KeyOf(model, slot);
            foreach (var s in slot.Indicator.DataSeries)
            {
                if (s is not ValueDataSeries v || v.IsHidden || v.VisualType == VisualMode.Hide) continue;
                res.Add(new AlertOperand { Indicator = key, Series = s.Id, Label = $"{slot.Indicator.Name} · {s.Name}" });
            }

            // las líneas horizontales que el indicador dibuja a mano (POC vírgenes, niveles clave, cierres de VWAP…)
            var levels = Levels(slot);
            foreach (var l in levels)
                res.Add(new AlertOperand { Indicator = key, Series = LevelPrefix + l.Id, Label = $"{slot.Indicator.Name} · {l.Name}" });

            // y todas las demás líneas que dibujó (capturadas del gráfico): las que siguen vivas a la derecha, sin repetir
            // las que ya declaró como nivel
            int last = model.Series.Count - 1;
            // lo mismo a la vista: un par de píxeles (una línea a la altura del borde de su fila y no del precio)
            double perPx = model.LastLayout is { } ll ? ll.Main.Range / Math.Max(1, ll.Main.Rect.Height) : 0;
            decimal near = Math.Max(Math.Max(model.Series.RowSize, model.Instrument.TickSize), (decimal)Math.Min(perPx * 2.5, 1e12));
            var alive = levels.Where(l => l.ToBar >= last).Select(l => l.Price).ToList();
            int n = 0;
            foreach (var d in slot.DrawnLines)
            {
                if (!d.Right || alive.Any(p => Math.Abs(p - d.LastPrice) <= near)) continue;
                if (res.Any(o => o.Indicator == key && o.Line != null && o.Series == d.Key(model.Series))) continue;
                res.Add(OperandOf(model, slot, key, d));
                if (++n >= 80) break;
            }
        }

        return res;
    }

    /// <summary>Las líneas capturadas se identifican con este prefijo en <see cref="AlertOperand.Series"/>.</summary>
    public const string DrawnPrefix = "drawn:";

    private static AlertOperand OperandOf(ChartModel model, IndicatorSlot slot, string key, DrawnLine d)
    {
        string name = d.Text.Length > 0 ? d.Text : TradingHub.Rendering.UiText.Tr("línea");
        string price = model.Instrument.FormatPrice(d.LastPrice);
        string label = name.Contains(price, StringComparison.Ordinal) ? $"{slot.Indicator.Name} · {name}" : $"{slot.Indicator.Name} · {name} {price}";
        return new AlertOperand { Indicator = key, Series = d.Key(model.Series), Label = label, Line = d.Snapshot(model.Series) };
    }

    /// <summary>Dónde está ahora en pantalla una línea capturada (la de la última captura si sigue, si no, su copia).</summary>
    public static System.Drawing.PointF[] PixelsOf(ChartModel model, ChartLayout layout, AlertOperand op)
    {
        if (op.Line is not { } line) return Array.Empty<System.Drawing.PointF>();
        if (op.Indicator != null && SlotOf(model, op.Indicator) is { } slot && DrawnLine.Match(model.Series, line, slot.DrawnLines) is { Pixels: { } px }) return px;
        var main = layout.Main;
        var bars = line.BarsIn(model.Series);
        var pts = new System.Drawing.PointF[bars.Length];
        for (int i = 0; i < bars.Length; i++)
            pts[i] = new System.Drawing.PointF(layout.CenterX(bars[i]), ((IChartContainer)main).GetYByPrice(line.Prices[i], false));
        return pts;
    }

    /// <summary>Las series que son niveles dibujados a mano por el indicador (no una serie de datos).</summary>
    public const string LevelPrefix = "level:";

    private static List<IndicatorLevel> Levels(IndicatorSlot slot)
    {
        try
        {
            return slot.Indicator.GetAlertLevels().ToList();
        }
        catch (Exception)
        {
            return new List<IndicatorLevel>(); // un indicador propio con un error no deja sin alertas al resto
        }
    }

    /// <summary>Las líneas de los dibujos del gráfico que se pueden alertar (líneas, rayos, rectángulos, canales, Fibonacci).</summary>
    public static List<AlertOperand> DrawingLines(ChartModel model)
    {
        var res = new List<AlertOperand>();
        var count = new Dictionary<Drawings.DrawingKind, int>();
        foreach (var d in model.Drawings)
        {
            var parts = d.AlertParts();
            if (parts.Count == 0) continue;
            int n = count[d.Kind] = (count.TryGetValue(d.Kind, out var c) ? c : 0) + 1;
            string name = (d.Text is { Length: > 0 } t && t != "alerta" ? t : Drawings.ChartDrawing.KindName(d.Kind) + (n > 1 ? " " + n : ""));
            foreach (var (part, partName) in parts)
                res.Add(new AlertOperand { Drawing = d.Id.ToString("N"), Series = part, Label = parts.Count > 1 ? $"{name} · {partName}" : name });
        }

        return res;
    }

    /// <summary>Las líneas de un dibujo como operandos (arriba primero en los canales).</summary>
    public static List<AlertOperand> DrawingLines(ChartModel model, Drawings.ChartDrawing d) =>
        DrawingLines(model).Where(o => o.Drawing == d.Id.ToString("N")).ToList();

    /// <summary>La línea de indicador más cercana al punto (x, y) del gráfico, a menos de <paramref name="tolerance"/> píxeles.</summary>
    public static AlertOperand? LineAt(ChartModel model, float x, float y, float tolerance = 7)
    {
        EnsureDrawnLinesCaptured(model);
        var layout = model.LastLayout;
        var panel = layout?.PanelAt(y);
        if (layout == null || panel == null) return null;
        int bar = Math.Clamp(layout.BarAt(x), 0, Math.Max(0, model.Series.Count - 1));
        AlertOperand? best = null;
        float bestD = tolerance;
        foreach (var slot in model.Indicators)
        {
            if (!slot.Visible) continue;
            bool here = panel.IsPrice ? slot.Panel == null : ReferenceEquals(slot.Panel, panel.SubPanel);
            if (!here) continue;
            string key = KeyOf(model, slot);
            foreach (var s in slot.Indicator.DataSeries)
            {
                if (s is not ValueDataSeries v || v.IsHidden || v.VisualType == VisualMode.Hide) continue;
                decimal val = v[bar];
                if (val == 0 && !v.ShowZeroValue) continue;
                float d = Math.Abs(panel.Y(val) - y);
                if (d > bestD) continue;
                bestD = d;
                best = new AlertOperand { Indicator = key, Series = s.Id, Label = $"{slot.Indicator.Name} · {s.Name}" };
            }

            if (!panel.IsPrice) continue;
            // cualquier otra línea que dibujó (capturada del gráfico); a igual distancia ganan las series y los niveles
            foreach (var d in slot.DrawnLines)
            {
                if (d.Pixels is not { } px) continue;
                float dd = DrawnLineCapture.Distance(px, x, y) + 1.5f;
                if (dd > bestD) continue;
                bestD = dd;
                best = OperandOf(model, slot, key, d);
            }

            // a la derecha de la última vela también: los niveles siguen hacia la derecha
            double exact = layout.BarAtExact(x);
            foreach (var l in Levels(slot))
            {
                if (exact < l.FromBar - 0.5 || (l.ToBar != int.MaxValue && exact > l.ToBar + 1)) continue;
                // donde la dibuja el indicador: un precio de nivel va al centro visual de su fila (GetYByPrice), no a Y(precio)
                float ly = ((TradingHub.Indicators.IChartContainer)panel).GetYByPrice(l.Price, false);
                float d = Math.Min(Math.Abs(ly - y), Math.Abs(panel.Y(l.Price) - y));
                if (d > bestD) continue;
                bestD = d;
                best = new AlertOperand { Indicator = key, Series = LevelPrefix + l.Id, Label = $"{slot.Indicator.Name} · {l.Name}" };
            }
        }

        return best;
    }

    /// <summary>El nivel dibujado a mano de un operando («level:…»), o null si no es uno o ya no está.</summary>
    public static IndicatorLevel? LevelOf(ChartModel model, AlertOperand op)
    {
        if (op.Indicator == null || op.Series is not { } ser || !ser.StartsWith(LevelPrefix, StringComparison.Ordinal)) return null;
        var slot = SlotOf(model, op.Indicator);
        if (slot == null) return null;
        string id = ser[LevelPrefix.Length..];
        foreach (var l in Levels(slot))
            if (l.Id == id) return l;
        return null;
    }

    public static bool TryValue(ChartModel model, AlertOperand op, int bar, out decimal value)
    {
        value = 0;
        if (op.IsFixed)
        {
            value = op.Value ?? 0;
            return op.Value != null;
        }

        if (bar < 0 || bar >= model.Series.Count) return false;
        if (op.Drawing != null)
        {
            var d = model.Drawings.FirstOrDefault(x => x.Id.ToString("N") == op.Drawing);
            if (d is { Kind: Drawings.DrawingKind.AnchoredVwap })
            {
                // el VWAP anclado sale de las operaciones (el mismo cálculo que lo dibuja)
                var (first, bars) = d.Calc.AnchoredVwap(model.Data.Trades, model.Series, d.Points[0].Time);
                int k = bar - first;
                if (k < 0 || k >= bars.Count || float.IsNaN(bars[k].Vwap)) return false;
                var (vw, sd) = bars[k];
                double m = op.Series switch { "u1" => d.Band1, "d1" => -d.Band1, "u2" => d.Band2, "d2" => -d.Band2, _ => 0 };
                value = (decimal)(vw + sd * m);
                return true;
            }

            if (d?.ValueAt(model.Series, bar, op.Series ?? "line") is not { } v || double.IsNaN(v) || double.IsInfinity(v)) return false;
            value = (decimal)Math.Clamp(v, -7.9e27, 7.9e27);
            return true;
        }

        if (op.Indicator == null)
        {
            var c = model.Series[bar];
            value = model.Instrument.FromTicks(op.Series switch
            {
                "high" => c.HighTicks,
                "low" => c.LowTicks,
                "open" => c.OpenTicks,
                _ => c.CloseTicks,
            });
            return true;
        }

        var slot = SlotOf(model, op.Indicator);
        if (op.Line is { } drawn)
        {
            if (slot == null) return false; // se quitó el indicador
            if (slot.DrawnGeneration != op.LineGeneration)
            {
                // el indicador la volvió a dibujar: se sigue (un nivel en formación se mueve, una línea viva se alarga). Una
                // captura que empieza fuera de la vista no reemplaza a una completa
                op.LineGeneration = slot.DrawnGeneration;
                if (slot.DrawnLines.Count > 0 && DrawnLine.Match(model.Series, drawn, slot.DrawnLines) is { } now && (!now.CutLeft || drawn.CutLeft))
                    op.Line = drawn = now.Snapshot(model.Series);
            }

            if (drawn.ValueAt(model.Series, bar) is not { } dv) return false;
            value = dv;
            return true;
        }

        if (slot != null && op.Series is { } ser && ser.StartsWith(LevelPrefix, StringComparison.Ordinal))
        {
            string id = ser[LevelPrefix.Length..];
            foreach (var l in Levels(slot))
            {
                if (l.Id != id) continue;
                if (bar < l.FromBar || bar > l.ToBar) return false;
                value = l.Price;
                return true;
            }

            return false; // el nivel ya no está (por ejemplo, un POC virgen que se tocó)
        }

        if (slot?.Indicator.DataSeries.FindById(op.Series ?? "") is not ValueDataSeries s) return false;
        value = s[bar];
        return value != 0 || s.ShowZeroValue;
    }

    /// <summary>La condición en la vela <paramref name="bar"/> (null = falta algún valor).</summary>
    public static bool? Check(ChartModel model, ChartAlert a, int bar)
    {
        if (ChartAlert.IsPercent(a.Condition))
        {
            int back = Math.Max(1, a.Bars);
            if (!TryValue(model, a.Left, bar, out var now) || !TryValue(model, a.Left, bar - back, out var then) || then == 0) return null;
            decimal pct = a.Right.Value ?? 0;
            decimal change = (now - then) / Math.Abs(then) * 100m;
            return a.Condition == AlertCondition.MovingUpPercent ? change >= pct : change <= -pct;
        }

        if (!TryValue(model, a.Left, bar, out var x0) || !TryValue(model, a.Right, bar, out var r0)) return null;
        bool has1 = TryValue(model, a.Left, bar - 1, out var x1) & TryValue(model, a.Right, bar - 1, out var r1);
        decimal l0 = 0, l1 = 0;
        if (ChartAlert.IsChannel(a.Condition))
        {
            if (a.Lower == null || !TryValue(model, a.Lower, bar, out l0)) return null;
            has1 &= TryValue(model, a.Lower, bar - 1, out l1);
            if (l0 > r0) (l0, r0) = (r0, l0);
            if (l1 > r1) (l1, r1) = (r1, l1);
        }

        bool inside0 = x0 >= l0 && x0 <= r0, inside1 = x1 >= l1 && x1 <= r1;
        return a.Condition switch
        {
            AlertCondition.Crossing => has1 && ((x1 <= r1 && x0 > r0) || (x1 >= r1 && x0 < r0)),
            AlertCondition.CrossingUp => has1 && x1 <= r1 && x0 > r0,
            AlertCondition.CrossingDown => has1 && x1 >= r1 && x0 < r0,
            AlertCondition.Touching => Touches(model, a, bar, x0, r0, has1, x1, r1),
            AlertCondition.GreaterThan => x0 > r0,
            AlertCondition.LessThan => x0 < r0,
            AlertCondition.EnteringChannel => has1 && !inside1 && inside0,
            AlertCondition.ExitingChannel => has1 && inside1 && !inside0,
            AlertCondition.InsideChannel => inside0,
            _ => !inside0,
        };
    }

    /// <summary>
    /// «Toca»: con el precio, la vela llega a la línea (el mínimo está debajo y el máximo encima); con una línea de un
    /// indicador, la alcanza o la cruza.
    /// </summary>
    private static bool Touches(ChartModel model, ChartAlert a, int bar, decimal x0, decimal r0, bool has1, decimal x1, decimal r1)
    {
        if (a.Left.IsPrice)
        {
            var c = model.Series[bar];
            decimal hi = model.Instrument.FromTicks(c.HighTicks), lo = model.Instrument.FromTicks(c.LowTicks);
            return lo <= r0 && hi >= r0;
        }

        return x0 == r0 || (has1 && (x1 - r1) * (x0 - r0) <= 0);
    }

    /// <summary>Revisa las alertas activas y devuelve las que se disparan ahora (las «una sola vez» quedan apagadas).</summary>
    public static List<ChartAlert> Evaluate(ChartModel model, DateTime nowUtc)
    {
        var fired = new List<ChartAlert>();
        int n = model.Series.Count;
        if (n < 2) return fired;
        foreach (var a in model.Alerts)
        {
            if (!a.Active) continue;
            if (a.ExpiresUtc is { } exp && nowUtc > exp)
            {
                a.Active = false;
                continue;
            }

            bool onClose = a.Frequency == AlertFrequency.OncePerBarClose;
            int bar = onClose ? n - 2 : n - 1;
            long barKey = model.Series[bar].Time.Ticks;
            if (onClose && a.ClosedBar == barKey) continue; // cada vela cerrada se mira una vez
            var state = Check(model, a, bar);
            if (state == null) continue;
            if (onClose) a.ClosedBar = barKey;
            bool was = a.LastState == true;
            a.LastState = state;
            if (state != true) continue;
            bool fire = a.Frequency switch
            {
                AlertFrequency.Once => true,
                AlertFrequency.OncePerBar => a.FiredBar != barKey,
                AlertFrequency.OncePerBarClose => true,
                _ => !was,
            };
            if (!fire) continue;
            a.FiredBar = barKey;
            if (a.Frequency == AlertFrequency.Once) a.Active = false;
            fired.Add(a);
        }

        return fired;
    }
}
