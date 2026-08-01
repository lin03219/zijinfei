using System;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 方向数值 → 箭头文字：1→↑, -1→↓, 0→空
/// </summary>
public class DirectionTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            1 => "↑",
            -1 => "↓",
            _ => ""
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 方向数值 → 颜色：1→绿, -1→红, 0→灰色
/// </summary>
public class DirectionColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            1 => System.Windows.Media.Brushes.LimeGreen,
            -1 => System.Windows.Media.Brushes.Red,
            _ => System.Windows.Media.Brushes.Transparent
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
