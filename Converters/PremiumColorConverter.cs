using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 溢价颜色转换器：正数红色，负数绿色（红涨绿跌）
/// </summary>
public class PremiumColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is decimal d)
        {
            if (d > 0) return new SolidColorBrush(Color.FromRgb(0xD0, 0x00, 0x00));
            if (d < 0) return new SolidColorBrush(Color.FromRgb(0x00, 0xA0, 0x00));
        }
        return new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
