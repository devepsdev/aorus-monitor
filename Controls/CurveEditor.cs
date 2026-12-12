using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AorusMonitor.Hardware;

namespace AorusMonitor.Controls;

/// <summary>Qué dibuja la gráfica de ventiladores.</summary>
public enum CurveView
{
    Editable,  // curva personalizada: puntos arrastrables (temperatura × %)
    Fixed,     // Manual y Turbo: velocidad fija
    Measured,  // modos de la BIOS: RPM reales registradas en cada temperatura
}

/// <summary>
/// Gráfica de ventiladores. Edita la curva personalizada (arrastrando los puntos) o muestra,
/// sin poder editarla, la curva del modo activo.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private const double TMin = 30, TMax = 100;
    private const double PadL = 40, PadB = 26, PadT = 10, PadR = 12;

    private List<CurvePoint> _points = FanController.DefaultCurve.ToList();
    private int _drag = -1;
    private int _hover = -1;

    private int _fixedPercent = 100;
    private List<(int Temp, int Rpm)> _measured = new();

    public CurveView View { get; private set; } = CurveView.Editable;
    public double? LiveTemp { get; private set; }
    public int? LiveRpm { get; private set; }

    /// <summary>Texto que se muestra en la vista medida cuando aún no hay datos.</summary>
    public string EmptyText { get; set; } = "Aún no hay medidas de este modo.";

    public event Action? CurveChanged;

    public IReadOnlyList<CurvePoint> Points
    {
        get => _points;
        set { _points = value.OrderBy(p => p.Temp).ToList(); InvalidateVisual(); }
    }

    public void SetLive(double? temp, int? rpm) { LiveTemp = temp; LiveRpm = rpm; InvalidateVisual(); }

    public void ShowEditable() => SetView(CurveView.Editable);

    public void ShowFixed(int percent)
    {
        _fixedPercent = Math.Clamp(percent, 0, 100);
        SetView(CurveView.Fixed);
    }

    public void ShowMeasured(IReadOnlyList<(int Temp, int Rpm)> points)
    {
        _measured = points.OrderBy(p => p.Temp).ToList();
        SetView(CurveView.Measured);
    }

    private void SetView(CurveView view)
    {
        if (view != CurveView.Editable && _drag >= 0) { _drag = -1; ReleaseMouseCapture(); }
        if (view != CurveView.Editable) { _hover = -1; Cursor = Cursors.Arrow; }
        View = view;
        InvalidateVisual();
    }

    public CurveEditor()
    {
        Cursor = Cursors.Arrow;
        Focusable = false;
    }

    /// <summary>Tope del eje vertical: 100 % o, en la vista medida, RPM en múltiplos de 2000 (marcas cada 500).</summary>
    private double YMax
    {
        get
        {
            if (View != CurveView.Measured) return 100;
            int top = Math.Max(_measured.Count > 0 ? _measured.Max(p => p.Rpm) : 0, LiveRpm ?? 0);
            return Math.Max(2000, Math.Ceiling(top * 1.1 / 2000) * 2000);
        }
    }

    private Rect Plot => new(PadL, PadT, Math.Max(1, ActualWidth - PadL - PadR), Math.Max(1, ActualHeight - PadT - PadB));

    private Point ToScreen(double temp, double y, double yMax = 100)
    {
        var r = Plot;
        return new Point(r.Left + (temp - TMin) / (TMax - TMin) * r.Width, r.Bottom - y / yMax * r.Height);
    }

    private (int Temp, int Pct) FromScreen(Point p)
    {
        var r = Plot;
        double t = TMin + (p.X - r.Left) / r.Width * (TMax - TMin);
        double pct = (r.Bottom - p.Y) / r.Height * 100;
        return ((int)Math.Round(t), (int)Math.Round(pct));
    }

    private int HitTest(Point p)
    {
        for (int i = 0; i < _points.Count; i++)
            if ((ToScreen(_points[i].Temp, _points[i].Percent) - p).Length < 11) return i;
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (View != CurveView.Editable) return;
        _drag = HitTest(e.GetPosition(this));
        if (_drag >= 0) CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (View != CurveView.Editable) return;
        var pos = e.GetPosition(this);
        if (_drag >= 0)
        {
            var (t, pct) = FromScreen(pos);
            int minT = _drag > 0 ? _points[_drag - 1].Temp + 2 : (int)TMin;
            int maxT = _drag < _points.Count - 1 ? _points[_drag + 1].Temp - 2 : (int)TMax;
            t = Math.Clamp(t, minT, maxT);
            pct = Math.Clamp(pct, FanController.MinPercent, 100);
            _points[_drag] = new CurvePoint(t, pct);
            InvalidateVisual();
            CurveChanged?.Invoke();
        }
        else
        {
            int h = HitTest(pos);
            if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Arrow; InvalidateVisual(); }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag >= 0)
        {
            _drag = -1;
            ReleaseMouseCapture();
            Points = FanController.SanitizeCurve(_points);
            CurveChanged?.Invoke();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var r = Plot;
        double yMax = YMax;
        bool measured = View == CurveView.Measured;
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)), 1);
        var muted = new SolidColorBrush(Color.FromRgb(0x8B, 0x91, 0xA1));
        var accent = new SolidColorBrush(Color.FromRgb(0xFF, 0x6A, 0x00));
        var typeface = new Typeface("Segoe UI");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        Point P(double temp, double y) => ToScreen(temp, y, yMax);

        void Label(string s, Point p, bool alignRight = false, bool center = false, double size = 11)
        {
            var ft = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, muted, dpi);
            double x = alignRight ? p.X - ft.Width : center ? p.X - ft.Width / 2 : p.X;
            dc.DrawText(ft, new Point(x, p.Y - ft.Height / 2));
        }

        for (int i = 0; i <= 4; i++)
        {
            double y = yMax * i / 4;
            var a = P(TMin, y);
            dc.DrawLine(gridPen, a, P(TMax, y));
            Label(measured ? $"{y:0}" : $"{y:0}%", new Point(r.Left - 6, a.Y), alignRight: true);
        }
        for (int t = 30; t <= 100; t += 10)
        {
            var a = P(t, 0);
            dc.DrawLine(gridPen, a, P(t, yMax));
            Label($"{t}°", new Point(a.X, r.Bottom + 13), center: true);
        }

        // Zona de peligro
        var danger = new SolidColorBrush(Color.FromArgb(22, 255, 77, 77));
        dc.DrawRectangle(danger, null, new Rect(P(90, yMax), P(TMax, 0)));

        // Línea (y área bajo ella) que pasa por los puntos dados; prolongada hasta los bordes salvo
        // en la vista medida, que no inventa datos fuera del rango registrado.
        void DrawLine(IReadOnlyList<Point> pts, bool extend = true)
        {
            var first = extend ? new Point(r.Left, pts[0].Y) : pts[0];
            var last = extend ? new Point(r.Right, pts[^1].Y) : pts[^1];
            var geo = new StreamGeometry();
            var area = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(first, false, false);
                foreach (var p in pts) g.LineTo(p, true, true);
                g.LineTo(last, true, true);
            }
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(first.X, r.Bottom), true, true);
                g.LineTo(first, false, false);
                foreach (var p in pts) g.LineTo(p, false, false);
                g.LineTo(last, false, false);
                g.LineTo(new Point(last.X, r.Bottom), false, false);
            }
            dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(70, 255, 106, 0), Color.FromArgb(0, 255, 106, 0), 90), null, area);
            dc.DrawGeometry(null, new Pen(accent, 2.2) { LineJoin = PenLineJoin.Round }, geo);
        }

        switch (View)
        {
            case CurveView.Editable when _points.Count > 0:
                DrawLine(_points.Select(p => P(p.Temp, p.Percent)).ToList());
                for (int i = 0; i < _points.Count; i++)
                {
                    var c = P(_points[i].Temp, _points[i].Percent);
                    double rad = i == _drag || i == _hover ? 8 : 6;
                    dc.DrawEllipse(Brushes.White, new Pen(accent, 3), c, rad, rad);
                    if (i == _drag || i == _hover)
                        Label($"{_points[i].Temp}° · {_points[i].Percent}%", new Point(c.X + 12, c.Y - 14));
                }
                break;

            case CurveView.Fixed:
                DrawLine(new[] { P(TMin, _fixedPercent), P(TMax, _fixedPercent) });
                break;

            case CurveView.Measured when _measured.Count > 0:
                // Lecturas por grado (puntos) y línea suavizada con los grados vecinos (±2 °C).
                var smooth = _measured.Select(p =>
                {
                    var near = _measured.Where(q => Math.Abs(q.Temp - p.Temp) <= 2).ToList();
                    return P(p.Temp, near.Average(q => q.Rpm));
                }).ToList();
                DrawLine(smooth, extend: false);
                var dotBrush = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255));
                foreach (var p in _measured)
                    dc.DrawEllipse(dotBrush, null, P(p.Temp, p.Rpm), 2.5, 2.5);
                break;

            case CurveView.Measured:
                Label(EmptyText, new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), center: true, size: 12);
                break;
        }

        if (LiveTemp is double lt && lt >= TMin && lt <= TMax)
        {
            var blue = new SolidColorBrush(Color.FromRgb(0x3A, 0xA0, 0xFF));
            dc.DrawLine(new Pen(blue, 1.5) { DashStyle = DashStyles.Dash }, P(lt, 0), P(lt, yMax));

            double? y = null;
            string text = "";
            if (View == CurveView.Measured && LiveRpm is int rpm)
                (y, text) = (rpm, $"{lt:0}° · {rpm} RPM");
            else if (View == CurveView.Fixed)
                (y, text) = (_fixedPercent, $"{lt:0}° → {_fixedPercent}%");
            else if (View == CurveView.Editable && _points.Count > 0)
            {
                int pct = FanController.Evaluate(_points, (float)lt);
                (y, text) = (pct, $"{lt:0}° → {pct}%");
            }

            if (y is double yv)
            {
                var dot = P(lt, Math.Min(yv, yMax));
                dc.DrawEllipse(blue, null, dot, 5, 5);
                Label(text, new Point(dot.X + 8, r.Top + 8));
            }
        }
    }
}
