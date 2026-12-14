using System.Globalization;

namespace BetterLocalSend.App.Helpers;

public static class ByteFormatHelper
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} B"
            : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", value, SizeUnits[unitIndex]);
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "0.0 MB/s";
        }

        double mbPerSec = bytesPerSecond / (1024.0 * 1024.0);
        if (mbPerSec >= 0.1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB/s", mbPerSec);
        }

        double kbPerSec = bytesPerSecond / 1024.0;
        return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB/s", kbPerSec);
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue)
        {
            return "--:--";
        }

        TimeSpan ts = eta.Value;
        if (ts <= TimeSpan.Zero)
        {
            return "00:00";
        }

        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : ts.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }
}
