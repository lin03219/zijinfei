using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

        alertEngine.OnAlert += info =>
        {
            // 飞书卡片推送：启用且已填 Webhook 时推送（同一内容按设置间隔去重）
            if (_config.FeishuReminderEnabled && !string.IsNullOrWhiteSpace(_config.FeishuWebhook))
                FeishuService.PushCard(_config.FeishuWebhook, _config.FeishuWebhookSecret, info, _config.FeishuReminderInterval);
        };

        Closing += (_, _) =>
        {
            exchangeManager.Dispose();
        };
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
            new Views.CoinDetailWindow(slot.Symbol, slot, _config).Show();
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
