using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor.Views;

public partial class IndexConstituentsWindow : Window
{
    private readonly IndexConstituentsViewModel _vm;
    private readonly AppConfig? _config;

    public IndexConstituentsWindow(string symbol, AppConfig? config = null)
    {
        InitializeComponent();
        _config = config;

        var dbPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fundingrate.db");
        var db = new DatabaseService(dbPath);
        _vm = new IndexConstituentsViewModel(db, config);
        DataContext = _vm;
        Owner = Application.Current.MainWindow;

        // 价格：前台 2 秒 / 后台 5 秒（读共享价格簿，零请求）；成分列表：60 秒一次（唯一发请求的部分）
        Activated += (_, _) => _vm.SetActive(true);
        Deactivated += (_, _) => _vm.SetActive(false);

        // 可见家数变化 → 列数变化 → 自动调窗口宽度（2 列 880 / 1 列竖排 460）。
        // 只在真正换列时触发一次，不会每 2 秒抢用户手动拉伸过的尺寸。
        _vm.OnColumnsChanged += w =>
        {
            if (Math.Abs(Width - w) < 1) return;
            Width = w;
        };

        Loaded += async (_, _) =>
        {
            var sym = (symbol ?? "").Trim();
            if (sym.Length > 0) await _vm.SetSymbolAsync(sym);
        };
    }

    private void InputSymbol_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (_vm.QueryCommand.CanExecute(null)) _vm.QueryCommand.Execute(null);
    }

    /// <summary>打开独立的「指数成分设置」窗口 —— 和首页的设置窗口分开，只放成分提醒的配置。</summary>
    private void OpenIndexSettings_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _config ?? ConfigService.Load();
        new IndexSettingsWindow(cfg) { Owner = this }.ShowDialog();
    }

    /// <summary>成分行右键：复制交易对。</summary>
    private void CopyPair_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not IndexComponent c) return;
        TryCopy(c.Pair);
    }

    /// <summary>成分行右键：复制「交易所 + 交易对」。</summary>
    private void CopyExchangePair_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not IndexComponent c) return;
        var text = string.IsNullOrWhiteSpace(c.Exchange) ? c.Pair : (c.Exchange + " " + c.Pair);
        TryCopy(text);
    }

    private static void TryCopy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try { Clipboard.SetText(text); } catch { /* 剪贴板被占用时忽略 */ }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.SaveSnapshot();   // 关窗时存一份快照，供下次打开对比差异
        _vm.Dispose();
        base.OnClosing(e);
    }
}
