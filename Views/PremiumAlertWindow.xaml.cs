using System.Windows;
using System.Windows.Controls;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Views;

public partial class PremiumAlertWindow : Window
{
    private readonly CoinSlot _slot;

    public PremiumAlertWindow(CoinSlot slot)
    {
        InitializeComponent();
        _slot = slot;
        TitleText.Text = "点差提醒 - " + slot.Symbol;

        BinanceGeBox.Text = slot.BinancePremiumGe?.ToString("0.00") ?? "";
        BinanceLeBox.Text = slot.BinancePremiumLe?.ToString("0.00") ?? "";
        BybitGeBox.Text = slot.BybitPremiumGe?.ToString("0.00") ?? "";
        BybitLeBox.Text = slot.BybitPremiumLe?.ToString("0.00") ?? "";
        OkxGeBox.Text = slot.OkxPremiumGe?.ToString("0.00") ?? "";
        OkxLeBox.Text = slot.OkxPremiumLe?.ToString("0.00") ?? "";
        KucoinGeBox.Text = slot.KucoinPremiumGe?.ToString("0.00") ?? "";
        KucoinLeBox.Text = slot.KucoinPremiumLe?.ToString("0.00") ?? "";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _slot.BinancePremiumGe = ParseBox(BinanceGeBox);
        _slot.BinancePremiumLe = ParseBox(BinanceLeBox);
        _slot.BybitPremiumGe = ParseBox(BybitGeBox);
        _slot.BybitPremiumLe = ParseBox(BybitLeBox);
        _slot.OkxPremiumGe = ParseBox(OkxGeBox);
        _slot.OkxPremiumLe = ParseBox(OkxLeBox);
        _slot.KucoinPremiumGe = ParseBox(KucoinGeBox);
        _slot.KucoinPremiumLe = ParseBox(KucoinLeBox);
        Close();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        BinanceGeBox.Text = BinanceLeBox.Text = "";
        BybitGeBox.Text = BybitLeBox.Text = "";
        OkxGeBox.Text = OkxLeBox.Text = "";
        KucoinGeBox.Text = KucoinLeBox.Text = "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static decimal? ParseBox(TextBox box)
    {
        var text = box.Text.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return decimal.TryParse(text, out var v) ? v : null;
    }
}
