using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 涨跌颜色：正=红、负=绿、零或无值=灰（国内习惯）。
/// 与 PremiumColorConverter 的区别：这个吃 double（价格涨跌幅），那个只吃 decimal。
/// </summary>
public class ChangeColorConverter : IValueConverter
{
    private static readonly SolidColorBrush Up = Freeze(Color.FromRgb(0xC0, 0x39, 0x2B));
    private static readonly SolidColorBrush Down = Freeze(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly SolidColorBrush Flat = Freeze(Color.FromRgb(0x88, 0x88, 0x88));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double d = value switch
        {
            double dv => dv,
            decimal dm => (double)dm,
            float f => f,
            int i => i,
            long l => l,
            _ => 0
        };
        if (d > 0) return Up;
        if (d < 0) return Down;
        return Flat;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
