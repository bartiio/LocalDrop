using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;

namespace BetterLocalSend.App.Controls;

/// <summary>
/// Lightweight hardware-accelerated WPF sparkline control rendering a smooth curve
/// and translucent area fill over the latest transfer speed samples.
/// </summary>
public sealed class SpeedSparklineControl : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples),
        typeof(IEnumerable<double>),
        typeof(SpeedSparklineControl),
        new FrameworkPropertyMetadata(
            null,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnSamplesChanged));

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush),
        typeof(Brush),
        typeof(SpeedSparklineControl),
        new FrameworkPropertyMetadata(
            CreateDefaultLineBrush(),
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(SpeedSparklineControl),
        new FrameworkPropertyMetadata(
            CreateDefaultFillBrush(),
            FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? Samples
    {
        get => (IEnumerable<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    private static Brush CreateDefaultLineBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateDefaultFillBrush()
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(95, 59, 130, 246),
            Color.FromArgb(8, 59, 130, 246),
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SpeedSparklineControl control)
        {
            return;
        }

        if (e.OldValue is INotifyCollectionChanged oldCollection)
        {
            oldCollection.CollectionChanged -= control.OnSamplesCollectionChanged;
        }

        if (e.NewValue is INotifyCollectionChanged newCollection)
        {
            newCollection.CollectionChanged += control.OnSamplesCollectionChanged;
        }
    }

    private void OnSamplesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 4 || height <= 4)
        {
            return;
        }

        // Subtle baseline grid
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(30, 148, 163, 184)), 1.0);
        gridPen.Freeze();
        dc.DrawLine(gridPen, new Point(0, height * 0.5), new Point(width, height * 0.5));
        dc.DrawLine(gridPen, new Point(0, height - 1), new Point(width, height - 1));

        List<double> values = Samples?.ToList() ?? [];
        if (values.Count == 0)
        {
            return;
        }

        if (values.Count == 1)
        {
            values = [values[0], values[0]];
        }

        double maxVal = Math.Max(values.Max(), 1024.0); // Floor at 1 KB/s to avoid flat noise spikes
        double paddingTop = 4.0;
        double paddingBottom = 3.0;
        double usableHeight = Math.Max(1.0, height - paddingTop - paddingBottom);

        int count = values.Count;
        var points = new Point[count];
        for (int i = 0; i < count; i++)
        {
            double x = count == 1 ? width : (i / (double)(count - 1)) * width;
            double ratio = Math.Clamp(values[i] / maxVal, 0.0, 1.0);
            double y = paddingTop + (1.0 - ratio) * usableHeight;
            points[i] = new Point(x, y);
        }

        var lineGeometry = new StreamGeometry();
        var fillGeometry = new StreamGeometry();

        using (StreamGeometryContext lineCtx = lineGeometry.Open())
        using (StreamGeometryContext fillCtx = fillGeometry.Open())
        {
            lineCtx.BeginFigure(points[0], isFilled: false, isClosed: false);
            fillCtx.BeginFigure(new Point(points[0].X, height), isFilled: true, isClosed: true);
            fillCtx.LineTo(points[0], isStroked: false, isSmoothJoin: true);

            for (int i = 1; i < count; i++)
            {
                Point prev = points[i - 1];
                Point curr = points[i];
                double midX = (prev.X + curr.X) * 0.5;
                var ctrl1 = new Point(midX, prev.Y);
                var ctrl2 = new Point(midX, curr.Y);

                lineCtx.BezierTo(ctrl1, ctrl2, curr, isStroked: true, isSmoothJoin: true);
                fillCtx.BezierTo(ctrl1, ctrl2, curr, isStroked: false, isSmoothJoin: true);
            }

            fillCtx.LineTo(new Point(points[^1].X, height), isStroked: false, isSmoothJoin: false);
        }

        lineGeometry.Freeze();
        fillGeometry.Freeze();

        dc.DrawGeometry(FillBrush, null, fillGeometry);

        var linePen = new Pen(LineBrush, 2.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        linePen.Freeze();
        dc.DrawGeometry(null, linePen, lineGeometry);
    }
}
