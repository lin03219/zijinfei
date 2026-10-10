using System;
using System.Linq;
using System.Windows;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

/// <summary>
/// 指数成分提醒的后台检测接线（partial 扩展，单独放免得主文件更长）。
///
/// 只在「设置里勾了后台自动检测」时才真正起定时器；只盯坑位里的币，
/// 10 币 × 4 家 = 40 请求/轮，间隔默认 30 分钟，对接口额度可忽略。
/// </summary>
public partial class MainViewModel
{
    private IndexAlertService? _indexAlert;

    /// <summary>在 MainViewModel 构造函数里调用一次。</summary>
    private void InitIndexAlert()
    {
        _indexAlert = new IndexAlertService(
            _db,
            () => _config,
            () => Slots.Select(s => s.Symbol).ToArray());

        _indexAlert.OnLog += msg => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            InfoLog = msg;
            LogHistory.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            while (LogHistory.Count > 500) LogHistory.RemoveAt(0);
        });

        _indexAlert.Apply();
    }

    /// <summary>成分设置窗口（Views.IndexSettingsWindow）改了开关后重载定时器。</summary>
    public void ReloadIndexAlert() => _indexAlert?.Apply();
}
