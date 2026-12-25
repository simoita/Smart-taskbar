using System.Windows;
using System.Windows.Media;

namespace Nebula.Controls;

/// <summary>
/// Quattro barre di segnale: piene fino alla potenza indicata (0–100), come nel
/// pannello di Windows. È disegnato a mano per restare nitido a ogni DPI e non
/// dipendere dai glifi del font di sistema.
/// </summary>
public sealed class SignalBars : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SignalBars),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(SignalBars),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(18, 14);

    protected override void OnRender(DrawingContext drawingContext)
    {
        double width = ActualWidth > 1 ? ActualWidth : 18;
        double height = ActualHeight > 1 ? ActualHeight : 14;
        double value = Value;
        int level = value >= 75 ? 4 : value >= 50 ? 3 : value >= 25 ? 2 : value > 0 ? 1 : 0;

        const int bars = 4;
        const double gap = 2.5;
        double barWidth = Math.Max(1, (width - gap * (bars - 1)) / bars);
        Brush fill = Fill;
        for (int i = 0; i < bars; i++)
        {
            double barHeight = Math.Round(height * (0.32 + 0.68 * (i + 1) / bars));
            var geometry = new RectangleGeometry(
                new Rect(i * (barWidth + gap), height - barHeight, barWidth, barHeight), 1.2, 1.2);
            if (i < level)
            {
                drawingContext.DrawGeometry(fill, null, geometry);
            }
            else
            {
                drawingContext.PushOpacity(0.24);
                drawingContext.DrawGeometry(fill, null, geometry);
                drawingContext.Pop();
            }
        }
    }
}
