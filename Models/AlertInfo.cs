using System;

namespace FundingRateMonitor.Models;

/// <summary>告警类型</summary>
public enum AlertType
{
    /// <summary>溢价（点差）预警</summary>
    Premium,
    /// <summary>资金费告警（绝对值/变动/翻转）</summary>
    FundingRate,
    /// <summary>跨所价差</summary>
    CrossSpread,
    /// <summary>其他</summary>
    Other
}

/// <summary>结构化告警信息，用于飞书卡片推送</summary>
public class AlertInfo
{
    public AlertType Type { get; set; } = AlertType.Other;
    public string Symbol { get; set; } = "";
    public string Exchange { get; set; } = "";
    /// <summary>触发条件（如 点差 ≥ 0.30%）</summary>
    public string Condition { get; set; } = "";
    /// <summary>当前值（如 +0.40%）</summary>
    public string Current { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;
}