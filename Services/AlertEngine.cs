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

    /// <summary>触发告警时回调</summary>
    public event Action<string, string>? OnAlert;

    public AlertEngine(AlertRuleConfig config)
    {
        _config = config;
    }

    public List<string> CheckAndAlert(string symbol, string exchange, decimal rate, CoinSlot? slot = null)
    {
        var alerts = new List<string>();
        if (rate == 0) return alerts;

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
            alerts.Add($"[{exchange}] {symbol} 费率 {rate:0.00} 超过阈值 ±{_config.AbsoluteThreshold:0.00}");
        }

        // 2. 变动幅度（使用独立或全局阈值）
        if (changeEnabled && _lastRates.TryGetValue(key, out var last) && !isReconnected)
        {
            var change = Math.Abs(rate - last.Rate);
            if (change >= changeThreshold)
            {
                var dir = rate > last.Rate ? "↑" : "↓";
                alerts.Add($"[{exchange}] {symbol} 费率变动 {dir}{change:0.0000}: {last.Rate:0.0000} → {rate:0.0000}");
            }
        }

        // 3. 正负翻转
        if (_config.SignFlipEnabled && _lastRates.TryGetValue(key, out var lastFlip))
        {
            if (Math.Sign(rate) != Math.Sign(lastFlip.Rate) && rate != 0 && lastFlip.Rate != 0)
            {
                alerts.Add($"[{exchange}] {symbol} 费率翻转: {lastFlip.Rate:0.00} → {rate:0.00}");
            }
        }

        _lastRates[key] = (rate, exchange);

        foreach (var alert in alerts)
        {
            OnAlert?.Invoke(symbol, alert);
            if (soundEnabled) PlayBeep();
        }

        return alerts;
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
            OnAlert?.Invoke(symbol, alert);
            if (_config.SoundNotify) PlayBeep();
            return alert;
        }

        return null;
    }

    private static void PlayBeep()
    {
        try
        {
            var path = System.IO.Path.Combine(
                System.AppDomain.CurrentDomain.BaseDirectory, "alert.wav");
            if (System.IO.File.Exists(path))
            {
                using var player = new SoundPlayer(path);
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