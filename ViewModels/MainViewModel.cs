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
    // 只显示版本号，不带时间（保证底部状态栏宽度不变，四个交易所状态不被挤压）
    public string AppVersion => string.Format("v{0}.{1}.{2}",
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Major ?? 1,
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Minor ?? 0,
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.Build ?? 1);
    [ObservableProperty] private string _reqInfo = string.Empty;
    [ObservableProperty] private string _infoLog = string.Empty;
    [ObservableProperty] private bool _topMost;
    [ObservableProperty] private string? _swapSourceSymbol;
    [ObservableProperty] private string? _swapTargetSymbol;
    [ObservableProperty] private string _swapHint = string.Empty;

    // 拖拽互换状态变化：同步坑位高亮与提示文字
    partial void OnSwapSourceSymbolChanged(string? value)
    {
        foreach (var s in Slots) s.IsSwapSource = s.Symbol == value;
        if (SwapTargetSymbol != null && SwapTargetSymbol != value) SwapTargetSymbol = null;
        SwapHint = string.IsNullOrEmpty(value)
            ? string.Empty
            : "按住标题栏拖动，松开在目标坑位完成互换（Esc 取消）";
    }

    partial void OnSwapTargetSymbolChanged(string? value)
    {
        foreach (var s in Slots) s.IsSwapTarget = s.Symbol == value;
    }

    public ObservableCollection<CoinSlot> Slots => _exchangeManager.Slots;
    public ObservableCollection<string> LogHistory { get; } = new();
    private bool _logViewerOpen;

    public MainViewModel(AppConfig config, ExchangeManager exchangeManager, DatabaseService db)
    {
        _config = config;
        _exchangeManager = exchangeManager;
        _db = db;

        InitIndexAlert();       // 指数成分变化的飞书提醒（后台定时检测，间隔在设置里配）
        InitDbMaintenance();    // 数据库维护：启动时 + 每 6 小时检查，清过期的链上明细并回收磁盘

        _exchangeManager.OnLog += msg => Application.Current?.Dispatcher.BeginInvoke(() =>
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
        timer.Elapsed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() =>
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
        if (SwapSourceSymbol == symbol) SwapSourceSymbol = null;
        _exchangeManager.RemoveSymbol(symbol);
    }

    // 坑位互换：交换后清空交换模式
    public void SwapSlots(string symbolA, string symbolB)
    {
        _exchangeManager.SwapSlots(symbolA, symbolB);
        SwapSourceSymbol = null;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var vm = new SettingsViewModel(_config);
        // 记录上限保存后立即对所有坑位生效（含裁剪），无需重启或重推币
        vm.OnMaxRateRowsLimitChanged += limit => _exchangeManager.SetMaxRows(limit);
        // 数据源开关保存后立刻重连现有坑位 —— 那四个开关只在「往坑位加币」那一刻被读一次，
        // 不重连的话关掉一家得等重启才看得出来（2026-10-09）
        vm.OnDataSourceChanged += () => _exchangeManager.ReapplyDataSources();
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

    /// <summary>打开「指数成分」窗口（坑位按钮用，指定币种）。</summary>
    [RelayCommand]
    private void OpenSlotIndex(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return;
        new Views.IndexConstituentsWindow(symbol.ToUpperInvariant().Trim(), _config)
        {
            Owner = Application.Current.MainWindow
        }.Show();
    }

    /// <summary>顶部入口：用输入框里的币种查指数成分；输入框空着也允许打开（窗口里有输入框）。</summary>
    [RelayCommand]
    private void OpenIndexFromInput()
    {
        var sym = (InputSymbol ?? "").Trim().ToUpperInvariant();
        new Views.IndexConstituentsWindow(sym, _config)
        {
            Owner = Application.Current.MainWindow
        }.Show();
    }

    /// <summary>打开链上大额转账监控窗口（可带币种聚焦）</summary>
    [RelayCommand]
    private void OpenChainMonitor(string? symbol)
    {
        var svc = _exchangeManager.ChainMonitor;
        if (svc == null)
        {
            MessageBox.Show("链上监控未启用。", "链上监控", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new Views.ChainMonitorWindow(svc, symbol)
        {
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
        win.Owner = Application.Current?.MainWindow;
        win.Show();
    }
}
