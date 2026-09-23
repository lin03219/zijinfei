using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace FundingRateMonitor.Converters;

/// <summary>
/// 把 "#RRGGBB" 字符串转成画刷，用于给流水行着色。
/// 结果做缓存并 Freeze，避免每次绑定时重复创建。
/// </summary>
public class StringToBrushConverter : IValueConverter
{
    private static readonly Dictionary<string, Brush> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Brush _fallback = Create("#8C8C8C");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var s = value as string;
        if (string.IsNullOrWhiteSpace(s)) return _fallback;
        return Create(s);
    }

    private static Brush Create(string hex)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(hex, out var cached)) return cached;
            Brush brush;
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex)!;
                var sb = new SolidColorBrush(c);
                sb.Freeze();
                brush = sb;
            }
            catch
            {
                brush = _fallback;
            }
            _cache[hex] = brush;
            return brush;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
