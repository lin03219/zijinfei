using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor;

public partial class MainWindow : Window
{
    private AppConfig _config = null!;
    public MainWindow()
    {
        _config = ConfigService.Load();
        var config = _config;
        var db = new DatabaseService(System.IO.Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "fundingrate.db"));
        var alertEngine = new AlertEngine(config.AlertRules);
        var exchangeManager = new ExchangeManager(config, alertEngine, config.MaxRateRows);

        var vm = new MainViewModel(config, exchangeManager, db);
        DataContext = vm;

        InitializeComponent();
        RestoreMainLayout();          // 记着上次手动调过的窗口大小

        alertEngine.OnAlert += info =>
        {
            // 飞书卡片推送：启用且已填 Webhook 时推送（同一内容按设置间隔去重）
            if (_config.FeishuReminderEnabled && !string.IsNullOrWhiteSpace(_config.FeishuWebhook))
                FeishuService.PushCard(_config.FeishuWebhook, _config.FeishuWebhookSecret, info, _config.FeishuReminderInterval);
        };

        Closing += (_, _) =>
        {
            SaveMainLayout();
            exchangeManager.Dispose();
        };
    }

    // ==================== 首页窗口尺寸记忆 ====================
    // 与链上监控窗口同一套做法：宽高存程序目录 main_window.json，下次按这个开。
    // 最大化/最小化时只记住"还原尺寸"，不会把最大化后的尺寸写成默认值。

    private static string MainLayoutPath
        => System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "main_window.json");

    private void RestoreMainLayout()
    {
        try
        {
            if (!System.IO.File.Exists(MainLayoutPath)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(
                System.IO.File.ReadAllText(MainLayoutPath, System.Text.Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("w", out var w) && w.TryGetDouble(out var wv) && wv >= 320)
                Width = wv;
            if (doc.RootElement.TryGetProperty("h", out var h) && h.TryGetDouble(out var hv) && hv >= 300)
                Height = hv;
        }
        catch { }
    }

    private void SaveMainLayout()
    {
        try
        {
            if (WindowState != WindowState.Normal) return;
            var json = $"{{\"w\":{Math.Round(ActualWidth)},\"h\":{Math.Round(ActualHeight)}}}";
            System.IO.File.WriteAllText(MainLayoutPath, json, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private void InputSymbol_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
            vm.AddSymbolCommand.Execute(null);
    }

    private void SlotClose_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string symbol &&
            DataContext is MainViewModel vm)
        {
            vm.RemoveSymbolCommand.Execute(symbol);
        }
    }

    private void ModeToggle_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is CoinSlot slot)
            {
                slot.ToggleModeCommand.Execute(null);
                e.Handled = true;
            }
    }

    /// <summary>点击卡片底部的链上信号栏：打开链上监控窗口并聚焦该币</summary>
    private void ChainSignal_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is CoinSlot slot &&
            DataContext is MainViewModel vm)
        {
            vm.OpenChainMonitorCommand.Execute(slot.Symbol);
            e.Handled = true;
        }
    }

    private void RateScrollViewer_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (sender is System.Windows.Controls.ScrollViewer sv)
        {
            sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private void Premium_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 阻止冒泡到头栏，避免误开币种详情
        e.Handled = true;
        if (e.ClickCount >= 2 && sender is FrameworkElement el && el.DataContext is Models.CoinSlot slot)
        {
            new Views.PremiumAlertWindow(slot) { Owner = this }.ShowDialog();
        }
    }

    private void ExchangeHeader_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && sender is FrameworkElement el && el.Tag is string exchange &&
            el.DataContext is Models.CoinSlot slot)
        {
            new Views.CoinAlertWindow(slot, exchange) { Owner = this }.ShowDialog();
        }
    }


    private void SlotHeader_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement el && el.DataContext is Models.CoinSlot slot)
        {
            new Views.CoinDetailWindow(slot.Symbol, slot, _config) { Owner = this }.Show();
        }
    }
    // ===== 坑位互换：按住标题栏空白直接拖动，目标坑位高亮，松开完成互换 =====
    private Point _dragStartPoint;
    private string? _dragCandidate;
    private bool _dragging;

    private void SlotHeader_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // 只允许标题栏空白区域（Grid/Border 本身）触发，避免和币名/费率差值/按钮单击冲突
        if (e.OriginalSource is not Grid && e.OriginalSource is not Border) return;
        if (sender is not FrameworkElement el || el.DataContext is not CoinSlot slot) return;

        _dragCandidate = slot.Symbol;
        _dragStartPoint = e.GetPosition(this);
        _dragging = false;
    }

    private void SlotHeader_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null) return;
        if (DataContext is not MainViewModel vm) return;

        // 超过移动阈值才进入拖拽，避免单击误触发
        if (!_dragging)
        {
            var pos = e.GetPosition(this);
            if (Math.Abs(pos.X - _dragStartPoint.X) < 8 && Math.Abs(pos.Y - _dragStartPoint.Y) < 8) return;
            _dragging = true;
            if (sender is UIElement ue) Mouse.Capture(ue); // 捕获鼠标，移出窗口也能继续收到事件
            vm.SwapSourceSymbol = _dragCandidate;
        }

        // 实时定位鼠标下的目标坑位（命中坑位整体都算，方便拖动）
        var target = HitTestSlotSymbol(e.GetPosition(this));
        vm.SwapTargetSymbol = target != null && target != vm.SwapSourceSymbol ? target : null;
    }

    private void SlotHeader_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is UIElement ue) Mouse.Capture(null); // 释放捕获
        var source = _dragCandidate;
        _dragCandidate = null;
        var wasDragging = _dragging;
        _dragging = false;

        if (DataContext is not MainViewModel vm) return;
        var target = wasDragging ? vm.SwapTargetSymbol : null;
        if (target != null && target != source)
            vm.SwapSlots(source!, target);
        else
            vm.SwapSourceSymbol = null; // 无有效目标或单击：取消
    }

    // 命中测试：返回鼠标所在坑位的币名（找 DataContext 为 CoinSlot 的 Border）
    private string? HitTestSlotSymbol(Point point)
    {
        var hit = VisualTreeHelper.HitTest(this, point);
        for (var obj = hit?.VisualHit; obj != null; obj = VisualTreeHelper.GetParent(obj))
        {
            if (obj is Border { DataContext: CoinSlot slot }) return slot.Symbol;
        }
        return null;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc 取消拖拽互换
        if (e.Key == Key.Escape && DataContext is MainViewModel vm && !string.IsNullOrEmpty(vm.SwapSourceSymbol))
        {
            _dragCandidate = null;
            _dragging = false;
            if (Mouse.Captured is UIElement ue) Mouse.Capture(null);
            vm.SwapSourceSymbol = null;
            e.Handled = true;
        }
    }
    private void StatusBar_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 按住 Ctrl 再左击才打开日志，防止误触
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;
        if (DataContext is ViewModels.MainViewModel vm)
            vm.OpenLogViewerCommand.Execute(null);
    }
}
