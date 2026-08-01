using System;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>空字符串 ↔ double? 互相转换，用于筛选区间输入框（不填=无上限）</summary>
public class StringToNullableDoubleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is double d) return d.ToString(CultureInfo.InvariantCulture);
        return "";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string s && double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var result))
            return result;
        return null;
    }
}