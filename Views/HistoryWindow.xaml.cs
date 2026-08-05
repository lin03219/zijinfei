using System.Windows;
using System.Windows.Input;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor.Views;

public partial class HistoryWindow : Window
{
    public HistoryWindow() => InitializeComponent();

    private void QuerySymbol_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is HistoryViewModel vm)
            vm.QueryCommand.Execute(null);
    }


    private void TimeRange_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag &&
            int.TryParse(tag, out var hours) && DataContext is ViewModels.HistoryViewModel vm)
        {
            vm.TimeRangeHours = hours;
            vm.IsCustomRange = false;
            var normalBg = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xE0, 0xE0, 0xE0));
            var activeBg = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x1E, 0x90, 0xFF));
            var white = System.Windows.Media.Brushes.White;
            foreach (var b in new[] { Btn24h, Btn72h, Btn7d, BtnCustom })
            {
                b.Background = normalBg;
                b.Foreground = System.Windows.Media.Brushes.Black;
            }
            btn.Background = activeBg;
            btn.Foreground = white;
        }
    }

    private void CustomRange_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && DataContext is ViewModels.HistoryViewModel vm)
        {
            vm.IsCustomRange = true;
            var normalBg = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xE0, 0xE0, 0xE0));
            var activeBg = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x1E, 0x90, 0xFF));
            var white = System.Windows.Media.Brushes.White;
            foreach (var b in new[] { Btn24h, Btn72h, Btn7d })
            {
                b.Background = normalBg;
                b.Foreground = System.Windows.Media.Brushes.Black;
            }
            btn.Background = activeBg;
            btn.Foreground = white;
        }
    }

}
