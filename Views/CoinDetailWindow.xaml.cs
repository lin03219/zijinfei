using System;
using System.ComponentModel;
using System.Windows;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor.Views;

public partial class CoinDetailWindow : Window
{
    private readonly CoinDetailViewModel _vm;

    public CoinDetailWindow(string symbol, CoinSlot? slot = null, AppConfig? config = null)
    {
        InitializeComponent();
        var dbPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fundingrate.db");
        var db = new DatabaseService(dbPath);
        _vm = new CoinDetailViewModel(db, config);
        DataContext = _vm;
        Tag = symbol;
        Loaded += async (_, _) => await _vm.LoadAsync(symbol, slot);
        Owner = Application.Current.MainWindow;
    }

    /// <summary>
    /// 关窗时自动存一次快照（2026-10-09）。
    /// 以前只有手动点 📸 才存，导致"下次打开对比上次"这个用法根本跑不起来 ——
    /// 谁也不会每次看完都记得点一下。这里补上，和指数成分窗口的行为对齐。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.SaveSnapshotOnClose();
        base.OnClosing(e);
    }
}
