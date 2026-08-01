using CommunityToolkit.Mvvm.ComponentModel;

namespace FundingRateMonitor.Models;

public partial class CoinDetailRow : ObservableObject
{
    [ObservableProperty] private string _exchange = "";
    [ObservableProperty] private string _spotVolume = "—";
    [ObservableProperty] private string _contractVolume = "—";
    [ObservableProperty] private string _openInterest = "—";
    [ObservableProperty] private string _oiLongShort = "--";
    [ObservableProperty] private string _crossMargin = "";
    [ObservableProperty] private string _isolatedMargin = "";
    [ObservableProperty] private string _currentRate = "—";
    [ObservableProperty] private string _settlementInterval = "—";
    [ObservableProperty] private string _withdrawOn = "";
    [ObservableProperty] private string _withdrawOff = "";
    [ObservableProperty] private string _depositOn = "";
    [ObservableProperty] private string _depositOff = "";
    [ObservableProperty] private string _spotPrice = "—";
    [ObservableProperty] private string _markPrice = "—";
}
