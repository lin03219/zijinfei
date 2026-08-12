using System.Windows;

namespace FundingRateMonitor.Views;

/// <summary>限流提醒弹窗（中央模态，手动关闭）</summary>
public partial class RateLimitWindow : Window
{
    public RateLimitWindow(string exchange, bool limited)
    {
        InitializeComponent();
        if (limited)
        {
            Title = "限流提醒";
            TitleText.Text = $"[{exchange}] 限流中";
            MessageText.Text = $"交易所 {exchange} 请求过于频繁（HTTP 429），已自动降速，限流解除后会自动通知您。";
        }
        else
        {
            Title = "限流恢复";
            TitleText.Text = $"[{exchange}] 限流已解除";
            MessageText.Text = $"交易所 {exchange} 已恢复正常轮询频率。";
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
}