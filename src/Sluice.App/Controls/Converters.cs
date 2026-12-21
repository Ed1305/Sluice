using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Sluice.App.Controls;

public static class Humanise
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Bytes(long? value)
    {
        if (value is not long v || v < 0) return "—";
        double size = v;
        int unit = 0;
        while (size >= 1024 && unit < Units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{v} B" : $"{size:0.#} {Units[unit]}";
    }

    public static string Speed(double bytesPerSecond) =>
        bytesPerSecond < 1 ? "—" : Bytes((long)bytesPerSecond) + "/s";

    public static string Duration(TimeSpan? span)
    {
        if (span is not TimeSpan t || t < TimeSpan.Zero) return "—";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m {t.Seconds}s";
        return $"{t.Seconds}s";
    }
}

public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) =>
        Humanise.Bytes(value as long? ?? (value is long l ? l : null));
    public object ConvertBack(object value, Type t, object p, CultureInfo c) =>
        throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        bool flag = value is bool b && b;
        if (p as string == "invert") flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) =>
        throw new NotSupportedException();
}
