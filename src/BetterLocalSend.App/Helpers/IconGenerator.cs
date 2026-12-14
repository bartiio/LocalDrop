using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BetterLocalSend.App.Helpers;

/// <summary>
/// Loads custom branding assets from the <c>Assets</c> folder (embedded WPF resources or disk)
/// and falls back to a programmatic icon so <see cref="Window.Icon"/> and <c>NotifyIcon</c>
/// always work even before custom art is added.
/// </summary>
public static class IconGenerator
{
    private static readonly Lazy<ImageSource> LazyAppIcon = new(() =>
        TryLoadAsset("app.ico", "icon.png", "icon.ico", "app.png") ?? CreateIcon(64));

    private static readonly Lazy<ImageSource> LazyTrayIcon = new(() =>
        TryLoadAsset("tray.ico", "tray.png") ?? LazyAppIcon.Value);

    private static readonly Lazy<ImageSource?> LazyAppLogo = new(() =>
        TryLoadAsset("logo.png", "logo.jpg", "logo.bmp", "logo.webp"));

    public static ImageSource AppIcon => LazyAppIcon.Value;
    public static ImageSource TrayIcon => LazyTrayIcon.Value;
    public static ImageSource? AppLogo => LazyAppLogo.Value;
    public static bool HasCustomLogo => AppLogo is not null;

    private static ImageSource? TryLoadAsset(params string[] fileNames)
    {
        foreach (string fileName in fileNames)
        {
            // 1. Try embedded WPF Resource (pack://application:,,,/Assets/...)
            try
            {
                var uri = new Uri($"pack://application:,,,/Assets/{fileName}", UriKind.Absolute);
                var streamInfo = Application.GetResourceStream(uri);
                if (streamInfo?.Stream is not null)
                {
                    using Stream stream = streamInfo.Stream;
                    return DecodeImage(stream);
                }
            }
            catch
            {
                // Resource not embedded; try next source.
            }

            // 2. Try loose file in Assets/ next to the executable
            try
            {
                string diskPath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
                if (File.Exists(diskPath))
                {
                    using FileStream fs = File.OpenRead(diskPath);
                    return DecodeImage(fs);
                }
            }
            catch
            {
                // Ignore unreadable or corrupt asset and try fallback.
            }
        }

        return null;
    }

    private static BitmapSource DecodeImage(Stream stream)
    {
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        BitmapFrame frame = decoder.Frames
            .OrderByDescending(f => f.PixelWidth)
            .First();
        frame.Freeze();
        return frame;
    }

    public static BitmapSource CreateIcon(int size)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            double s = size;
            double radius = s * 0.22;

            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(59, 130, 246),
                Color.FromRgb(29, 78, 216),
                new Point(0, 0),
                new Point(1, 1));
            bgBrush.Freeze();

            var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 191, 219, 254)), Math.Max(1.0, s * 0.03));
            borderPen.Freeze();

            var rect = new Rect(s * 0.04, s * 0.04, s * 0.92, s * 0.92);
            dc.DrawRoundedRectangle(bgBrush, borderPen, rect, radius, radius);

            // Stylized upward-right send paper-plane / transfer glyph
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(s * 0.22, s * 0.52), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(s * 0.78, s * 0.24), isStroked: true, isSmoothJoin: true);
                ctx.LineTo(new Point(s * 0.62, s * 0.78), isStroked: true, isSmoothJoin: true);
                ctx.LineTo(new Point(s * 0.48, s * 0.57), isStroked: true, isSmoothJoin: true);
            }
            geometry.Freeze();

            var glyphBrush = Brushes.White;
            dc.DrawGeometry(glyphBrush, null, geometry);

            var accentPen = new Pen(new SolidColorBrush(Color.FromRgb(147, 197, 253)), Math.Max(1.5, s * 0.055))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            accentPen.Freeze();
            dc.DrawLine(accentPen, new Point(s * 0.48, s * 0.57), new Point(s * 0.75, s * 0.27));
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }
}
