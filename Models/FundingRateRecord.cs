using System;

namespace FundingRateMonitor.Models;

public class FundingRateRecord
{
    public string Exchange { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public decimal FundingRate { get; set; }
    public decimal? NextFundingRate { get; set; }
    public decimal? FundingRateCap { get; set; }
    public int SettlementInterval { get; set; } = 8;
    public DateTime NextSettlementTime { get; set; }
    public DateTime ReceivedAt { get; set; } = DateTime.Now;
}

public class FundingRateRow
{
    public DateTime ReceivedAt { get; set; }
    public decimal? BinanceRate { get; set; }
    public decimal? BybitRate { get; set; }
    public decimal? OkxRate { get; set; }
    public decimal? KucoinRate { get; set; }
    public int BinanceDirection { get; set; }
    public int BybitDirection { get; set; }
    public int OkxDirection { get; set; }
    public int KucoinDirection { get; set; }
    public decimal? BinanceDiff { get; set; }
    public decimal? BybitDiff { get; set; }
    public decimal? OkxDiff { get; set; }
    public decimal? KucoinDiff { get; set; }
    /// <summary>行级模式开关，由 CoinSlot 同步</summary>
    public bool ShowDiff { get; set; }
}

public class SettlementRecord
{
    public string Symbol { get; set; } = string.Empty;
    public DateTime SettlementTime { get; set; }
    public string Exchange { get; set; } = string.Empty;
    public decimal FundingRate { get; set; }
}
