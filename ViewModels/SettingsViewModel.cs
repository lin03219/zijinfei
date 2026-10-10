using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using System.Linq;

namespace FundingRateMonitor.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly AppConfig _config;

    [ObservableProperty] private double _binancePollingInterval;
    [ObservableProperty] private double _kucoinPollingInterval;
    [ObservableProperty] private double _kucoinPremiumPollingInterval;
    [ObservableProperty] private int _maxRateRows;
    [ObservableProperty] private bool _proxyEnabled;
    [ObservableProperty] private string _proxyAddress = "127.0.0.1:7890";

    /// <summary>「测试」按钮的结果文字（连通 / 耗时 / 失败原因）。</summary>
    [ObservableProperty] private string _proxyTestResult = "";
    [ObservableProperty] private bool _binanceEnabled;
    [ObservableProperty] private bool _bybitEnabled;
    [ObservableProperty] private bool _okxEnabled;
    [ObservableProperty] private bool _kucoinEnabled;
    [ObservableProperty] private string _binanceApiKey = "";
    [ObservableProperty] private string _binanceApiSecret = "";
    [ObservableProperty] private string _bybitApiKey = "";
    [ObservableProperty] private string _bybitApiSecret = "";
    [ObservableProperty] private string _okxApiKey = "";
    [ObservableProperty] private string _okxApiSecret = "";
    [ObservableProperty] private string _okxPassphrase = "";
    [ObservableProperty] private string _kucoinApiKey = "";
    [ObservableProperty] private string _kucoinApiSecret = "";
    [ObservableProperty] private string _gateApiKey = "";
    [ObservableProperty] private string _gateApiSecret = "";
    [ObservableProperty] private string _bitgetApiKey = "";
    [ObservableProperty] private string _bitgetApiSecret = "";

    [ObservableProperty] private bool _soundNotify;
    [ObservableProperty] private int _soundVolume;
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
    [ObservableProperty] private bool _feishuReminderEnabled;
    [ObservableProperty] private string _feishuWebhook = "";
    [ObservableProperty] private string _feishuWebhookSecret = "";
    [ObservableProperty] private int _feishuReminderInterval = 60;
    [ObservableProperty] private int _settlementMinutes;

    [ObservableProperty] private bool _binanceSettleEnabled;
    [ObservableProperty] private double _binanceSettleInterval = 1;
    [ObservableProperty] private string _binanceSettleStartMin = "";
    [ObservableProperty] private string _binanceSettleStartSec = "00";
    [ObservableProperty] private string _binanceSettleEndMin = "";
    [ObservableProperty] private string _binanceSettleEndSec = "00";
    [ObservableProperty] private bool _bybitSettleEnabled = true;
    [ObservableProperty] private double _bybitSettleInterval = 1;
    [ObservableProperty] private string _bybitSettleStartMin = "00";
    [ObservableProperty] private string _bybitSettleStartSec = "00";
    [ObservableProperty] private string _bybitSettleEndMin = "03";
    [ObservableProperty] private string _bybitSettleEndSec = "00";
    [ObservableProperty] private bool _okxSettleEnabled = true;
    [ObservableProperty] private double _okxSettleInterval = 1;
    [ObservableProperty] private string _okxSettleStartMin = "00";
    [ObservableProperty] private string _okxSettleStartSec = "00";
    [ObservableProperty] private string _okxSettleEndMin = "03";
    [ObservableProperty] private string _okxSettleEndSec = "00";
    [ObservableProperty] private bool _kucoinSettleEnabled = true;
    [ObservableProperty] private double _kucoinSettleInterval = 1;
    [ObservableProperty] private string _kucoinSettleStartMin = "";
    [ObservableProperty] private string _kucoinSettleStartSec = "";
    [ObservableProperty] private string _kucoinSettleEndMin = "";
    [ObservableProperty] private string _kucoinSettleEndSec = "";

        // 时间下拉选项（00-59）
    public List<string> TimeOptions { get; } = Enumerable.Range(0, 60).Select(i => i.ToString("D2")).ToList();

    public SettingsViewModel(AppConfig config)
    {
        _config = config;
        BinancePollingInterval = config.BinancePollingInterval;
        KucoinPollingInterval = config.KucoinPollingInterval;
        KucoinPremiumPollingInterval = config.KucoinPremiumPollingInterval;
        MaxRateRows = config.MaxRateRows;
        ProxyEnabled = config.ProxyEnabled;
        ProxyAddress = config.ProxyAddress ?? "127.0.0.1:7890";
        BinanceEnabled = config.BinanceEnabled;
        BybitEnabled = config.BybitEnabled;
        OkxEnabled = config.OkxEnabled;
        KucoinEnabled = config.KucoinEnabled;
        BinanceApiKey = config.BinanceApiKey;
        BinanceApiSecret = config.BinanceApiSecret;
        BybitApiKey = config.BybitApiKey;
        BybitApiSecret = config.BybitApiSecret;
        OkxApiKey = config.OkxApiKey;
        OkxApiSecret = config.OkxApiSecret;
        OkxPassphrase = config.OkxPassphrase;
        KucoinApiKey = config.KucoinApiKey;
        KucoinApiSecret = config.KucoinApiSecret;
        GateApiKey = config.GateApiKey;
        GateApiSecret = config.GateApiSecret;
        BitgetApiKey = config.BitgetApiKey;
        BitgetApiSecret = config.BitgetApiSecret;

        var a = config.AlertRules;
        SoundNotify = a.SoundNotify;
        SoundVolume = a.SoundVolume;
        AbsoluteEnabled = a.AbsoluteThresholdEnabled;
        AbsoluteThreshold = a.AbsoluteThreshold;
        ChangeEnabled = a.ChangeThresholdEnabled;
        ChangeThreshold = a.ChangeThreshold;
        SignFlipEnabled = a.SignFlipEnabled;
        CrossSpreadEnabled = a.CrossExchangeSpreadEnabled;
        CrossSpreadThreshold = a.CrossExchangeSpreadThreshold;
        CooldownEnabled = a.CooldownEnabled;
        CooldownSeconds = a.CooldownSeconds;
        SettlementEnabled = a.SettlementReminderEnabled;
        SettlementMinutes = a.SettlementReminderMinutes;
        FeishuReminderEnabled = config.FeishuReminderEnabled;
        FeishuWebhook = config.FeishuWebhook ?? "";
        FeishuWebhookSecret = config.FeishuWebhookSecret ?? "";
        FeishuReminderInterval = config.FeishuReminderInterval;

        BinanceSettleEnabled = _config.BinanceSettlementPoll.Enabled;
        BinanceSettleInterval = _config.BinanceSettlementPoll.IntervalSeconds;
        BinanceSettleStartMin = _config.BinanceSettlementPoll.StartMinute.HasValue ? _config.BinanceSettlementPoll.StartMinute.Value.ToString("D2") : "";
        BinanceSettleStartSec = _config.BinanceSettlementPoll.StartSecond?.ToString("D2") ?? "00";
        BinanceSettleEndMin = _config.BinanceSettlementPoll.EndMinute.HasValue ? _config.BinanceSettlementPoll.EndMinute.Value.ToString("D2") : "";
        BinanceSettleEndSec = _config.BinanceSettlementPoll.EndSecond?.ToString("D2") ?? "00";
        BybitSettleEnabled = _config.BybitSettlementPoll.Enabled;
        BybitSettleInterval = _config.BybitSettlementPoll.IntervalSeconds;
        BybitSettleStartMin = _config.BybitSettlementPoll.StartMinute.HasValue ? _config.BybitSettlementPoll.StartMinute.Value.ToString("D2") : "";
        BybitSettleStartSec = _config.BybitSettlementPoll.StartSecond?.ToString("D2") ?? "00";
        BybitSettleEndMin = _config.BybitSettlementPoll.EndMinute.HasValue ? _config.BybitSettlementPoll.EndMinute.Value.ToString("D2") : "";
        BybitSettleEndSec = _config.BybitSettlementPoll.EndSecond?.ToString("D2") ?? "00";
        OkxSettleEnabled = _config.OkxSettlementPoll.Enabled;
        OkxSettleInterval = _config.OkxSettlementPoll.IntervalSeconds;
        OkxSettleStartMin = _config.OkxSettlementPoll.StartMinute.HasValue ? _config.OkxSettlementPoll.StartMinute.Value.ToString("D2") : "";
        OkxSettleStartSec = _config.OkxSettlementPoll.StartSecond?.ToString("D2") ?? "00";
        OkxSettleEndMin = _config.OkxSettlementPoll.EndMinute.HasValue ? _config.OkxSettlementPoll.EndMinute.Value.ToString("D2") : "";
        OkxSettleEndSec = _config.OkxSettlementPoll.EndSecond?.ToString("D2") ?? "00";
        KucoinSettleEnabled = _config.KucoinSettlementPoll.Enabled;
        KucoinSettleInterval = _config.KucoinSettlementPoll.IntervalSeconds;
        KucoinSettleStartMin = _config.KucoinSettlementPoll.StartMinute.HasValue ? _config.KucoinSettlementPoll.StartMinute.Value.ToString("D2") : "";
        KucoinSettleStartSec = _config.KucoinSettlementPoll.StartSecond?.ToString("D2") ?? "";
        KucoinSettleEndMin = _config.KucoinSettlementPoll.EndMinute.HasValue ? _config.KucoinSettlementPoll.EndMinute.Value.ToString("D2") : "";
        KucoinSettleEndSec = _config.KucoinSettlementPoll.EndSecond?.ToString("D2") ?? "";
    }

    public event Action? OnProxyConfigChanged;

    /// <summary>
    /// 数据源开关（币安 / BIT / OK / KU）变了。
    /// 这四个开关只在「往坑位加币」那一刻被读一次，改完必须重连现有坑位才生效 ——
    /// 否则关掉一家得等到重启才看得出来（2026-10-09）。
    /// </summary>
    public event Action? OnDataSourceChanged;

    /// <summary>记录上限变更通知（参数为最新上限）</summary>
    public event Action<int>? OnMaxRateRowsLimitChanged;

    // ==================== 链上监控 ====================
    // 直接读写 _config，所以不需要在 Load/Save 里各加一遍；改完立即生效
    public string EtherscanApiKey
    {
        get => _config.EtherscanApiKey;
        set { _config.EtherscanApiKey = value ?? ""; OnPropertyChanged(); }
    }

    public decimal ChainThresholdUsd
    {
        get => _config.ChainBigThresholdUsd;
        set { _config.ChainBigThresholdUsd = value; OnPropertyChanged(); }
    }

    public bool ChainHotOnly
    {
        get => _config.ChainHotOnly;
        set { _config.ChainHotOnly = value; OnPropertyChanged(); }
    }

    /// <summary>加入坑位时回溯最近多少小时（0 = 不回溯）</summary>
    public int ChainBackfillHours
    {
        get => _config.ChainBackfillHours;
        set { _config.ChainBackfillHours = value; OnPropertyChanged(); }
    }

    /// <summary>链上明细本地保留天数（默认 15）</summary>
    public int ChainRetainDays
    {
        get => _config.ChainRetainDays;
        set { _config.ChainRetainDays = value < 1 ? 1 : value; OnPropertyChanged(); }
    }

    public string ChainLabelInfo => Services.ChainMonitorService.LabelTableInfo();

    public void RefreshLabelInfo() => OnPropertyChanged(nameof(ChainLabelInfo));

    [RelayCommand]
    private void Save()
    {
        _config.BinancePollingInterval = BinancePollingInterval;
        _config.KucoinPollingInterval = KucoinPollingInterval;
        _config.KucoinPremiumPollingInterval = KucoinPremiumPollingInterval;
        _config.MaxRateRows = MaxRateRows;
        _config.ProxyEnabled = ProxyEnabled;
        _config.ProxyAddress = ProxyAddress;

        // 数据源开关：先记下**改之前**的状态，存完再对比 —— 变了就让主窗口把现有坑位重连一遍。
        // 不对比的话每次点保存都会重连一次，白白断几秒费率（2026-10-09）。
        var dsBefore = $"{_config.BinanceEnabled}|{_config.BybitEnabled}|{_config.OkxEnabled}|{_config.KucoinEnabled}";
        _config.BinanceEnabled = BinanceEnabled;
        _config.BybitEnabled = BybitEnabled;
        _config.OkxEnabled = OkxEnabled;
        _config.KucoinEnabled = KucoinEnabled;
        var dsAfter = $"{BinanceEnabled}|{BybitEnabled}|{OkxEnabled}|{KucoinEnabled}";
        var dataSourceChanged = dsBefore != dsAfter;

        _config.BinanceApiKey = BinanceApiKey;
        _config.BinanceApiSecret = BinanceApiSecret;
        _config.BybitApiKey = BybitApiKey;
        _config.BybitApiSecret = BybitApiSecret;
        _config.OkxApiKey = OkxApiKey;
        _config.OkxApiSecret = OkxApiSecret;
        _config.OkxPassphrase = OkxPassphrase;
        _config.KucoinApiKey = KucoinApiKey;
        _config.KucoinApiSecret = KucoinApiSecret;
        _config.GateApiKey = GateApiKey;
        _config.GateApiSecret = GateApiSecret;
        _config.BitgetApiKey = BitgetApiKey;
        _config.BitgetApiSecret = BitgetApiSecret;
        _config.FeishuReminderEnabled = FeishuReminderEnabled;
        _config.FeishuWebhook = FeishuWebhook;
        _config.FeishuWebhookSecret = FeishuWebhookSecret;
        _config.FeishuReminderInterval = FeishuReminderInterval;

        var a = _config.AlertRules;
        a.SoundNotify = SoundNotify;
        a.SoundVolume = SoundVolume;
        a.AbsoluteThresholdEnabled = AbsoluteEnabled;
        a.AbsoluteThreshold = AbsoluteThreshold;
        a.ChangeThresholdEnabled = ChangeEnabled;
        a.ChangeThreshold = ChangeThreshold;
        a.SignFlipEnabled = SignFlipEnabled;
        a.CrossExchangeSpreadEnabled = CrossSpreadEnabled;
        a.CrossExchangeSpreadThreshold = CrossSpreadThreshold;
        a.CooldownEnabled = CooldownEnabled;
        a.CooldownSeconds = CooldownSeconds;
        a.SettlementReminderEnabled = SettlementEnabled;
        a.SettlementReminderMinutes = SettlementMinutes;

        _config.BinanceSettlementPoll.Enabled = BinanceSettleEnabled;
        _config.BinanceSettlementPoll.IntervalSeconds = BinanceSettleInterval;
        _config.BinanceSettlementPoll.StartMinute = ParseMin(BinanceSettleStartMin);
        _config.BinanceSettlementPoll.StartSecond = ParseMin(BinanceSettleStartSec);
        _config.BinanceSettlementPoll.EndMinute = ParseMin(BinanceSettleEndMin);
        _config.BinanceSettlementPoll.EndSecond = ParseMin(BinanceSettleEndSec);
        _config.BybitSettlementPoll.Enabled = BybitSettleEnabled;
        _config.BybitSettlementPoll.IntervalSeconds = BybitSettleInterval;
        _config.BybitSettlementPoll.StartMinute = ParseMin(BybitSettleStartMin);
        _config.BybitSettlementPoll.StartSecond = ParseMin(BybitSettleStartSec);
        _config.BybitSettlementPoll.EndMinute = ParseMin(BybitSettleEndMin);
        _config.BybitSettlementPoll.EndSecond = ParseMin(BybitSettleEndSec);
        _config.OkxSettlementPoll.Enabled = OkxSettleEnabled;
        _config.OkxSettlementPoll.IntervalSeconds = OkxSettleInterval;
        _config.OkxSettlementPoll.StartMinute = ParseMin(OkxSettleStartMin);
        _config.OkxSettlementPoll.StartSecond = ParseMin(OkxSettleStartSec);
        _config.OkxSettlementPoll.EndMinute = ParseMin(OkxSettleEndMin);
        _config.OkxSettlementPoll.EndSecond = ParseMin(OkxSettleEndSec);
        _config.KucoinSettlementPoll.Enabled = KucoinSettleEnabled;
        _config.KucoinSettlementPoll.IntervalSeconds = KucoinSettleInterval;
        _config.KucoinSettlementPoll.StartMinute = ParseMin(KucoinSettleStartMin);
        _config.KucoinSettlementPoll.StartSecond = ParseMin(KucoinSettleStartSec);
        _config.KucoinSettlementPoll.EndMinute = ParseMin(KucoinSettleEndMin);
        _config.KucoinSettlementPoll.EndSecond = ParseMin(KucoinSettleEndSec);

        ConfigService.Save(_config);
        try { OnProxyConfigChanged?.Invoke(); } catch { }
        try { OnMaxRateRowsLimitChanged?.Invoke(MaxRateRows); } catch { }
        // 数据源开关变了 → 让主窗口把现有坑位按新开关重连一遍（不这么做就得等重启才生效）
        if (dataSourceChanged) { try { OnDataSourceChanged?.Invoke(); } catch { } }

        foreach (var win in System.Windows.Application.Current.Windows)
        {
            if (win is Views.SettingsWindow sw)
            {
                sw.DialogResult = true;
                break;
            }
        }
    }

    private static int? ParseMin(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : (int.TryParse(s, out var v) ? v : null);

    [RelayCommand]
    private void ResetDefaults()
    {
        BinancePollingInterval = 1.0;
        KucoinPollingInterval = 1.0;
        KucoinPremiumPollingInterval = 3.0;
        MaxRateRows = 5;
        ProxyEnabled = false;
        ProxyAddress = "127.0.0.1:7890";
        BinanceEnabled = BybitEnabled = OkxEnabled = KucoinEnabled = true;

        SoundNotify = false;
        SoundVolume = 80;
        AbsoluteEnabled = false;
        AbsoluteThreshold = 0.50m;
        ChangeEnabled = false;
        ChangeThreshold = 0.10m;
        SignFlipEnabled = false;
        CrossSpreadEnabled = false;
        CrossSpreadThreshold = 0.05m;
        CooldownEnabled = false;
        CooldownSeconds = 60;
        SettlementEnabled = false;
        FeishuReminderEnabled = false;
        FeishuWebhook = "";
        FeishuWebhookSecret = "";
        FeishuReminderInterval = 1;
        SettlementMinutes = 5;

        BinanceSettleEnabled = true; BinanceSettleInterval = 1;
        BinanceSettleStartMin = "00"; BinanceSettleStartSec = "00";
        BinanceSettleEndMin = "03"; BinanceSettleEndSec = "00";
        BybitSettleEnabled = true; BybitSettleInterval = 1;
        BybitSettleStartMin = "00"; BybitSettleStartSec = "00";
        BybitSettleEndMin = "03"; BybitSettleEndSec = "00";
        OkxSettleEnabled = true; OkxSettleInterval = 1;
        OkxSettleStartMin = "00"; OkxSettleStartSec = "00";
        OkxSettleEndMin = "03"; OkxSettleEndSec = "00";
        KucoinSettleEnabled = true; KucoinSettleInterval = 1;
        KucoinSettleStartMin = "00"; KucoinSettleStartSec = "00";
        KucoinSettleEndMin = "59"; KucoinSettleEndSec = "59";
    }

    /// <summary>
    /// 测试代理能否连通币安 —— 用当前填的地址真发一个最小请求（/fapi/v1/time）。
    /// 地址留空则测直连（走系统代理）。这样"地址填得对不对"一眼可验，
    /// 不用改完配置重启再试（2026-10-01 加）。
    /// </summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task TestProxy()
    {
        var addr = (ProxyAddress ?? "").Trim();
        ProxyTestResult = "测试中…";
        try
        {
            var handler = new System.Net.Http.HttpClientHandler();
            if (addr.Length > 0)
            {
                handler.Proxy = new System.Net.WebProxy(addr);
                handler.UseProxy = true;
            }
            using var http = new System.Net.Http.HttpClient(handler)
            {
                Timeout = System.TimeSpan.FromSeconds(8)
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var resp = await http.GetAsync("https://fapi.binance.com/fapi/v1/time");
            sw.Stop();
            ProxyTestResult = resp.IsSuccessStatusCode
                ? $"✓ 连通 {sw.ElapsedMilliseconds}ms"
                : $"✗ HTTP {(int)resp.StatusCode}";
        }
        catch (System.Exception ex)
        {
            ProxyTestResult = "✗ 连不上：" + ex.Message;
        }
    }
}
