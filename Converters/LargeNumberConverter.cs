using System;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>数值格式化：>=1亿显示亿，>=1万显示万，否则原样</summary>
public class LargeNumberConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double d && d > 0)
        {
            if (d >= 1_0000_0000)
                return $"{d / 1_0000_0000:F2}亿";
            if (d >= 1_0000)
                return $"{d / 1_0000:F0}万";
            return d.ToString("N0");
        }
        if (value is long l && l > 0)
        {
            if (l >= 1_0000_0000)
                return $"{(double)l / 1_0000_0000:F2}亿";
            if (l >= 1_0000)
                return $"{(double)l / 1_0000:F0}万";
            return l.ToString("N0");
        }
        return "0";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
