using Avalonia;
using Avalonia.Input;
using SkiaSharp;
using TradingHub.Charting;
using TradingHub.Charting.Rendering;
using TradingHub.Rendering;

namespace TradingHub.App.Controls;

/// <summary>Control de gráfico: dibuja un <see cref="ChartModel"/> y traduce el mouse/teclado al controlador.</summary>
public sealed class ChartView : SkiaView
{
    private static readonly Cursor CursorSizeNS = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorSizeWE = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorSizeAll = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorHand = new(StandardCursorType.Hand);
    private static readonly Cursor CursorArrow = new(StandardCursorType.Arrow);
    private static readonly Cursor CursorIBeam = new(StandardCursorType.Ibeam);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);

    private readonly ChartRenderer _renderer = new();
    private readonly ChartRenderState _state = new();
    private ChartModel? _model;
    private ChartController? _controller;
    private StdCursor _lastCursor = StdCursor.None;
    private double _lastMoveX = double.NaN, _lastMoveY = double.NaN;

    /// <summary>Libera los recursos nativos Skia del renderer (llamar solo al cerrar definitivamente la pestaña).</summary>
    public void DisposeRenderer()
    {
        _inkTimer?.Stop();
        _renderer.Dispose();
    }

    public ChartModel? Model
    {
        get => _model;
        set
        {
            if (ReferenceEquals(_model, value)) return;
            _model = value;
            _lastMoveX = double.NaN;
            _lastMoveY = double.NaN;
            _controller = value != null ? new ChartController(value, _state) : null;
            if (_controller != null) _controller.ToolFinished += () => ToolFinished?.Invoke();
            if (_controller != null) _controller.DrawingsChanged += () => DrawingsChanged?.Invoke();
            if (_controller != null) _controller.OrderDragged += (o, p) => OrderDragged?.Invoke(o, p);
            if (_controller != null) _controller.BracketDropped += (d, p) => BracketDropped?.Invoke(d, p);
            if (_controller != null) _controller.QuickOrderRequested += (px, x, y) => QuickOrderRequested?.Invoke(px, new Point(x, y));
            if (_controller != null) _controller.DirectOrderRequested += (t, d, px) => DirectOrderRequested?.Invoke(t, d, px);
            if (_controller != null) _controller.OrderCancelRequested += o => OrderCancelRequested?.Invoke(o);
            if (_controller != null) _controller.OrderEditRequested += o => OrderEditRequested?.Invoke(o);
            if (_controller != null) _controller.PendingBracketRemoveRequested += (pb, i) => PendingBracketRemoveRequested?.Invoke(pb, i);
            if (_controller != null) _controller.PositionActionRequested += a => PositionActionRequested?.Invoke(a);
            if (_controller != null) _controller.PositionDrawingOrderRequested += d => PositionDrawingOrderRequested?.Invoke(d);
            if (_controller != null) _controller.RiskPositionDropRequested += (m, px, tm) => RiskPositionDropRequested?.Invoke(m, px, tm);
            if (_controller != null) _controller.OrderModeChanged += m => OrderModeChanged?.Invoke(m);
            if (_controller != null) _controller.DrawingDoubleClicked += d => DrawingDoubleClicked?.Invoke(d);
            if (_controller != null) _controller.DrawingDefaults = k => DrawingDefaults?.Invoke(k);
            if (_controller != null)
            {
                _controller.Magnet = _magnet;
                _controller.StickyTool = _sticky;
                _controller.InkGestures = _ink;
                _controller.InkFinished += r => InkFinished?.Invoke(r);
                _controller.DrawingSelected += d => DrawingSelected?.Invoke(d);
            }

            if (_controller != null) _controller.IndicatorsChanged += () => IndicatorsChanged?.Invoke();
            if (_controller != null) _controller.IndicatorSettingsRequested += slot => IndicatorSettingsRequested?.Invoke(slot);
            if (_controller != null) _controller.StrategySettingsRequested += st => StrategySettingsRequested?.Invoke(st);
            if (_controller != null) _controller.StrategyRemoveRequested += st => StrategyRemoveRequested?.Invoke(st);
            if (_controller != null) _controller.TimeZoneRequested += () => TimeZoneRequested?.Invoke();
            InvalidateVisual();
        }
    }

    public ChartController? Controller => _controller;

    private TradingHub.Charting.MagnetMode _magnet;
    private bool _sticky, _ink;
    private Avalonia.Threading.DispatcherTimer? _inkTimer;

    /// <summary>Dibujar con un gesto (mantener apretado y trazar).</summary>
    public bool InkGestures
    {
        get => _ink;
        set
        {
            _ink = value;
            if (_controller != null) _controller.InkGestures = value;
        }
    }

    /// <summary>Terminó un gesto (el dibujo que dejó o lo que borró).</summary>
    public event Action<TradingHub.Charting.Drawings.InkResult>? InkFinished;

    /// <summary>Se eligió un dibujo con un clic.</summary>
    public event Action<TradingHub.Charting.Drawings.ChartDrawing>? DrawingSelected;

    /// <summary>Mientras se mantiene apretado, el anillo se llena y a tiempo empieza el gesto.</summary>
    private void StartInkTimer()
    {
        if (_controller?.InkPending != true) return;
        _inkTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(16), Avalonia.Threading.DispatcherPriority.Input, (_, _) =>
        {
            if (_controller == null || !_controller.InkPending)
            {
                _inkTimer?.Stop();
                _controller?.InkTick();
                InvalidateVisual();
                return;
            }

            if (_controller.InkTick())
            {
                UpdateCursor();
                InvalidateVisual();
            }
        });
        _inkTimer.Start();
    }

    /// <summary>Imán de los dibujos (también para los gráficos que se arman después).</summary>
    public TradingHub.Charting.MagnetMode Magnet
    {
        get => _magnet;
        set
        {
            _magnet = value;
            if (_controller != null) _controller.Magnet = value;
        }
    }

    /// <summary>Seguir dibujando: la herramienta queda activa después de cada dibujo.</summary>
    public bool StickyTool
    {
        get => _sticky;
        set
        {
            _sticky = value;
            if (_controller != null) _controller.StickyTool = value;
        }
    }

    public event Action? ToolFinished;
    public event Action? DrawingsChanged;

    /// <summary>Orden propia arrastrada a un nuevo precio.</summary>
    public event Action<TradingHub.Trading.Order, decimal>? OrderDragged;

    /// <summary>Stop/objetivo soltado (desde la posición o una orden pendiente).</summary>
    public event Action<BracketDrag, decimal>? BracketDropped;

    /// <summary>Clic en el botón «+» junto al eje de precios.</summary>
    public event Action<decimal, Point>? QuickOrderRequested;

    /// <summary>Orden directa sobre el gráfico (clic directo o Alt+clic).</summary>
    public event Action<TradingHub.Trading.OrderTypes, TradingHub.Trading.OrderDirections, decimal>? DirectOrderRequested;

    /// <summary>Cancelar una orden desde su botón × en el gráfico.</summary>
    public event Action<TradingHub.Trading.Order>? OrderCancelRequested;

    /// <summary>Editar precio/cantidad de una orden (doble clic en su etiqueta).</summary>
    public event Action<TradingHub.Trading.Order>? OrderEditRequested;

    /// <summary>Quitar un stop/objetivo pendiente adjunto desde su botón ×.</summary>
    public event Action<TradingHub.Trading.PendingBracket, int>? PendingBracketRemoveRequested;

    /// <summary>Acción rápida sobre la posición abierta (× cerrar, BE breakeven, ⇄ revertir).</summary>
    public event Action<ChartPillAction>? PositionActionRequested;

    /// <summary>Ejecutar una orden desde el botón «Orden» de un dibujo de Posición larga/corta.</summary>
    public event Action<TradingHub.Charting.Drawings.ChartDrawing>? PositionDrawingOrderRequested;

    /// <summary>Colocar una caja de posición por riesgo en el precio clickeado.</summary>
    public event Action<ChartOrderMode, decimal, DateTime>? RiskPositionDropRequested;

    /// <summary>Cambió el modo de orden directa del gráfico.</summary>
    public event Action<ChartOrderMode>? OrderModeChanged;

    /// <summary>Pedido de menú contextual (clic derecho) con la posición.</summary>
    public event Action<ChartView, Point>? MenuRequested;

    /// <summary>La cruz del cursor se movió (instante y precio bajo el mouse; null al salir del gráfico).</summary>
    public event Action<DateTime?, double?>? CrosshairMoved;

    /// <summary>Doble clic sobre un dibujo (abre su panel de configuración).</summary>
    public event Action<TradingHub.Charting.Drawings.ChartDrawing>? DrawingDoubleClicked;

    /// <summary>Se ocultó, mostró o quitó un indicador desde la leyenda.</summary>
    public event Action? IndicatorsChanged;

    /// <summary>Clic en la hora de la esquina del eje de tiempo.</summary>
    public event Action? TimeZoneRequested;

    /// <summary>Un carácter tecleado sobre el gráfico sin modificadores (entrada rápida de símbolo / período).</summary>
    public event Action<string>? Typed;

    /// <summary>Ajustes de un indicador pedidos desde la leyenda.</summary>
    public event Action<IndicatorSlot>? IndicatorSettingsRequested;

    /// <summary>Configurar o quitar una estrategia del gráfico (desde la leyenda).</summary>
    public event Action<StrategyOverlay>? StrategySettingsRequested;

    public event Action<StrategyOverlay>? StrategyRemoveRequested;

    /// <summary>Estilo por defecto de cada tipo de dibujo.</summary>
    public Func<TradingHub.Charting.Drawings.DrawingKind, TradingHub.Charting.Drawings.ChartDrawing?>? DrawingDefaults { get; set; }

    /// <summary>Muestra la cruz de otro gráfico vinculado (instante y, si es el mismo instrumento, precio).</summary>
    public void SetLinkedCrosshair(DateTime? time, double? price)
    {
        if (_state.LinkedTime == time && _state.LinkedPrice == price) return;
        _state.LinkedTime = time;
        _state.LinkedPrice = price;
        InvalidateVisual();
    }

    private void RaiseCrosshair(Point p)
    {
        if (CrosshairMoved == null || _model?.LastLayout is not { } l) return;
        if (!l.Plot.Contains((float)p.X, (float)p.Y) || _model.Series.Count == 0)
        {
            CrosshairMoved(null, null);
            return;
        }

        var time = TradingHub.Charting.Drawings.ChartDrawing.TimeAt(l, _model.Series, (float)p.X);
        double? price = l.PanelAt((float)p.Y)?.IsPrice == true ? l.Main.ValueAt((float)p.Y) : null;
        CrosshairMoved(time, price);
    }

    protected override void Draw(SKCanvas canvas, float width, float height)
    {
        if (_model == null)
        {
            canvas.Clear(new SKColor(6, 10, 20));
            return;
        }

        _renderer.Render(canvas, _model, width, height, _state);
    }

    private static InputModifiers Mods(KeyModifiers k)
    {
        var m = InputModifiers.None;
        if (k.HasFlag(KeyModifiers.Shift)) m |= InputModifiers.Shift;
        if (k.HasFlag(KeyModifiers.Control)) m |= InputModifiers.Control;
        if (k.HasFlag(KeyModifiers.Alt)) m |= InputModifiers.Alt;
        if (k.HasFlag(KeyModifiers.Meta)) m |= InputModifiers.Command;
        return m;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (_controller == null) return;
        var p = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var mods = Mods(e.KeyModifiers);
        if (props.IsRightButtonPressed)
        {
            MenuRequested?.Invoke(this, p);
            e.Handled = true;
            return;
        }

        if (_controller.TryCompletePending((float)p.X, (float)p.Y, mods, e.ClickCount))
        {
            InvalidateVisual();
            return;
        }

        var button = props.IsMiddleButtonPressed ? PointerButton.Middle : PointerButton.Left;
        _controller.MouseDown((float)p.X, (float)p.Y, button, e.ClickCount, mods);
        e.Pointer.Capture(this);
        StartInkTimer();
        UpdateCursor();
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_controller == null) return;
        var p = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        bool pressed = props.IsLeftButtonPressed || props.IsMiddleButtonPressed || props.IsRightButtonPressed;
        if (!pressed && !_controller.HasPending &&
            !double.IsNaN(_lastMoveX) && Math.Abs(p.X - _lastMoveX) < 0.5 && Math.Abs(p.Y - _lastMoveY) < 0.5)
            return;
        _lastMoveX = p.X;
        _lastMoveY = p.Y;
        var mods = Mods(e.KeyModifiers);
        if (_controller.HasPending) _controller.HoverPending((float)p.X, (float)p.Y, mods);
        _controller.MouseMove((float)p.X, (float)p.Y, mods);
        UpdateCursor();
        InvalidateVisual();
        RaiseCrosshair(p);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_controller == null) return;
        var p = e.GetPosition(this);
        _controller.MouseUp((float)p.X, (float)p.Y, e.InitialPressMouseButton == MouseButton.Right ? PointerButton.Right : PointerButton.Left, Mods(e.KeyModifiers));
        _inkTimer?.Stop();
        e.Pointer.Capture(null);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_controller == null) return;
        var p = e.GetPosition(this);
        _controller.Wheel((float)p.X, (float)p.Y, (float)e.Delta.X, (float)e.Delta.Y, Mods(e.KeyModifiers));
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _lastMoveX = double.NaN;
        _lastMoveY = double.NaN;
        _controller?.Leave();
        InvalidateVisual();
        CrosshairMoved?.Invoke(null, null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_controller == null) return;
        var mods = Mods(e.KeyModifiers);
        if (e.Key is Key.LeftAlt or Key.RightAlt) mods |= InputModifiers.Alt;
        if (e.Key is Key.LeftShift or Key.RightShift) mods |= InputModifiers.Shift;
        _controller.UpdateModifiers(mods);
        // Alt+R: restablecer la vista, como en TradingView
        if (e.Key == Key.R && e.KeyModifiers == KeyModifiers.Alt && _model != null)
        {
            _model.ResetView();
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (_controller.ForwardKey(e) || _controller.KeyDown(e.Key.ToString(), mods))
        {
            e.Handled = true;
            InvalidateVisual();
        }
        else if (e.Key is Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)
        {
            InvalidateVisual();
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_controller == null) return;
        var mods = Mods(e.KeyModifiers);
        if (e.Key is Key.LeftAlt or Key.RightAlt) mods &= ~InputModifiers.Alt;
        if (e.Key is Key.LeftShift or Key.RightShift) mods &= ~InputModifiers.Shift;
        _controller.UpdateModifiers(mods);
        if (e.Key is Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)
            InvalidateVisual();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || _model == null || string.IsNullOrEmpty(e.Text)) return;
        string t = e.Text;
        if (t.Length == 1 && (char.IsLetterOrDigit(t[0]) || t[0] is '.' or '?' or '/'))
        {
            Typed?.Invoke(t);
            e.Handled = true;
        }
    }

    private void UpdateCursor()
    {
        if (_controller == null) return;
        var c = _controller.Cursor;
        if (c == _lastCursor) return;
        _lastCursor = c;
        Cursor = c switch
        {
            StdCursor.SizeNS => CursorSizeNS,
            StdCursor.SizeWE => CursorSizeWE,
            StdCursor.SizeAll => CursorSizeAll,
            StdCursor.Hand => CursorHand,
            StdCursor.Arrow => CursorArrow,
            StdCursor.IBeam => CursorIBeam,
            _ => CursorCross,
        };
    }
}
