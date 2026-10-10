using System;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 百分比 → 像素宽度：values[0] = 父容器 ActualWidth，values[1] = 百分比（0~100）。
/// 用于「持币集中度」那种一根横条按比例分段的画法 —— WPF 里子元素宽度不能写百分比，
/// 只能拿父容器实际宽度自己乘。
/// 父宽还没量出来（首次布局、ActualWidth=0）时返回 0，布局完成后会自动重算。
/// </summary>
public class PercentWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return 0d;

        double parent = ToDouble(values[0]);
        double pct = ToDouble(values[1]);
        if (parent <= 0 || double.IsNaN(parent) || pct <= 0) return 0d;

        var w = parent * pct / 100.0;
        // 极小的段给 1px，避免整段消失（视觉上仍能看出有这一档）
        return w < 1 ? 1d : w;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static double ToDouble(object? o) => o switch
    {
        double d => d,
        float f => f,
        decimal m => (double)m,
        int i => i,
        long l => l,
        _ => 0d
    };
}
