using System;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace FundingRateMonitor.Views;

public partial class LogViewerWindow : Window
{
    private readonly ObservableCollection<string> _logHistory;
    private readonly Func<string> _getReqInfo;
    private readonly DispatcherTimer _reqInfoTimer;

    public LogViewerWindow(ObservableCollection<string> logHistory, Func<string> getReqInfo)
    {
        InitializeComponent();
        _logHistory = logHistory;
        _getReqInfo = getReqInfo;
        Owner = Application.Current.MainWindow;

        RefreshAll();
        UpdateReqInfo();

        // 每秒更新请求频率
        _reqInfoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _reqInfoTimer.Tick += (_, _) => UpdateReqInfo();
        _reqInfoTimer.Start();

        // 300ms 防抖，避免频繁刷屏
        var debounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            AppendNew();
        };
        logHistory.CollectionChanged += (_, _) =>
        {
            debounce.Stop();
            debounce.Start();
        };
    }

    private void UpdateReqInfo()
    {
        ReqInfoHeader.Text = _getReqInfo?.Invoke() ?? "";
    }

    protected override void OnClosed(EventArgs e)
    {
        _reqInfoTimer?.Stop();
        base.OnClosed(e);
    }

    private void RefreshAll()
    {
        var sb = new StringBuilder();
        foreach (var line in _logHistory)
            sb.AppendLine(line);
        LogBox.Text = sb.ToString();
        LogBox.ScrollToEnd();
    }

    private void AppendNew()
    {
        if (_logHistory.Count == 0) return;
        var newLine = _logHistory[_logHistory.Count - 1];
        LogBox.AppendText(newLine + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
