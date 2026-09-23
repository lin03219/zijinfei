using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace FundingRateMonitor.ViewModels;

/// <summary>按币分组的流水容器</summary>
public partial class ChainGroup : ObservableObject
{
    public ChainGroup(string symbol)
    {
        Symbol = symbol;
    }

    public string Symbol { get; }

    public ObservableCollection<ChainTransferEvent> Events { get; } = new();

    [ObservableProperty] private bool _isExpanded = true;
    // 少了 NotifyPropertyChangedFor，分组头第一次渲染后就永远不刷新（数字停在旧值）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _bigCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _totalCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _depositCount;
    [ObservableProperty] private string _chainsText = "";
    [ObservableProperty] private bool _isVisible = true;

    public string HeaderText => $"{Symbol}";

    /// <summary>口径与坑位卡片一致，同一件事只说一个数；散户充值单列（庄家常借充值高峰出货）</summary>
    public string CountText
    {
        get
        {
            var s = BigCount > 0 ? $"大额 {BigCount} 笔" : "暂无大额";
            if (DepositCount > 0) s += $" · 散户充值 {DepositCount} 笔";
            return s;
        }
    }
}

/// <summary>链上监控窗口的视图模型</summary>
public partial class ChainMonitorViewModel : ObservableObject, IDisposable
{
    /// <summary>每个币在界面上保留的流水条数上限，防止长时间运行内存膨胀</summary>
    private const int MaxEventsPerSymbol = 200;
    /// <summary>
    /// 开窗时每个币最多回放多少条。回放的每一条都要新建 UI 元素，
    /// 远程桌面下（软件渲染）几百行就会明显卡一下 —— 所以回放有独立上限。
    /// </summary>
    private const int MaxReplayPerSymbol = 120;
    /// <summary>散户充值占用的行数上限（超出先丢最旧的充值行，不挤掉热钱包/归集）</summary>
    private const int MaxDepositRowsPerSymbol = 80;

    private readonly ChainMonitorService _svc;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, Dictionary<string, ChainTransferEvent>> _dedup = new();
    private bool _disposed;
    /// <summary>回放期间挂起刷新（矩阵/卡片/空态），避免逐条重算</summary>
    private bool _suspendRefresh;

    public ObservableCollection<ChainGroup> Groups { get; } = new();
    public ObservableCollection<ChainConnectionStatus> ChainStatuses { get; } = new();
    public ObservableCollection<ChainSymbolState> SymbolStates { get; } = new();

    [ObservableProperty] private string _connectionSummary = "正在连接…";
    [ObservableProperty] private bool _hasProblem;
    [ObservableProperty] private string _problemText = "";
    [ObservableProperty] private decimal _bigThreshold;
    public string ThresholdText => "阈值 " + Models.ChainSymbolState.FormatMoney(BigThreshold);
    [ObservableProperty] private bool _chainPanelVisible;
    [ObservableProperty] private string _filterSymbol = "全部";
    [ObservableProperty] private string _footerText = "";
    [ObservableProperty] private bool _isEmpty = true;
    public ObservableCollection<string> SymbolFilters { get; } = new() { "全部" };

    public ChainMonitorViewModel(ChainMonitorService svc)
    {
        _svc = svc;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _bigThreshold = svc.BigThresholdUsd;

        foreach (var s in _svc.Symbols)
            EnsureGroup(s);

        _svc.OnTransfer += OnTransferFromService;
        _svc.OnStatusChanged += OnStatusFromService;
        _svc.OnDailyReset += OnDailyResetFromService;

        RefreshChainStatuses();
        RefreshFooter();

        // 历史回放**不在这里同步做**：开窗走的是 ShowDialog（阻塞），
        // 同步回放几百条 = 窗口要等所有行都建好才显示出来，表现就是"点开卡一会"。
        // 改成窗口画出来之后在后台优先级补上，先让界面立刻出现、再填数据。
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ReplayHistory));
    }

    /// <summary>
    /// 回放服务端已收到的事件（窗口是后开的，不回放就只能看到"打开之后"新来的，
    /// 关掉再打开还会清零，而坑位上的计数是常驻的，两边对不上）。
    /// HistorySnapshot 是时间正序；ApplyTransfer 用 Insert(0) 插入，回放完正好"新的在最上面"。
    /// </summary>
    private void ReplayHistory()
    {
        if (_disposed) return;
        _suspendRefresh = true;
        try
        {
            var perSymbol = new Dictionary<string, int>();
            foreach (var e in _svc.HistorySnapshot())
            {
                perSymbol.TryGetValue(e.Symbol, out var n);
                if (n >= MaxReplayPerSymbol) continue;
                perSymbol[e.Symbol] = n + 1;
                try { ApplyTransfer(e); } catch { }
            }
        }
        finally { _suspendRefresh = false; }

        IsEmpty = Groups.All(g => g.Events.Count == 0);
        RefreshFooter();
    }

    // ==================== 来自服务的回调（后台线程） ====================

    private void OnTransferFromService(ChainTransferEvent e)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            try { ApplyTransfer(e); }
            catch { }
        }));
    }

    private void OnStatusFromService()
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            try { RefreshChainStatuses(); RefreshFooter(); }
            catch { }
        }));
    }

    private void ApplyTransfer(ChainTransferEvent e)
    {
        var group = EnsureGroup(e.Symbol);

        // 去重：同一笔交易可能因重连被重复推送
        if (!_dedup.TryGetValue(e.Symbol, out var seen))
        {
            seen = new Dictionary<string, ChainTransferEvent>();
            _dedup[e.Symbol] = seen;
        }
        var key = KeyOf(e);
        if (!seen.ContainsKey(key))
        {
            seen[key] = e;
            group.Events.Insert(0, e);
            while (group.Events.Count > MaxEventsPerSymbol)
            {
                var drop = group.Events[^1];
                group.Events.RemoveAt(group.Events.Count - 1);
                seen.Remove(KeyOf(drop));
            }
        }

        // 散户充值也进流水（庄家常借散户充值高峰出货），但量大，
        // 单独压一个行数上限：超出先丢最旧的充值行，不挤掉热钱包/归集/做市商。
        if (e.Category == TransferCategory.Deposit) TrimDeposits(group, seen);

        group.TotalCount++;
        if (e.Category == TransferCategory.Deposit) group.DepositCount++;
        if (e.UsdValue >= BigThreshold) group.BigCount++;

        // 回放期间不逐条刷新：RefreshFooter 会重算矩阵并重建顶部卡片，
        // 几百条连着刷就是"点开卡一会"的主因。回放结束统一刷一次。
        if (_suspendRefresh) return;

        group.ChainsText = _svc.States.TryGetValue(e.Symbol, out var st) ? st.ActiveChainsText : "";
        IsEmpty = Groups.All(g => g.Events.Count == 0);
        RefreshFooter();
    }

    private static string KeyOf(ChainTransferEvent e)
        => e.ChainKey + "|" + e.TxHash + "|" + e.From + "|" + e.To + "|" + e.UsdValue.ToString("F2");

    /// <summary>把某个币的充值行压到上限内（从最旧的开始丢）</summary>
    private static void TrimDeposits(ChainGroup g, Dictionary<string, ChainTransferEvent> seen)
    {
        int n = 0;
        foreach (var x in g.Events) if (x.Category == TransferCategory.Deposit) n++;
        while (n > MaxDepositRowsPerSymbol)
        {
            for (int i = g.Events.Count - 1; i >= 0; i--)
            {
                if (g.Events[i].Category != TransferCategory.Deposit) continue;
                seen.Remove(KeyOf(g.Events[i]));
                g.Events.RemoveAt(i);
                n--;
                break;
            }
        }
    }

    private ChainGroup EnsureGroup(string symbol)
    {
        var g = Groups.FirstOrDefault(x => x.Symbol == symbol);
        if (g != null) return g;

        g = new ChainGroup(symbol);
        Groups.Add(g);
        if (!SymbolFilters.Contains(symbol))
        {
            SymbolFilters.Add(symbol);
            SyncSymbolStates();
        }
        ApplyFilter();
        return g;
    }

    private void SyncSymbolStates()
    {
        SymbolStates.Clear();
        foreach (var g in Groups)
            if (_svc.States.TryGetValue(g.Symbol, out var st))
                SymbolStates.Add(st);
    }

    // ==================== 界面状态 ====================

    private void RefreshChainStatuses()
    {
        var list = _svc.Statuses.Values
            .OrderByDescending(x => x.TodayEvents)
            .ThenBy(x => x.Display)
            .ToList();

        ChainStatuses.Clear();
        foreach (var c in list) ChainStatuses.Add(c);

        var problems = list.Where(x => x.IsProblem).ToList();
        HasProblem = problems.Count > 0;
        ProblemText = HasProblem ? $"{problems.Count} 条链异常，该链事件会漏报" : "";

        var normal = list.Count(x => x.State == "正常");
        ConnectionSummary = list.Count == 0
            ? "尚未订阅任何链"
            : $"已连接 {normal}/{list.Count} 条链 · {(HasProblem ? "异常" : "正常")}";
    }

    /// <summary>按交易所汇总的资金流（当前筛中的币）</summary>
    public ObservableCollection<ExchangeFlowRow> FlowRows { get; } = new();

    /// <summary>矩阵最多直接显示几家，其余折叠成一行</summary>
    private const int FlowTopN = 4;
    /// <summary>合并行的固定键：用它而不是"其他 N 家"当 key，缓存才不会随数量变化膨胀</summary>
    public const string OthersKey = "__others__";
    private readonly Dictionary<string, ExchangeFlowRow> _rowCache = new();

    [ObservableProperty] private bool _othersExpanded;

    /// <summary>"只看三大所"的名单（只做币安 / OKX / Bybit 时用）</summary>
    private static readonly HashSet<string> MajorBrands = new(StringComparer.Ordinal)
        { "币安", "OKX", "Bybit" };

    [ObservableProperty] private bool _majorOnly;

    public string AllFilterBg => MajorOnly ? "#F1EFE8" : "#1E90FF";
    public string AllFilterFg => MajorOnly ? "#5F5E5A" : "#FFFFFF";
    public string MajorFilterBg => MajorOnly ? "#1E90FF" : "#F1EFE8";
    public string MajorFilterFg => MajorOnly ? "#FFFFFF" : "#5F5E5A";

    [RelayCommand]
    private void SetMajorOnly(string? v)
    {
        MajorOnly = v == "1";
        RebuildFlows();
    }

    partial void OnMajorOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(AllFilterBg));
        OnPropertyChanged(nameof(AllFilterFg));
        OnPropertyChanged(nameof(MajorFilterBg));
        OnPropertyChanged(nameof(MajorFilterFg));
    }

    /// <summary>
    /// 按交易所汇总的资金流。**只汇总当前筛中的币** ——
    /// 早先是把所有币加在一起，所以在窗口里点 UNI / USDC，下面的矩阵数字一直不动。
    /// 排序按体量降序、只直接显示前 5 家，其余折叠（交易所最多 23 家，全列会把流水区挤没）。
    /// </summary>
    private void RebuildFlows()
    {
        var syms = FilterSymbol == "全部"
            ? _svc.Symbols.ToList()
            : new List<string> { FilterSymbol };

        var sum = new Dictionary<string, decimal[]>();
        foreach (var sym in syms)
        {
            if (!_svc.States.TryGetValue(sym, out var st)) continue;
            foreach (var r in st.Flows)
            {
                if (!sum.TryGetValue(r.Brand, out var a)) { a = new decimal[7]; sum[r.Brand] = a; }
                a[0] += r.HotIn; a[1] += r.HotOut; a[2] += r.Agg;
                a[3] += r.AggCount; a[4] += r.Deposit;
                a[5] += r.MmIn; a[6] += r.MmOut;
            }
        }

        var ordered = sum
            .Where(kv => !MajorOnly || MajorBrands.Contains(kv.Key))
            .Select(kv => new { Key = kv.Key, V = kv.Value,
                                Vol = kv.Value[0] + kv.Value[1] + kv.Value[2] + kv.Value[5] + kv.Value[6] })
            .OrderByDescending(x => x.Vol)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

        var want = new List<ExchangeFlowRow>();
        decimal[]? other = null;
        int othersCount = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (OthersExpanded || i < FlowTopN)
            {
                want.Add(RowOf(ordered[i].Key, ordered[i].Key, ordered[i].V));
                continue;
            }
            othersCount++;
            other ??= new decimal[7];
            for (int k = 0; k < 7; k++) other[k] += ordered[i].V[k];
        }
        if (other != null)
        {
            want.Add(RowOf(OthersKey, $"其他 {othersCount} 家", other));
        }
        else if (OthersExpanded && ordered.Count > FlowTopN)
        {
            // 展开状态下一行"收起"：否则展开后那一行消失，就再也点不回折叠了
            want.Add(RowOf(OthersKey, "▾ 收起", new decimal[7]));
        }

        // 就地同步（补/更新 → 挪位 → 删多余），不整体重建，避免每次事件都闪一下
        foreach (var row in want)
            if (!FlowRows.Contains(row)) FlowRows.Add(row);
        for (int i = 0; i < want.Count; i++)
        {
            int cur = FlowRows.IndexOf(want[i]);
            if (cur >= 0 && cur != i) FlowRows.Move(cur, i);
        }
        for (int i = FlowRows.Count - 1; i >= 0; i--)
            if (!want.Contains(FlowRows[i])) FlowRows.RemoveAt(i);
    }

    /// <summary>取（或新建）某交易所的汇总行，并写入最新数值</summary>
    private ExchangeFlowRow RowOf(string key, string label, decimal[] v)
    {
        if (!_rowCache.TryGetValue(key, out var row))
        {
            row = new ExchangeFlowRow(key, label);
            _rowCache[key] = row;
        }
        row.HotIn = v[0]; row.HotOut = v[1]; row.Agg = v[2]; row.AggCount = (int)v[3];
        row.Deposit = v[4]; row.MmIn = v[5]; row.MmOut = v[6];
        return row;
    }

    [RelayCommand]
    private void ToggleOthers()
    {
        OthersExpanded = !OthersExpanded;
        RebuildFlows();
    }

    private void RefreshFooter()
    {
        int contracts = 0;
        foreach (var c in _svc.Statuses.Values) contracts += c.ContractCount;
        FooterText = $"正在监听 {Groups.Count} 个币 · {contracts} 个合约 · {_svc.Statuses.Count} 条链";
        SyncSymbolStates();
        RebuildFlows();
    }

    private void ApplyFilter()
    {
        foreach (var g in Groups)
            g.IsVisible = FilterSymbol == "全部" || g.Symbol == FilterSymbol;
    }

    partial void OnFilterSymbolChanged(string value)
    {
        ApplyFilter();
        RebuildFlows();   // 矩阵必须跟着选中的币走
    }

    [RelayCommand]
    private void SelectFilter(string? symbol)
    {
        FilterSymbol = string.IsNullOrEmpty(symbol) ? "全部" : symbol;
    }

    [RelayCommand]
    private void ToggleChainPanel() => ChainPanelVisible = !ChainPanelVisible;

    [RelayCommand]
    private void ToggleGroup(ChainGroup? group)
    {
        if (group != null) group.IsExpanded = !group.IsExpanded;
    }

    private void OnDailyResetFromService()
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                foreach (var g in Groups)
                {
                    g.Events.Clear();
                    g.BigCount = 0;
                    g.TotalCount = 0;
                    g.DepositCount = 0;
                }
                _dedup.Clear();
                IsEmpty = true;
                RefreshFooter();
            }
            catch { }
        }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _svc.OnTransfer -= OnTransferFromService;
        _svc.OnStatusChanged -= OnStatusFromService;
        _svc.OnDailyReset -= OnDailyResetFromService;
    }
}
