namespace LocalDrop.Linux.Helpers;

public static class ByteFormatHelper
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {Units[unit]}" : $"{value:0.##} {Units[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.5)
        {
            return "0 B/s";
        }

        double value = bytesPerSecond;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {Units[unit]}/s" : $"{value:0.##} {Units[unit]}/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (eta is null || eta.Value <= TimeSpan.Zero || eta.Value.TotalDays >= 7)
        {
            return "—";
        }

        TimeSpan ts = eta.Value;
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours}h {ts.Minutes:00}m {ts.Seconds:00}s";
        }

        if (ts.TotalMinutes >= 1)
        {
            return $"{ts.Minutes}m {ts.Seconds:00}s";
        }

        return $"{Math.Max(1, ts.Seconds)}s";
    }
}
