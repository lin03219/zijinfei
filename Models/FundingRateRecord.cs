using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FundingRateMonitor.Models;


/// <summary>历史费率行（INPC 支持：行内属性变化直接刷新界面，避免整行重建）</summary>
public partial class FundingRateRow : ObservableObject
{
    [ObservableProperty] private DateTime _receivedAt;
    [ObservableProperty] private decimal? _binanceRate;
    [ObservableProperty] private decimal? _bybitRate;
    [ObservableProperty] private decimal? _okxRate;
    [ObservableProperty] private decimal? _kucoinRate;
    [ObservableProperty] private int _binanceDirection;
    [ObservableProperty] private int _bybitDirection;
    [ObservableProperty] private int _okxDirection;
    [ObservableProperty] private int _kucoinDirection;
    [ObservableProperty] private decimal? _binanceDiff;
    [ObservableProperty] private decimal? _bybitDiff;
    [ObservableProperty] private decimal? _okxDiff;
    [ObservableProperty] private decimal? _kucoinDiff;
    /// <summary>行级模式开关，由 CoinSlot 同步</summary>
    [ObservableProperty] private bool _showDiff;
}

public class SettlementRecord
{
    public string Symbol { get; set; } = string.Empty;
    public DateTime SettlementTime { get; set; }
    public string Exchange { get; set; } = string.Empty;
    public decimal FundingRate { get; set; }
}
