using FundingRateMonitor.Services;
using FundingRateMonitor.ViewModels;
using System.Windows;
using System.Windows.Input;

namespace FundingRateMonitor.Views;

public partial class ChainMonitorWindow : Window
{
    private readonly ChainMonitorViewModel _vm;

    public ChainMonitorWindow(ChainMonitorService service, string? focusSymbol = null)
    {
        InitializeComponent();
        RestoreLayout();                     // 记着上次手动调过的窗口大小
        _vm = new ChainMonitorViewModel(service);
        DataContext = _vm;

        if (!string.IsNullOrWhiteSpace(focusSymbol))
            _vm.FilterSymbol = focusSymbol.ToUpperInvariant();
    }

    // ==================== 窗口尺寸记忆 ====================
    // 手动调过的宽高存在程序目录的 chain_window.json 里，下次按这个开。

    private static string LayoutPath
        => System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_window.json");

    private void RestoreLayout()
    {
        try
        {
            if (!System.IO.File.Exists(LayoutPath)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(
                System.IO.File.ReadAllText(LayoutPath, System.Text.Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("w", out var w) && w.TryGetDouble(out var wv) && wv >= 520)
                Width = wv;
            if (doc.RootElement.TryGetProperty("h", out var h) && h.TryGetDouble(out var hv) && hv >= 400)
                Height = hv;
        }
        catch { }
    }

    private void SaveLayout()
    {
        try
        {
            if (WindowState != WindowState.Normal) return;
            var json = $"{{\"w\":{Math.Round(ActualWidth)},\"h\":{Math.Round(ActualHeight)}}}";
            System.IO.File.WriteAllText(LayoutPath, json, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private void Close_Click(object sender, MouseButtonEventArgs e) => Close();

    /// <summary>点"其他 N 家"或"收起"这一行 → 展开 / 收起被折叠的交易所</summary>
    private void FlowBrand_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is Models.ExchangeFlowRow row
            && row.Brand == ChainMonitorViewModel.OthersKey)
        {
            _vm.ToggleOthersCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>交易所筛选 chip：Tag="0" 全部 / Tag="1" 只看三大所</summary>
    private void ExchangeFilter_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string v)
        {
            _vm.SetMajorOnlyCommand.Execute(v);
            e.Handled = true;
        }
    }

    protected override void OnClosed(System.EventArgs e)
    {
        base.OnClosed(e);
        SaveLayout();
        // 只退订事件与定时刷新，不停掉服务本身（服务生命周期归 ExchangeManager）
        _vm.Dispose();
    }
}
