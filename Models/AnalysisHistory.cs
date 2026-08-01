using System;
using System.Collections.Generic;

namespace FundingRateMonitor.Models;

/// <summary>币种分析历史记录</summary>
public class AnalysisHistory
{
    public int Id { get; set; }
    public string Symbol { get; set; } = "";
    public int Score { get; set; }
    public string Summary { get; set; } = "";
    public string Conclusion { get; set; } = "";
    public double Price { get; set; }
    public double Change24h { get; set; }
    public DateTime CreatedAt { get; set; }
}