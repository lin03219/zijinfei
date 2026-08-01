using System;
using System.Windows;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using FundingRateMonitor.ViewModels;

namespace FundingRateMonitor.Views;

public partial class CoinDetailWindow : Window
{
    private readonly CoinDetailViewModel _vm;

    public CoinDetailWindow(string symbol, CoinSlot? slot = null, AppConfig? config = null)
    {
        InitializeComponent();
        var dbPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fundingrate.db");
        var db = new DatabaseService(dbPath);
        _vm = new CoinDetailViewModel(db, config);
        DataContext = _vm;
        Tag = symbol;
        Loaded += async (_, _) => await _vm.LoadAsync(symbol, slot);
        Owner = Application.Current.MainWindow;
    }
}
