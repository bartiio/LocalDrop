using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LocalDrop.Linux.Helpers;

namespace LocalDrop.Linux.Controls;

/// <summary>
/// Lightweight real-time speed sparkline rendered with Avalonia <see cref="DrawingContext"/>.
/// </summary>
public sealed class SpeedSparklineControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> SamplesProperty =
        AvaloniaProperty.Register<SpeedSparklineControl, IReadOnlyList<double>?>(nameof(Samples));

    public static readonly StyledProperty<Color> LineColorProperty =
        AvaloniaProperty.Register<SpeedSparklineControl, Color>(nameof(LineColor), Color.FromRgb(59, 130, 246));

    static SpeedSparklineControl()
    {
        AffectsRender<SpeedSparklineControl>(SamplesProperty, LineColorProperty);
    }

    public IReadOnlyList<double>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public Color LineColor
    {
        get => GetValue(LineColorProperty);
        set => SetValue(LineColorProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 4 || h <= 4)
        {
            return;
        }

        var bgBrush = new SolidColorBrush(Color.FromArgb(26, 128, 128, 128));
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)), 1);

        context.DrawRectangle(bgBrush, null, new Rect(0, 0, w, h), 6, 6);
        context.DrawLine(gridPen, new Point(0, h * 0.5), new Point(w, h * 0.5));
        context.DrawLine(gridPen, new Point(0, h * 0.25), new Point(w, h * 0.25));
        context.DrawLine(gridPen, new Point(0, h * 0.75), new Point(w, h * 0.75));

        IReadOnlyList<double>? samples = Samples;
        if (samples is null || samples.Count < 2)
        {
            return;
        }

        double max = 1.0;
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i] > max)
            {
                max = samples[i];
            }
        }

        double paddingY = 6;
        double usableH = Math.Max(4, h - paddingY * 2);
        double stepX = w / Math.Max(1, samples.Count - 1);

        var lineGeometry = new StreamGeometry();
        var fillGeometry = new StreamGeometry();

        using (StreamGeometryContext lineCtx = lineGeometry.Open())
        using (StreamGeometryContext fillCtx = fillGeometry.Open())
        {
            for (int i = 0; i < samples.Count; i++)
            {
                double x = i * stepX;
                double ratio = Math.Clamp(samples[i] / max, 0, 1);
                double y = h - paddingY - (ratio * usableH);
                var pt = new Point(x, y);

                if (i == 0)
                {
                    lineCtx.BeginFigure(pt, isFilled: false);
                    fillCtx.BeginFigure(new Point(0, h), isFilled: true);
                    fillCtx.LineTo(pt);
                }
                else
                {
                    lineCtx.LineTo(pt);
                    fillCtx.LineTo(pt);
                }
            }

            fillCtx.LineTo(new Point((samples.Count - 1) * stepX, h));
            fillCtx.EndFigure(true);
            lineCtx.EndFigure(false);
        }

        Color lineColor = LineColor;
        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(95, lineColor.R, lineColor.G, lineColor.B), 0),
                new GradientStop(Color.FromArgb(10, lineColor.R, lineColor.G, lineColor.B), 1)
            ]
        };

        var linePen = new Pen(new SolidColorBrush(lineColor), 2.0)
        {
            LineJoin = PenLineJoin.Round,
            LineCap = PenLineCap.Round
        };

        context.DrawGeometry(fillBrush, null, fillGeometry);
        context.DrawGeometry(null, linePen, lineGeometry);

        string peakText = $"Szczyt: {ByteFormatHelper.FormatSpeed(max)}";
        var formatted = new FormattedText(
            peakText,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            10,
            new SolidColorBrush(Color.FromArgb(200, 160, 174, 192)));
        context.DrawText(formatted, new Point(8, 4));
    }
}
