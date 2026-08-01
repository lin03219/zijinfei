using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

/// <summary>判断币种名是否在 RecentlyAdded HashSet 中（用于黄底高亮）</summary>
public class InRecentlyAddedConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is string asset && values[1] is HashSet<string> recentlyAdded)
            return recentlyAdded.Contains(asset);
        return false;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
