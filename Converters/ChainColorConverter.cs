using System;
using System.Globalization;
using System.Windows.Data;

namespace FundingRateMonitor.Converters;

public class ChainColorConverter : IValueConverter
{
    public bool IsOnColumn { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = value as string ?? "";
        if (text == "需API" || string.IsNullOrEmpty(text))
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33,0x33,0x33));
        return IsOnColumn ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x19,0x76,0xD2)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD3,0x2F,0x2F));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}