using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.ViewModels;

public partial class AlertConfigViewModel : ObservableObject
{
    public AlertRuleConfig Config { get; }
    public bool Saved { get; private set; }

    [ObservableProperty] private bool _absoluteEnabled;
    [ObservableProperty] private decimal _absoluteThreshold;
    [ObservableProperty] private bool _changeEnabled;
    [ObservableProperty] private decimal _changeThreshold;
    [ObservableProperty] private bool _signFlipEnabled;
    [ObservableProperty] private bool _crossSpreadEnabled;
    [ObservableProperty] private decimal _crossSpreadThreshold;
    [ObservableProperty] private bool _cooldownEnabled;
    [ObservableProperty] private int _cooldownSeconds;
    [ObservableProperty] private bool _settlementEnabled;
    [ObservableProperty] private int _settlementMinutes;
    [ObservableProperty] private bool _specifiedCoinsEnabled;
    [ObservableProperty] private bool _exchangeFilterEnabled;
    [ObservableProperty] private bool _binanceAlert;
    [ObservableProperty] private bool _bybitAlert;
    [ObservableProperty] private bool _okxAlert;
    [ObservableProperty] private bool _kucoinAlert;
    [ObservableProperty] private string _specifiedCoins = string.Empty;
    [ObservableProperty] private bool _popupNotify;
    [ObservableProperty] private bool _soundNotify;
    [ObservableProperty] private int _soundVolume;

    public AlertConfigViewModel(AlertRuleConfig config)
    {
        Config = config;
        AbsoluteEnabled = config.AbsoluteThresholdEnabled;
        AbsoluteThreshold = config.AbsoluteThreshold;
        ChangeEnabled = config.ChangeThresholdEnabled;
        ChangeThreshold = config.ChangeThreshold;
        SignFlipEnabled = config.SignFlipEnabled;
        CrossSpreadEnabled = config.CrossExchangeSpreadEnabled;
        CrossSpreadThreshold = config.CrossExchangeSpreadThreshold;
        CooldownEnabled = config.CooldownEnabled;
        CooldownSeconds = config.CooldownSeconds;
        SettlementEnabled = config.SettlementReminderEnabled;
        SettlementMinutes = config.SettlementReminderMinutes;
        SpecifiedCoinsEnabled = config.SpecifiedCoinsEnabled;
        SpecifiedCoins = config.SpecifiedCoins;
        ExchangeFilterEnabled = config.ExchangeFilterEnabled;
        BinanceAlert = config.BinanceAlert;
        BybitAlert = config.BybitAlert;
        OkxAlert = config.OkxAlert;
        KucoinAlert = config.KucoinAlert;
        PopupNotify = config.PopupNotify;
        SoundNotify = config.SoundNotify;
        SoundVolume = config.SoundVolume;
    }

    [RelayCommand]
    private void SelectCoins()
    {
        // 多选币种窗口（简单实现）
        System.Windows.MessageBox.Show("选择指定币种（功能开发中）", "指定币种",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    [RelayCommand]
    private void Save()
    {
        Config.AbsoluteThresholdEnabled = AbsoluteEnabled;
        Config.AbsoluteThreshold = AbsoluteThreshold;
        Config.ChangeThresholdEnabled = ChangeEnabled;
        Config.ChangeThreshold = ChangeThreshold;
        Config.SignFlipEnabled = SignFlipEnabled;
        Config.CrossExchangeSpreadEnabled = CrossSpreadEnabled;
        Config.CrossExchangeSpreadThreshold = CrossSpreadThreshold;
        Config.CooldownEnabled = CooldownEnabled;
        Config.CooldownSeconds = CooldownSeconds;
        Config.SettlementReminderEnabled = SettlementEnabled;
        Config.SettlementReminderMinutes = SettlementMinutes;
        Config.SpecifiedCoinsEnabled = SpecifiedCoinsEnabled;
        Config.SpecifiedCoins = SpecifiedCoins;
        Config.ExchangeFilterEnabled = ExchangeFilterEnabled;
        Config.BinanceAlert = BinanceAlert;
        Config.BybitAlert = BybitAlert;
        Config.OkxAlert = OkxAlert;
        Config.KucoinAlert = KucoinAlert;
        Config.PopupNotify = PopupNotify;
        Config.SoundNotify = SoundNotify;
        Config.SoundVolume = SoundVolume;
        Saved = true;

        if (System.Windows.Application.Current.Windows.OfType<System.Windows.Window>()
            .FirstOrDefault(w => w is Views.AlertConfigWindow) is Views.AlertConfigWindow aw)
            aw.DialogResult = true;
    }

    [RelayCommand]
    private void ResetDefaults()
    {
        AbsoluteEnabled = true;
        AbsoluteThreshold = 0.50m;
        ChangeEnabled = true;
        ChangeThreshold = 0.10m;
        SignFlipEnabled = true;
        CrossSpreadEnabled = true;
        CrossSpreadThreshold = 0.05m;
        CooldownEnabled = true;
        CooldownSeconds = 60;
        SettlementEnabled = true;
        SettlementMinutes = 5;
        SpecifiedCoinsEnabled = false;
        SpecifiedCoins = string.Empty;
        ExchangeFilterEnabled = false;
        BinanceAlert = true;
        BybitAlert = true;
        OkxAlert = true;
        KucoinAlert = true;
        PopupNotify = true;
        SoundNotify = true;
        SoundVolume = 80;
    }
}