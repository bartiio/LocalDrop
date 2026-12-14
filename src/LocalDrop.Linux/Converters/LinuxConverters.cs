using System.Globalization;
using Avalonia.Data.Converters;
using LocalDrop.Core.Models;
using LocalDrop.Linux.Helpers;

namespace LocalDrop.Linux.Converters;

public sealed class BytesToStringConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value switch
        {
            long l => ByteFormatHelper.FormatBytes(l),
            int i => ByteFormatHelper.FormatBytes(i),
            double d => ByteFormatHelper.FormatBytes((long)d),
            _ => "0 B"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class SpeedToStringConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double d ? ByteFormatHelper.FormatSpeed(d) : "0 B/s";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DirectionLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is TransferDirection dir
            ? (dir == TransferDirection.Sending ? "Wysłano do" : "Odebrano od")
            : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ThreadStatusLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is ThreadWorkerStatus s
            ? s switch
            {
                ThreadWorkerStatus.Idle => "Gotowy",
                ThreadWorkerStatus.Reading => "Odczyt",
                ThreadWorkerStatus.Sending => "Wysyłanie",
                ThreadWorkerStatus.Verifying => "SHA-256",
                ThreadWorkerStatus.Paused => "Pauza",
                _ => s.ToString()
            }
            : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
