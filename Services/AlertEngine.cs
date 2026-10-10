using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 告警引擎：检查费率变化是否触发告警规则
/// </summary>
public class AlertEngine
{
    private readonly AlertRuleConfig _config;
    private readonly Dictionary<string, (decimal Rate, string Exchange)> _lastRates = new();
    private readonly HashSet<string> _reconnectedKeys = new(); // 重连后首次跳过变动检测

    /// <summary>触发告警时回调（携带结构化信息，供飞书卡片推送）</summary>
    public event Action<AlertInfo>? OnAlert;

    public AlertEngine(AlertRuleConfig config)
    {
        _config = config;
    }

    public List<string> CheckAndAlert(string symbol, string exchange, decimal rate, CoinSlot? slot = null)
    {
        var alerts = new List<(AlertInfo Info, string Msg)>();
        if (rate == 0) return alerts.Select(x => x.Msg).ToList();

        // 坑位独立配置（优先级高于全局）
        var soundEnabled = _config.SoundNotify;
        var changeEnabled = _config.ChangeThresholdEnabled;
        var changeThreshold = _config.ChangeThreshold;

        if (slot != null)
        {
            switch (exchange)
            {
                case "币安":
                    soundEnabled = slot.BinanceAlertSound;
                    changeThreshold = slot.BinanceAlertThreshold;
                    break;
                case "BIT":
                    soundEnabled = slot.BybitAlertSound;
                    changeThreshold = slot.BybitAlertThreshold;
                    break;
                case "OK":
                    soundEnabled = slot.OkxAlertSound;
                    changeThreshold = slot.OkxAlertThreshold;
                    break;
                case "KU":
                    soundEnabled = slot.KucoinAlertSound;
                    changeThreshold = slot.KucoinAlertThreshold;
                    break;
            }
            changeEnabled = changeThreshold > 0;
        }

        var key = $"{symbol}_{exchange}";
        var isReconnected = _reconnectedKeys.Remove(key); // 重连后首次跳过变动检测

        // 1. 绝对值阈值
        if (_config.AbsoluteThresholdEnabled && Math.Abs(rate) >= _config.AbsoluteThreshold)
        {
            alerts.Add((new AlertInfo
            {
                Type = AlertType.FundingRate,
                Symbol = symbol,
                Exchange = exchange,
                Condition = $"费率绝对值 ≥ {_config.AbsoluteThreshold:0.00}%",
                Current = $"{rate:+0.00;-0.00}%"
            }, $"[{exchange}] {symbol} 费率 {rate:0.00} 超过阈值 ±{_config.AbsoluteThreshold:0.00}"));
        }

        // 2. 变动幅度（使用独立或全局阈值）
        if (changeEnabled && _lastRates.TryGetValue(key, out var last) && !isReconnected)
        {
            var change = Math.Abs(rate - last.Rate);
            if (change >= changeThreshold)
            {
                var dir = rate > last.Rate ? "↑" : "↓";
                alerts.Add((new AlertInfo
                {
                    Type = AlertType.FundingRate,
                    Symbol = symbol,
                    Exchange = exchange,
                    Condition = $"相邻两次变动 ≥ {changeThreshold:0.0000}",
                    Current = $"{last.Rate:0.0000} → {rate:0.0000} {dir}"
                }, $"[{exchange}] {symbol} 费率变动 {dir}{change:0.0000}: {last.Rate:0.0000} → {rate:0.0000}"));
            }
        }

        // 3. 正负翻转
        if (_config.SignFlipEnabled && _lastRates.TryGetValue(key, out var lastFlip))
        {
            if (Math.Sign(rate) != Math.Sign(lastFlip.Rate) && rate != 0 && lastFlip.Rate != 0)
            {
                alerts.Add((new AlertInfo
                {
                    Type = AlertType.FundingRate,
                    Symbol = symbol,
                    Exchange = exchange,
                    Condition = "正负翻转",
                    Current = $"{lastFlip.Rate:0.00} → {rate:0.00}"
                }, $"[{exchange}] {symbol} 费率翻转: {lastFlip.Rate:0.00} → {rate:0.00}"));
            }
        }

        _lastRates[key] = (rate, exchange);

        foreach (var (info, msg) in alerts)
        {
            OnAlert?.Invoke(info);
            if (soundEnabled) PlayBeep();
        }

        return alerts.Select(x => x.Msg).ToList();
    }

    /// <summary>重连后标记所有现有键，下次变动检测跳过（避免断连期间真实变动被误报）</summary>
    public void MarkAllReconnected()
    {
        foreach (var key in _lastRates.Keys)
            _reconnectedKeys.Add(key);
    }

    /// <summary>跨所价差检查</summary>
    public string? CheckCrossExchangeSpread(string symbol, Dictionary<string, decimal> rates)
    {
        if (!_config.CrossExchangeSpreadEnabled || rates.Count < 2) return null;

        var validRates = rates.Where(r => r.Value != 0).ToList();
        if (validRates.Count < 2) return null;

        var max = validRates.MaxBy(r => r.Value);
        var min = validRates.MinBy(r => r.Value);
        var spread = max.Value - min.Value;

        if (spread >= _config.CrossExchangeSpreadThreshold)
        {
            var alert = $"{symbol} 跨所价差 {spread:0.00}: {max.Key}={max.Value:0.00} vs {min.Key}={min.Value:0.00}";
            OnAlert?.Invoke(new AlertInfo
            {
                Type = AlertType.CrossSpread,
                Symbol = symbol,
                Exchange = $"{max.Key} vs {min.Key}",
                Condition = $"四所间差值 ≥ {_config.CrossExchangeSpreadThreshold:0.00}%",
                Current = $"{spread:+0.00;-0.00}%"
            });
            if (_config.SoundNotify) PlayBeep();
            return alert;
        }

        return null;
    }

    // 溢价（点差）预警：比较界面显示的溢价值（显示值 = -实际溢价）
    // 条件命中后按冷却间隔持续提醒，离开条件区间后重置计时
    private readonly Dictionary<string, DateTime> _premiumAlertTimes = new();

    public string? CheckPremiumAndAlert(string symbol, string exchange, decimal premium, CoinSlot? slot = null, int repeatIntervalSec = 60)
    {
        decimal? ge = null, le = null;
        if (slot != null)
        {
            switch (exchange)
            {
                case "币安": ge = slot.BinancePremiumGe; le = slot.BinancePremiumLe; break;
                case "BIT": ge = slot.BybitPremiumGe; le = slot.BybitPremiumLe; break;
                case "OK": ge = slot.OkxPremiumGe; le = slot.OkxPremiumLe; break;
                case "KU": ge = slot.KucoinPremiumGe; le = slot.KucoinPremiumLe; break;
            }
        }
        if (!ge.HasValue && !le.HasValue) return null;

        var key = $"{symbol}_{exchange}";
        var geHit = ge.HasValue && premium >= ge.Value;
        var leHit = le.HasValue && premium <= le.Value;

        // 离开条件区间：重置计时，下次命中立即提醒
        if (!geHit && !leHit)
        {
            _premiumAlertTimes.Remove(key);
            return null;
        }

        // 持续命中：按设置的提醒间隔重复（默认 60 秒一次，最小 5 秒）
        var intervalSec = Math.Max(5, repeatIntervalSec);
        if (_premiumAlertTimes.TryGetValue(key, out var last) &&
            (DateTime.Now - last).TotalSeconds < intervalSec)
            return null;
        _premiumAlertTimes[key] = DateTime.Now;

        var parts = new List<string>();
        if (geHit) parts.Add($"点差≥{ge:0.00}%");
        if (leHit) parts.Add($"点差≤{le:0.00}%");
        var msg = $"[{exchange}] {symbol} 溢价提醒: {string.Join(" / ", parts)}（当前 {premium:+0.00;-0.00}%）";
        OnAlert?.Invoke(new AlertInfo
        {
            Type = AlertType.Premium,
            Symbol = symbol,
            Exchange = exchange,
            Condition = string.Join(" / ", parts),
            Current = $"{premium:+0.00;-0.00}%"
        });
        if (_config.SoundNotify) PlayBeep();
        return msg;
    }

    private static void PlayBeep()
    {
        try
        {
            // 优先程序目录的 alert.wav，没有就用 exe 内嵌的那份
            using var s = AppResources.Open("alert.wav");
            if (s != null)
            {
                using var player = new SoundPlayer(s);
                player.Load();   // 先同步读进内存，这样流关掉后还能播
                player.Play();
            }
            else
            {
                SystemSounds.Exclamation.Play();
            }
        }
        catch { SystemSounds.Exclamation.Play(); }
    }
}
