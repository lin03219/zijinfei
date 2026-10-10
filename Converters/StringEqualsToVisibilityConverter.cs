using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 两个字符串相等则 Visible —— 用于持币地址行的"已复制"行内反馈：
/// values[0] = 当前已复制的地址，values[1] = 这一行的地址。
/// </summary>
public class StringEqualsToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return Visibility.Collapsed;
        var a = values[0] as string ?? "";
        var b = values[1] as string ?? "";
        return a.Length > 0 && string.Equals(a, b, StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
