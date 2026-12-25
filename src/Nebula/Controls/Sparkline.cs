using System.Windows;
using System.Windows.Media;

namespace Nebula.Controls;

/// <summary>
/// Grafico sparkline della CPU. Materiale: linea d'accento a 1,8 px con area
/// sfumata dello stesso colore; nessun alone.
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    private IReadOnlyList<double>? _values;

    public Brush Stroke { get; set; } = new SolidColorBrush(Color.FromRgb(0x7C, 0x83, 0xE8));
    public Brush Fill { get; set; } = Brushes.Transparent;

    public IReadOnlyList<double>? Values
    {
        get => _values;
        set
        {
            _values = value;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 4 || height < 4 || _values is null || _values.Count < 2)
            return;

        int count = _values.Count;
        double step = width / (count - 1);
        var points = new List<Point>(count);
        for (int i = 0; i < count; i++)
        {
            double normalized = Math.Clamp(_values[i], 0, 100) / 100.0;
            points.Add(new Point(i * step, height - 2 - normalized * (height - 4)));
        }

        var line = new StreamGeometry();
        using (StreamGeometryContext ctx = line.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            for (int i = 1; i < points.Count; i++)
                ctx.LineTo(points[i], true, false);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (StreamGeometryContext ctx = area.Open())
        {
            ctx.BeginFigure(new Point(0, height), true, true);
            ctx.LineTo(points[0], true, false);
            for (int i = 1; i < points.Count; i++)
                ctx.LineTo(points[i], true, false);
            ctx.LineTo(new Point(width, height), true, false);
        }
        area.Freeze();

        Color accent = Stroke is SolidColorBrush solid ? solid.Color : Color.FromRgb(0x7C, 0x83, 0xE8);
        var fillBrush = new LinearGradientBrush(
            Color.FromArgb(64, accent.R, accent.G, accent.B),
            Color.FromArgb(0, accent.R, accent.G, accent.B),
            new Point(0, 0), new Point(0, 1));
        dc.DrawGeometry(Fill ?? fillBrush, null, area);

        var pen = new Pen(Stroke, 1.8)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawGeometry(null, pen, line);
    }
}
