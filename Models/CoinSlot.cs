using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace FundingRateMonitor.Models;

public partial class CoinSlot : ObservableObject
{
    [ObservableProperty] private string _symbol = string.Empty;
    [ObservableProperty] private decimal? _binanceRate;
    [ObservableProperty] private decimal? _binanceNextRate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BinanceHeader))]
    private decimal? _binanceCap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BinanceHeader))]
    private int _binanceInterval = 8;
    [ObservableProperty] private int _binanceDirection;
    [ObservableProperty] private decimal? _bybitRate;
    [ObservableProperty] private decimal? _bybitNextRate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BybitHeader))]
    private decimal? _bybitCap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BybitHeader))]
    private int _bybitInterval = 8;
    [ObservableProperty] private int _bybitDirection;
    [ObservableProperty] private decimal? _okxRate;
    [ObservableProperty] private decimal? _okxNextRate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkxHeader))]
    private decimal? _okxCap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkxHeader))]
    private int _okxInterval = 8;
    [ObservableProperty] private int _okxDirection;
    [ObservableProperty] private decimal? _kucoinRate;
    [ObservableProperty] private decimal? _kucoinNextRate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KucoinHeader))]
    private decimal? _kucoinCap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KucoinHeader))]
    private int _kucoinInterval = 8;
    [ObservableProperty] private int _kucoinDirection;
    [ObservableProperty] private bool _showDiff;
    // 坑位互换选中标记（长按标题栏进入交换模式后高亮）
    [ObservableProperty] private bool _isSwapSource;
    [ObservableProperty] private bool _isSwapTarget;

    // 结算周期是否已确认（加入坑位后的首次确认只同步显示，之后变化才推送飞书提醒）
    public bool BinanceIntervalInit { get; set; }
    public bool BybitIntervalInit { get; set; }
    public bool OkxIntervalInit { get; set; }
    public bool KucoinIntervalInit { get; set; }

    // 结算周期变动飞书提醒开关（双击交易所表头进入该币该所配置，勾选后该币该所周期变化才推飞书，表头变红）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BinanceAlertActive))]
    private bool _binanceCycleChangeNotify;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BybitAlertActive))]
    private bool _bybitCycleChangeNotify;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkxAlertActive))]
    private bool _okxCycleChangeNotify;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KucoinAlertActive))]
    private bool _kucoinCycleChangeNotify;

    // 标记价格 / 指数价格（溢价 = (标记-指数)/指数×100）
    private decimal? _binanceMark, _binanceIndex;
    private decimal? _bybitMark, _bybitIndex;
    private decimal? _okxMark, _okxIndex;
    private decimal? _kucoinMark, _kucoinIndex;

    // 各交易所独立告警设置（声音或阈值任一开启即视为告警启用，表头变红）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BinanceAlertActive))]
    private bool _binanceAlertSound = false;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BinanceAlertActive))]
    private decimal _binanceAlertThreshold = 0m;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BybitAlertActive))]
    private bool _bybitAlertSound = false;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BybitAlertActive))]
    private decimal _bybitAlertThreshold = 0m;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkxAlertActive))]
    private bool _okxAlertSound = false;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkxAlertActive))]
    private decimal _okxAlertThreshold = 0m;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KucoinAlertActive))]
    private bool _kucoinAlertSound = false;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KucoinAlertActive))]
    private decimal _kucoinAlertThreshold = 0m;

    // 声音或阈值任一开启即视为告警启用（主窗口表头变红）
    public bool BinanceAlertActive => BinanceAlertSound || BinanceAlertThreshold > 0 || BinanceCycleChangeNotify;
    public bool BybitAlertActive => BybitAlertSound || BybitAlertThreshold > 0 || BybitCycleChangeNotify;
    public bool OkxAlertActive => OkxAlertSound || OkxAlertThreshold > 0 || OkxCycleChangeNotify;
    public bool KucoinAlertActive => KucoinAlertSound || KucoinAlertThreshold > 0 || KucoinCycleChangeNotify;
    // 溢价（点差）预警阈值：null=不启用，与界面显示值（-实际溢价）比较，所见即所得
    [ObservableProperty] private decimal? _binancePremiumGe;
    [ObservableProperty] private decimal? _binancePremiumLe;
    [ObservableProperty] private decimal? _bybitPremiumGe;
    [ObservableProperty] private decimal? _bybitPremiumLe;
    [ObservableProperty] private decimal? _okxPremiumGe;
    [ObservableProperty] private decimal? _okxPremiumLe;
    [ObservableProperty] private decimal? _kucoinPremiumGe;
    [ObservableProperty] private decimal? _kucoinPremiumLe;

    public string BinanceHeader => $"币安/{BinanceInterval}时/{BinanceCap:0.00}";
    public string BybitHeader => $"BIT/{BybitInterval}时/{BybitCap:0.00}";
    public string OkxHeader => $"OK/{OkxInterval}时/{OkxCap:0.00}";
    public string KucoinHeader => $"KU/{KucoinInterval}时/{KucoinCap:0.00}";

    public string ModeLabel => ShowDiff ? "差值" : "费率";

    public decimal? BinancePremium => CalcPremium(_binanceMark, _binanceIndex);
    public decimal? BybitPremium => CalcPremium(_bybitMark, _bybitIndex);
    public decimal? OkxPremium => CalcPremium(_okxMark, _okxIndex);
    public decimal? KucoinPremium => CalcPremium(_kucoinMark, _kucoinIndex);
    public decimal? BinancePremiumDisplay => BinancePremium.HasValue ? -BinancePremium : null;
    public decimal? BybitPremiumDisplay => BybitPremium.HasValue ? -BybitPremium : null;
    public decimal? OkxPremiumDisplay => OkxPremium.HasValue ? -OkxPremium : null;
    public decimal? KucoinPremiumDisplay => KucoinPremium.HasValue ? -KucoinPremium : null;

    // ==================== 链上信号 ====================
    // ChainMonitorService 在后台抓到的大额转账，经 Dispatcher 回到 UI 线程后写入这里，
    // 供主界面卡片底部的信号栏绑定（正 = 净流入交易所 = 抛压）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChainFlowText))]
    [NotifyPropertyChangedFor(nameof(ChainFlowColor))]
    [NotifyPropertyChangedFor(nameof(ChainFlowTip))]
    private decimal _chainNetFlow;
    /// <summary>散户充值累计：单列，不参与净额（点击卡片可看）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChainFlowTip))]
    private decimal _chainDepositFlow;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChainBigText))]
    private int _chainBigCount;
    [ObservableProperty] private bool _chainMonitoring;
    [ObservableProperty] private int _chainEventCount;
    /// <summary>已收到的原始转账笔数（含未达大额阈值的）—— 用来区分"没数据"和"没抓到"</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChainBigText))]
    private int _chainRawCount;
    /// <summary>无法监控的原因（如原生币无合约）；非空时信号栏直接显示该说明</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChainBigText))]
    private string _chainNote = "";

    public string ChainFlowText
    {
        get
        {
            var v = Math.Abs(ChainNetFlow);
            if (v < 1) return "—";
            // ↓ = 币净流入交易所（抛压）、↑ = 净流出 —— 与监控窗口、矩阵统一（2026-09-30）
            return (ChainNetFlow >= 0 ? "↓ 净流入 " : "↑ 净流出 ")
                 + ChainSymbolState.FormatMoney(v);
        }
    }

    public string ChainFlowColor => ChainNetFlow switch
    {
        > 1 => "#E24B4A",     // 流入交易所：红
        < -1 => "#639922",    // 流出交易所：绿
        _ => "#999999",
    };

    /// <summary>
    /// 悬停说明口径。首页这张卡片只给一个数，所以口径取"含做市商"：
    /// 热钱包进出 + 做市商与交易所之间的进出（做市商备货同样是卖压，漏掉会低估）。
    /// 归集/跨所调拨属交易所内部搬动、散户充值单列，都不计入。
    /// </summary>
    public string ChainFlowTip
        => ChainDepositFlow < 1
           ? "净额 = 热钱包 + 做市商的进出（做市商把币打进交易所算流入）。归集/跨所调拨、散户充值不计入"
           : $"净额 = 热钱包 + 做市商的进出。散户充值 {ChainSymbolState.FormatMoney(ChainDepositFlow)} 单列，未计入";

    public string ChainBigText
    {
        get
        {
            if (!string.IsNullOrEmpty(ChainNote)) return ChainNote;
            if (ChainBigCount > 0) return $"大额 {ChainBigCount} 笔 / 共 {ChainRawCount} 笔";
            if (ChainRawCount > 0) return $"暂无大额 / 共 {ChainRawCount} 笔";
            return "监控中，暂未收到转账";
        }
    }

    /// <summary>累加一笔链上大额事件（必须在 UI 线程调用）</summary>
    public void ApplyChainEvent(ChainTransferEvent e, decimal bigThresholdUsd)
    {
        ChainMonitoring = true;
        ChainEventCount++;
        // 首页只有一个数，口径取"含做市商"：热钱包进出 + 做市商与交易所之间的进出。
        // （原来只算热钱包，会把"做市商把货打进交易所"这种备货动作漏掉，低估卖压。）
        // 仍然不并入：散户充值（ETH 上两万多个每用户地址，纯噪音）与归集/跨所调拨（内部搬动）。
        ChainNetFlow += e.NetContribution;
        if (e.Category == TransferCategory.MarketMakerAction)
            ChainNetFlow += e.Direction == TransferDirection.OutOfExchange ? -e.UsdValue : e.UsdValue;
        if (e.Category == TransferCategory.Deposit) ChainDepositFlow += e.UsdValue;
        if (e.UsdValue >= bigThresholdUsd) ChainBigCount++;
    }

    private static decimal? CalcPremium(decimal? mark, decimal? index)
    {
        // mark/index 任一为 0 都视为无效行情（各取数处用 0 表示“尚未取到”），
        // 否则会算出 (0-index)/index = -100% 这类假值，界面上表现为 100%
        if (!mark.HasValue || !index.HasValue || mark.Value == 0 || index.Value == 0) return null;
        return Math.Round((mark.Value - index.Value) / index.Value * 100, 4);
    }

    public void UpdateMarkIndex(string exchange, decimal mark, decimal index)
    {
        switch (exchange)
        {
            case "币安": _binanceMark = mark; _binanceIndex = index; OnPropertyChanged(nameof(BinancePremium)); OnPropertyChanged(nameof(BinancePremiumDisplay)); break;
            case "BIT": _bybitMark = mark; _bybitIndex = index; OnPropertyChanged(nameof(BybitPremium)); OnPropertyChanged(nameof(BybitPremiumDisplay)); break;
            case "OK": _okxMark = mark; _okxIndex = index; OnPropertyChanged(nameof(OkxPremium)); OnPropertyChanged(nameof(OkxPremiumDisplay)); break;
            case "KU": _kucoinMark = mark; _kucoinIndex = index; OnPropertyChanged(nameof(KucoinPremium)); OnPropertyChanged(nameof(KucoinPremiumDisplay)); break;
        }
    }

    public ObservableCollection<FundingRateRow> RateRows { get; set; } = new();
    private int _maxRows = 2000;
    private readonly Dictionary<string, decimal> _lastRates = new();
    private DateTime? _currentMinuteKey;
    private decimal? _prevBinance, _prevBybit, _prevOkx, _prevKucoin;

    public int MaxRows
    {
        get => _maxRows;
        set { _maxRows = Math.Max(1, value); while (RateRows.Count > _maxRows) RateRows.RemoveAt(RateRows.Count - 1); }
    }

    partial void OnShowDiffChanged(bool value)
    {
        OnPropertyChanged(nameof(ModeLabel));
        foreach (var row in RateRows)
            row.ShowDiff = value;
    }

    [RelayCommand]
    private void ToggleMode()
    {
        ShowDiff = !ShowDiff;
    }

    public void UpdateRate(string exchange, decimal rate, decimal? nextRate = null, DateTime? capturedTime = null)
    {
        var direction = 0;
        if (_lastRates.TryGetValue(exchange, out var lastRate))
        {
            direction = rate < lastRate ? 1 : (rate > lastRate ? -1 : 0);
            SetDirection(exchange, direction);
        }
        _lastRates[exchange] = rate;

        var now = capturedTime ?? DateTime.Now;
        var minuteKey = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);

        // 防止 Binance 服务端时间回退导致重复创建行
        if (_currentMinuteKey.HasValue && minuteKey < _currentMinuteKey.Value)
            minuteKey = _currentMinuteKey.Value;

        var isNewMinute = !(_currentMinuteKey.HasValue && minuteKey == _currentMinuteKey.Value && RateRows.Count > 0);

        if (isNewMinute)
        {
            SnapshotCurrentRates();
            _currentMinuteKey = minuteKey;
        }

        switch (exchange)
        {
            case "币安": BinanceRate = rate; BinanceNextRate = nextRate; break;
            case "BIT": BybitRate = rate; BybitNextRate = nextRate; break;
            case "OK": OkxRate = rate; OkxNextRate = nextRate; break;
            case "KU": KucoinRate = rate; KucoinNextRate = nextRate; break;
        }

        if (!isNewMinute)
        {
            var row = RateRows[0];
            SetRowRate(row, exchange, rate, 0);
            row.ReceivedAt = now;
            RecalcDiff(row, exchange);
        }
        else
        {
            var row = new FundingRateRow
            {
                ReceivedAt = now,
                ShowDiff = ShowDiff,
                BinanceRate = BinanceRate,
                BybitRate = BybitRate,
                OkxRate = OkxRate,
                KucoinRate = KucoinRate,
            };
            SetRowRate(row, exchange, rate, 0);
            RecalcAllDiffs(row);
            RateRows.Insert(0, row);
        }

        while (RateRows.Count > _maxRows)
            RateRows.RemoveAt(RateRows.Count - 1);
    }

    private void SnapshotCurrentRates()
    {
        _prevBinance = BinanceRate;
        _prevBybit = BybitRate;
        _prevOkx = OkxRate;
        _prevKucoin = KucoinRate;
    }

    private void RecalcAllDiffs(FundingRateRow row)
    {
        row.BinanceDiff = CalcDiff(row.BinanceRate, _prevBinance);
        row.BybitDiff = CalcDiff(row.BybitRate, _prevBybit);
        row.OkxDiff = CalcDiff(row.OkxRate, _prevOkx);
        row.KucoinDiff = CalcDiff(row.KucoinRate, _prevKucoin);
        row.BinanceDirection = GetRowDirection(row.BinanceDiff);
        row.BybitDirection = GetRowDirection(row.BybitDiff);
        row.OkxDirection = GetRowDirection(row.OkxDiff);
        row.KucoinDirection = GetRowDirection(row.KucoinDiff);
    }

    private void RecalcDiff(FundingRateRow row, string exchange)
    {
        switch (exchange)
        {
            case "币安":
                row.BinanceDiff = CalcDiff(row.BinanceRate, _prevBinance);
                row.BinanceDirection = GetRowDirection(row.BinanceDiff);
                break;
            case "BIT":
                row.BybitDiff = CalcDiff(row.BybitRate, _prevBybit);
                row.BybitDirection = GetRowDirection(row.BybitDiff);
                break;
            case "OK":
                row.OkxDiff = CalcDiff(row.OkxRate, _prevOkx);
                row.OkxDirection = GetRowDirection(row.OkxDiff);
                break;
            case "KU":
                row.KucoinDiff = CalcDiff(row.KucoinRate, _prevKucoin);
                row.KucoinDirection = GetRowDirection(row.KucoinDiff);
                break;
        }
    }

    private void SetDirection(string exchange, int direction)
    {
        switch (exchange)
        {
            case "币安": BinanceDirection = direction; break;
            case "BIT": BybitDirection = direction; break;
            case "OK": OkxDirection = direction; break;
            case "KU": KucoinDirection = direction; break;
        }
    }

    private static void SetRowRate(FundingRateRow row, string exchange, decimal rate, int direction)
    {
        switch (exchange)
        {
            case "币安": row.BinanceRate = rate; row.BinanceDirection = direction; break;
            case "BIT": row.BybitRate = rate; row.BybitDirection = direction; break;
            case "OK": row.OkxRate = rate; row.OkxDirection = direction; break;
            case "KU": row.KucoinRate = rate; row.KucoinDirection = direction; break;
        }
    }

    private static decimal? CalcDiff(decimal? current, decimal? previous)
    {
        if (!current.HasValue || !previous.HasValue) return null;
        return current.Value - previous.Value;
    }

    private static int GetRowDirection(decimal? diff)
    {
        if (!diff.HasValue) return 0;
        return diff < 0 ? 1 : (diff > 0 ? -1 : 0);
    }

    public void Clear()
    {
        RateRows.Clear();
        _lastRates.Clear();
        _currentMinuteKey = null;
        _prevBinance = _prevBybit = _prevOkx = _prevKucoin = null;
        BinanceRate = BybitRate = OkxRate = KucoinRate = null;
        BinanceNextRate = BybitNextRate = OkxNextRate = KucoinNextRate = null;
        BinanceDirection = BybitDirection = OkxDirection = KucoinDirection = 0;
        ShowDiff = false;
    }
}
