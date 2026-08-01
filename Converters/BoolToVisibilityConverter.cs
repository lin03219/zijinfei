using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // 如果参数是数字，做等值匹配（用于 Tab 切换场景）
        if (parameter is string paramStr && int.TryParse(paramStr, out var expected))
        {
            bool match = value switch
            {
                int i => i == expected,
                bool b => (b ? 1 : 0) == expected,
                _ => false
            };
            return match ? Visibility.Visible : Visibility.Collapsed;
        }

        bool show = value switch
        {
            bool b => b,
            int i => i != 0,
            _ => value != null && !(value is false)
        };
        if (parameter is string s && s == "Invert") show = !show;
        return show ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

