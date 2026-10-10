using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

/// <summary>
/// 独立的「指数成分设置」窗口（从成分窗口右上角「设置」进入）。
///
/// 与首页的设置窗口彻底分开：首页那份只管行情/交易所/代理/飞书，这份只管成分提醒。
/// 属性直接代理到 <see cref="AppConfig.IndexAlert"/> —— 用的是主窗口**同一个配置对象实例**，
/// 所以改完立刻生效，不用重启软件。
///
/// 写盘时机：点「保存」时 + 关窗时（自动兜底，防止忘了点保存）。
/// </summary>
public partial class IndexSettingsViewModel : ObservableObject
{
    private readonly AppConfig _config;

    /// <summary>任一项改动后触发：主窗口据此调 IndexAlertService.Apply() 马上重载定时器。</summary>
    public event Action? OnChanged;

    /// <summary>写盘完成后触发（界面用来弹「已保存」）。</summary>
    public event Action? OnSaved;

    public IndexSettingsViewModel(AppConfig config)
    {
        _config = config;
    }

    private void Touched()
    {
        OnPropertyChanged(nameof(Summary));
        OnChanged?.Invoke();
    }

    /// <summary>写盘 + 立刻重载后台检测定时器。</summary>
    [RelayCommand]
    private void Save()
    {
        Persist();
        OnSaved?.Invoke();
    }

    /// <summary>关窗时兜底写盘（改过就存）。</summary>
    public void Persist()
    {
        try { ConfigService.Save(_config); } catch { }
        OnChanged?.Invoke();
    }

    // ==================== 总开关与全局 ====================

    public bool Enabled
    {
        get => _config.IndexAlert.Enabled;
        set { _config.IndexAlert.Enabled = value; OnPropertyChanged(); Touched(); }
    }

    public string Webhook
    {
        get => _config.IndexAlert.FeishuWebhook;
        set { _config.IndexAlert.FeishuWebhook = value ?? ""; OnPropertyChanged(); Touched(); }
    }

    public string Secret
    {
        get => _config.IndexAlert.FeishuSecret;
        set { _config.IndexAlert.FeishuSecret = value ?? ""; OnPropertyChanged(); Touched(); }
    }

    // 权重阈值 / 去重已按老板要求取消（2026-09-28）：
    //   阈值固定 0.01 —— 只要有实质变动就算变化，不做人为过滤
    //   去重取消 —— 正常提醒不拦（底层 FeishuService 仍有 5 秒硬保护，只防连发）
    // 两项都写死在 AppConfig 的默认值里，界面不再暴露。

    // ==================== 后台自动检测 ====================

    public bool BackgroundCheck
    {
        get => _config.IndexAlert.BackgroundCheck;
        set { _config.IndexAlert.BackgroundCheck = value; OnPropertyChanged(); Touched(); }
    }

    public int IntervalMinutes
    {
        get => _config.IndexAlert.BackgroundIntervalMinutes;
        set { _config.IndexAlert.BackgroundIntervalMinutes = value < 5 ? 5 : value; OnPropertyChanged(); Touched(); }
    }

    /// <summary>界面顶部的一句话状态。</summary>
    public string Summary
    {
        get
        {
            var c = _config.IndexAlert;
            if (!c.Enabled) return "未启用 · 不会推送任何提醒";
            return c.BackgroundCheck
                ? $"已启用 · 后台每 {c.BackgroundIntervalMinutes} 分钟检测一次"
                : "已启用 · 仅在成分窗口打开时检测";
        }
    }

    // ==================== 币安 ====================
    public bool BinanceComponent
    {
        get => _config.IndexAlert.BinanceComponentChange;
        set { _config.IndexAlert.BinanceComponentChange = value; OnPropertyChanged(); Touched(); }
    }

    public bool BinanceWeight
    {
        get => _config.IndexAlert.BinanceWeightChange;
        set { _config.IndexAlert.BinanceWeightChange = value; OnPropertyChanged(); Touched(); }
    }

    // ==================== Bybit ====================
    public bool BybitComponent
    {
        get => _config.IndexAlert.BybitComponentChange;
        set { _config.IndexAlert.BybitComponentChange = value; OnPropertyChanged(); Touched(); }
    }

    public bool BybitWeight
    {
        get => _config.IndexAlert.BybitWeightChange;
        set { _config.IndexAlert.BybitWeightChange = value; OnPropertyChanged(); Touched(); }
    }

    // ==================== OKX ====================
    public bool OkxComponent
    {
        get => _config.IndexAlert.OkxComponentChange;
        set { _config.IndexAlert.OkxComponentChange = value; OnPropertyChanged(); Touched(); }
    }

    public bool OkxWeight
    {
        get => _config.IndexAlert.OkxWeightChange;
        set { _config.IndexAlert.OkxWeightChange = value; OnPropertyChanged(); Touched(); }
    }

    // ==================== KuCoin ====================
    public bool KucoinComponent
    {
        get => _config.IndexAlert.KucoinComponentChange;
        set { _config.IndexAlert.KucoinComponentChange = value; OnPropertyChanged(); Touched(); }
    }

    public bool KucoinWeight
    {
        get => _config.IndexAlert.KucoinWeightChange;
        set { _config.IndexAlert.KucoinWeightChange = value; OnPropertyChanged(); Touched(); }
    }
}
