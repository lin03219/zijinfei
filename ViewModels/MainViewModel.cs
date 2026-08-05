using System;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using FundingRateMonitor.Views;

namespace FundingRateMonitor.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly AppConfig _config;
    private readonly ExchangeManager _exchangeManager;
    private readonly DatabaseService _db;

    [ObservableProperty] private string _inputSymbol = string.Empty;
    [ObservableProperty] private string _currentTime = DateTime.Now.ToString("MM-dd HH:mm:ss");
    [ObservableProperty] private string _binanceStatus = "—";
    [ObservableProperty] private string _bybitStatus = "—";
    [ObservableProperty] private string _okxStatus = "—";
    [ObservableProperty] private string _kucoinStatus = "—";
    public string AppVersion => string.Format("v{0}.{1}.{2}",
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Major ?? 1,
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Minor ?? 0,
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Build ?? 1);
    [ObservableProperty] private string _reqInfo = string.Empty;
    [ObservableProperty] private string _infoLog = string.Empty;
    [ObservableProperty] private bool _topMost;

    public ObservableCollection<CoinSlot> Slots => _exchangeManager.Slots;
    public ObservableCollection<string> LogHistory { get; } = new();
    private bool _logViewerOpen;

    public MainViewModel(AppConfig config, ExchangeManager exchangeManager, DatabaseService db)
    {
        _config = config;
        _exchangeManager = exchangeManager;
        _db = db;

        _exchangeManager.OnLog += msg => Application.Current?.Dispatcher.Invoke(() =>
        {
            if (msg.Contains("[币安]")) BinanceStatus = msg;
            else if (msg.Contains("[BIT]")) BybitStatus = msg;
            else if (msg.Contains("[OK]")) OkxStatus = msg;
            else if (msg.Contains("[KU]")) KucoinStatus = msg;
            else if (!msg.StartsWith("[公告]")) InfoLog = msg;
            LogHistory.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            while (LogHistory.Count > 500) LogHistory.RemoveAt(0);
        });

        var timer = new System.Timers.Timer(1000);
        timer.Elapsed += (_, _) => Application.Current?.Dispatcher.Invoke(() =>
        {
            CurrentTime = DateTime.Now.ToString("MM-dd HH:mm:ss");
            ReqInfo = "币安 " + _exchangeManager.BinanceReqPerMin + "/min(上限1200) | KU " + _exchangeManager.KucoinReqPerMin + "/min(上限600)";
        });
        timer.Start();
    }

    [RelayCommand]
    private void AddSymbol()
    {
        var sym = InputSymbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;
        _exchangeManager.AddSymbol(sym);
        InputSymbol = string.Empty;
    }

    [RelayCommand]
    private void RemoveSymbol(string symbol)
    {
        _exchangeManager.RemoveSymbol(symbol);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var vm = new SettingsViewModel(_config);
        // 记录上限保存后立即对所有坑位生效（含裁剪），无需重启或重推币
        vm.OnMaxRateRowsLimitChanged += limit => _exchangeManager.SetMaxRows(limit);
        new Views.SettingsWindow { DataContext = vm, Owner = Application.Current.MainWindow }.ShowDialog();
    }

    [RelayCommand]
    private void OpenAlertConfig()
    {
        var vm = new AlertConfigViewModel(_config.AlertRules);
        new Views.AlertConfigWindow { DataContext = vm, Owner = Application.Current.MainWindow }.ShowDialog();
        if (vm.Saved) { _config.AlertRules = vm.Config; ConfigService.Save(_config); }
    }

    [RelayCommand]
    private void OpenHistory()
    {
        new Views.HistoryWindow { DataContext = new HistoryViewModel(_config), Owner = Application.Current.MainWindow }.ShowDialog();
    }

    [RelayCommand]
    private void OpenCoinAnalysis() => OpenSlotAnalysis("");

    [RelayCommand]
    private void OpenSlotAnalysis(string symbol)
    {
        new Views.CoinAnalysisWindow
        {
            DataContext = new CoinAnalysisViewModel(_db, symbol ?? "", "analyze"),
            Owner = Application.Current.MainWindow
        }.ShowDialog();
    }

    [RelayCommand]
    private void OpenSlotHolder(string symbol)
    {
        new Views.CoinAnalysisWindow
        {
            DataContext = new CoinAnalysisViewModel(_db, symbol ?? "", "holder"),
            Owner = Application.Current.MainWindow
        }.ShowDialog();
    }

    [RelayCommand]
    private void OpenSlotHistory(string symbol)
    {
        new Views.HistoryWindow
        {
            DataContext = new HistoryViewModel(_config, symbol ?? "", true),
            Owner = Application.Current.MainWindow
        }.ShowDialog();
    }

    [RelayCommand]
    private void ToggleTopMost()
    {
        TopMost = !TopMost;
        if (Application.Current.MainWindow is Window w)
            w.Topmost = TopMost;
    }

    [RelayCommand]
    private void OpenLogViewer()
    {
        if (_logViewerOpen) return;
        _logViewerOpen = true;
        var win = new LogViewerWindow(LogHistory, () => ReqInfo);
        win.Closed += (_, _) => _logViewerOpen = false;
        win.Show();
    }
}
