using System;
using System.ComponentModel;
using System.Windows;
using FundingRateMonitor.Models;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor.Views;

/// <summary>
/// 独立的「指数成分设置」窗口 —— 只放成分提醒相关配置，和首页的设置窗口完全分开。
/// 从成分窗口右上角的「设置」按钮打开。
/// </summary>
public partial class IndexSettingsWindow : Window
{
    private readonly IndexSettingsViewModel _vm;

    public IndexSettingsWindow(AppConfig config)
    {
        InitializeComponent();

        _vm = new IndexSettingsViewModel(config);
        _vm.OnSaved += () => SavedHint.Text = $"已保存 {DateTime.Now:HH:mm:ss}";
        _vm.OnChanged += NotifyMainToReload;
        DataContext = _vm;
    }

    /// <summary>改了任何一项就通知主窗口重启后台检测定时器，不用重启软件。</summary>
    private static void NotifyMainToReload()
    {
        if (Application.Current?.MainWindow?.DataContext is MainViewModel main)
            main.ReloadIndexAlert();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.Persist();   // 关窗兜底写盘，防止改了没点保存
        base.OnClosing(e);
    }
}
