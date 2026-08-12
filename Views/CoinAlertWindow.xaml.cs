using System.Media;
using System.Windows;
using System.Windows.Controls;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Views;

public partial class CoinAlertWindow : Window
{
    private readonly CoinSlot _slot;
    private readonly int _exIndex; // 0=Binance, 1=Bybit, 2=OKX, 3=KuCoin
    private readonly string _exName;

    private static readonly string[] ExNames = { "Binance", "Bybit", "OKX", "KuCoin" };

    public CoinAlertWindow(CoinSlot slot, string exchangeTag)
    {
        InitializeComponent();
        _slot = slot;

        // Map exchange tag to index
        if (exchangeTag.Contains("B") && exchangeTag.Length <= 4) _exIndex = 1; // BIT
        else if (exchangeTag == "OK") _exIndex = 2;
        else if (exchangeTag == "KU") _exIndex = 3;
        else _exIndex = 0; // default Binance
        _exName = exchangeTag;

        // Read from slot
        switch (_exIndex)
        {
            case 0:
                SoundCheck.IsChecked = slot.BinanceAlertSound;
                ThreshCheck.IsChecked = slot.BinanceAlertThreshold > 0;
                ThreshBox.Text = slot.BinanceAlertThreshold.ToString("0.0000");
                CycleCheck.IsChecked = slot.BinanceCycleChangeNotify;
                break;
            case 1:
                SoundCheck.IsChecked = slot.BybitAlertSound;
                ThreshCheck.IsChecked = slot.BybitAlertThreshold > 0;
                ThreshBox.Text = slot.BybitAlertThreshold.ToString("0.0000");
                CycleCheck.IsChecked = slot.BybitCycleChangeNotify;
                break;
            case 2:
                SoundCheck.IsChecked = slot.OkxAlertSound;
                ThreshCheck.IsChecked = slot.OkxAlertThreshold > 0;
                ThreshBox.Text = slot.OkxAlertThreshold.ToString("0.0000");
                CycleCheck.IsChecked = slot.OkxCycleChangeNotify;
                break;
            case 3:
                SoundCheck.IsChecked = slot.KucoinAlertSound;
                ThreshCheck.IsChecked = slot.KucoinAlertThreshold > 0;
                ThreshBox.Text = slot.KucoinAlertThreshold.ToString("0.0000");
                CycleCheck.IsChecked = slot.KucoinCycleChangeNotify;
                break;
        }

        TitleText.Text = slot.Symbol + " \u00b7 " + _exName;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        var sound = SoundCheck.IsChecked == true;
        var threshEnabled = ThreshCheck.IsChecked == true;
        var cycle = CycleCheck.IsChecked == true;
        decimal thresh = 0;
        decimal.TryParse(ThreshBox.Text, out thresh);

        switch (_exIndex)
        {
            case 0:
                _slot.BinanceAlertSound = sound;
                _slot.BinanceAlertThreshold = threshEnabled ? thresh : 0;
                _slot.BinanceCycleChangeNotify = cycle;
                break;
            case 1:
                _slot.BybitAlertSound = sound;
                _slot.BybitAlertThreshold = threshEnabled ? thresh : 0;
                _slot.BybitCycleChangeNotify = cycle;
                break;
            case 2:
                _slot.OkxAlertSound = sound;
                _slot.OkxAlertThreshold = threshEnabled ? thresh : 0;
                _slot.OkxCycleChangeNotify = cycle;
                break;
            case 3:
                _slot.KucoinAlertSound = sound;
                _slot.KucoinAlertThreshold = threshEnabled ? thresh : 0;
                _slot.KucoinCycleChangeNotify = cycle;
                break;
        }

        SystemSounds.Beep.Play();
        this.Close();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        SoundCheck.IsChecked = false;
        ThreshCheck.IsChecked = true;
        ThreshBox.Text = "0.0001";
        CycleCheck.IsChecked = false;
    }
}