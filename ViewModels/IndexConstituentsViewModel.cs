using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

/// <summary>
/// 指数成分窗口。
///
/// 刷新节奏（2026-10-01 改）：
///   · **价格每 2 秒**（前台）/ 5 秒（后台）刷新 —— 走 <see cref="SharedPriceBook"/> 读主程序已采到的
///     标记价/指数价，**零请求**；点差随之实时跳动。
///   · **成分列表每 60 秒**才真查一次 —— 它是唯一会发请求的那一半（4 个接口）。
///     依据：币安 constituents 接口 2 秒一次必被按 IP 封禁（实测 418，放缓到 8 秒也救不回），
///     而权重是小时级才变的东西，没必要秒级查。
///   · 撞限流时自动退避到 5 分钟后再试，不会硬撞；价格刷新完全不受影响。
/// 手动「刷新」按钮 = 强制立刻重查一次成分（不等那 60 秒）。
///
/// 差异基线：**打开（或换币种）时读一次库里的上次快照**，之后每次刷新都跟这同一个基线比，
/// 所以窗口开着的时候一旦有变化会当场高亮；关窗时才把最新成分存成新基线。
///
/// 显示/隐藏：顶部 4 个交易所胶囊可切换；被隐藏的卡片从界面移除，剩下的自动重排。
/// 可见 3~4 家 → 2 列（窗口 880）；可见 1~2 家 → 1 列竖排（窗口自动收窄到 460）。
/// </summary>
public partial class IndexConstituentsViewModel : ObservableObject, IDisposable
{
    /// <summary>价格刷新节奏（前台 / 后台）—— 读共享价格簿，零请求。</summary>
    private const int ActiveIntervalSec = 2;
    private const int IdleIntervalSec = 5;

    /// <summary>成分列表的查询间隔（唯一会发请求的部分）。权重是小时级才变的，60 秒足够。</summary>
    private const int ComponentsIntervalSec = 60;

    /// <summary>撞限流后退避多久再试（币安 418 是累犯加重，越撞封越久）。</summary>
    private const int ThrottledRetrySec = 300;

    /// <summary>共享价格簿里的数据超过这个年龄就算过期（主程序 WS 秒级 / REST 3 秒一轮，30 秒很宽松）。</summary>
    private static readonly TimeSpan PriceFresh = TimeSpan.FromSeconds(30);

    /// <summary>2 列时的窗口宽度。</summary>
    public const int WideWindowWidth = 880;
    /// <summary>1 列（竖排）时的窗口宽度。</summary>
    public const int NarrowWindowWidth = 460;

    private readonly IndexConstituentsService _service = new();
    private readonly DatabaseService _db;
    private readonly AppConfig? _config;
    private readonly decimal _weightThreshold;

    /// <summary>四家的固定顺序 —— 流式返回时按它排位，卡片不会因为"谁先回来"而左右横跳。</summary>
    private static readonly string[] ExchangeOrder = { "币安", "Bybit", "OKX", "KuCoin" };

    private DispatcherTimer? _timer;

    /// <summary>本轮查询的取消令牌：换币种 / 手动刷新时，把上一轮还没跑完的请求掐掉。</summary>
    private CancellationTokenSource? _queryCts;

    private Dictionary<string, IndexSnapshotRow> _baseline = new();

    /// <summary>
    /// 「上次变化前」的成分。**存在时优先用它当基线** ——
    /// 后台检测推完飞书会把新成分存成新基线，界面再跟新基线比就什么都看不到；
    /// 用这份"变化前"的状态当基线，飞书里说的那几处变化就能在表格里高亮出来（2026-10-01）。
    /// 里面还带着「这次变化是什么时候被发现的」（DetectedAt），卡片上显示的就是它。
    /// </summary>
    private Dictionary<string, IndexSnapshotRow> _prevBaseline = new();
    private bool _baselineReady;
    private int _lastColumns;
    private List<IndexSnapshot> _all = new();

    /// <summary>下次该真查成分列表的时间（撞限流会自动往后推）。</summary>
    private DateTime _nextComponentsAt = DateTime.MinValue;

    /// <summary>列数变化时抛一次（参数 = 目标窗口宽度）。窗口据此自动收窄 / 变宽 —— 只在真正换列时调，不会每 2 秒抢用户的尺寸。</summary>
    public event Action<int>? OnColumnsChanged;

    [ObservableProperty] private string _symbol = "";
    [ObservableProperty] private string _inputSymbol = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasSymbol;
    [ObservableProperty] private string _status = "输入币种后回车查询";
    [ObservableProperty] private string _baselineText = "";
    [ObservableProperty] private string _changeText = "";

    /// <summary>当前有没有变化高亮。挂到「已看过，更新基准」上：没变化时那个按钮置灰。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyBaselineCommand))]
    private bool _hasAnyDiff;

    /// <summary>是否正在回看「上次变化」（飞书推过的那次）。同样决定上面那个按钮能不能点。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyBaselineCommand))]
    private bool _hasPrevBaseline;
    [ObservableProperty] private int _refreshSeconds = ActiveIntervalSec;

    /// <summary>四象限的列数：可见 1~2 家时 1 列竖排，3~4 家时 2 列。</summary>
    [ObservableProperty] private int _visibleColumns = 2;

    /// <summary>界面上实际显示的卡片（按显示/隐藏过滤后的）。</summary>
    public ObservableCollection<IndexSnapshot> Snapshots { get; } = new();

    public IndexConstituentsViewModel(DatabaseService db, AppConfig? config = null)
    {
        _db = db;
        _config = config;
        // 阈值固定 0.01（老板 2026-09-28 定：有 0.01 的变动就算变化），不再走配置
        _weightThreshold = 0.01m;
    }

    // ==================== 窗口置顶 ====================

    public bool IsTopmost
    {
        get => _config?.IndexWindowTopmost ?? false;
        set
        {
            if (_config == null) return;
            _config.IndexWindowTopmost = value;
            OnPropertyChanged();
            try { ConfigService.Save(_config); } catch { }
        }
    }

    // ==================== 显示 / 隐藏交易所 ====================

    public bool BinanceVisible
    {
        get => IsExchangeVisible("币安");
        set { SetExchangeVisible("币安", value); OnPropertyChanged(); }
    }

    public bool BybitVisible
    {
        get => IsExchangeVisible("Bybit");
        set { SetExchangeVisible("Bybit", value); OnPropertyChanged(); }
    }

    public bool OkxVisible
    {
        get => IsExchangeVisible("OKX");
        set { SetExchangeVisible("OKX", value); OnPropertyChanged(); }
    }

    public bool KucoinVisible
    {
        get => IsExchangeVisible("KuCoin");
        set { SetExchangeVisible("KuCoin", value); OnPropertyChanged(); }
    }

    private bool IsExchangeVisible(string exchange)
        => _config == null || !_config.IndexHiddenExchanges.Contains(exchange);

    private void SetExchangeVisible(string exchange, bool visible)
    {
        if (_config == null) return;
        var hidden = _config.IndexHiddenExchanges;

        if (!visible)
        {
            // 至少留一家可见，否则整个界面就空了
            if (_all.Count > 0 && _all.Count(s => IsExchangeVisible(s.Exchange)) <= 1) return;
            if (!hidden.Contains(exchange)) hidden.Add(exchange);
        }
        else
        {
            hidden.Remove(exchange);
        }

        try { ConfigService.Save(_config); } catch { }
        ApplyVisibility();
    }

    /// <summary>按显示/隐藏重排可见卡片，决定列数，并在列数变化时通知窗口调宽度。</summary>
    private void ApplyVisibility()
    {
        var keep = _all.Where(s => IsExchangeVisible(s.Exchange)).ToList();
        Snapshots.Clear();
        foreach (var s in keep) Snapshots.Add(s);

        var cols = keep.Count <= 2 ? 1 : 2;
        VisibleColumns = cols;

        if (cols != _lastColumns)
        {
            _lastColumns = cols;
            OnColumnsChanged?.Invoke(cols == 1 ? NarrowWindowWidth : WideWindowWidth);
        }
    }

    // ==================== 查询与刷新 ====================

    /// <summary>设定要看的币种并开始定时刷新（从坑位按钮进来时调用）。</summary>
    public async Task SetSymbolAsync(string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        if (sym.Length == 0) return;

        Symbol = sym;
        InputSymbol = sym;
        HasSymbol = true;

        _nextComponentsAt = DateTime.MinValue;   // 换币种 → 立刻全查一次，不等那 60 秒

        // 基线只在换币种时读一次
        _baseline = _db.LoadIndexSnapshot(sym);
        // 「变化前」基线：有就优先用它（这样飞书推过的变化，点进来能看到高亮）
        _prevBaseline = _db.LoadPrevSnapshot(sym);
        HasPrevBaseline = _prevBaseline.Count > 0;
        _baselineReady = true;
        UpdateBaselineText();

        // ★ 秒开：先用库里上次的成分铺一屏，网络那几家谁先回来谁替换。
        //   打开窗口立刻有东西看，不必干等 7~8 秒（2026-10-01）。
        SeedFromSnapshot();

        await RefreshAsync(force: true);   // 换币种 → 掐掉旧币种还在跑的查询

        _timer?.Stop();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ActiveIntervalSec) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
    }

    /// <summary>
    /// 秒开：拿库里上次的成分先铺一屏，四家都铺上（库里也没底的那家标「查询中…」）。
    ///
    /// 只解决"打开就有东西看"，所以**不做差异对比** —— 对比必须用真数据，
    /// 否则会把"上次快照 vs 上次快照"算成一次变化。
    /// 铺的时候成分要 <see cref="IndexComponent.CloneClean"/> 一份：基线里那批对象
    /// 后面会被差异计算打上 Removed 标记并复用，共享引用会把刚铺上屏的这一屏改脏。
    /// </summary>
    private void SeedFromSnapshot()
    {
        var baseMap = HasPrevBaseline ? _prevBaseline : _baseline;
        if (baseMap.Count == 0) return;   // 第一次看这个币，没得铺

        var seed = new List<IndexSnapshot>(ExchangeOrder.Length);
        foreach (var ex in ExchangeOrder)
        {
            var snap = new IndexSnapshot { Exchange = ex };
            if (baseMap.TryGetValue(ex, out var row))
            {
                snap.IndexSymbol = row.IndexSymbol;
                snap.IndexPrice = row.IndexPrice;
                snap.ContractPrice = row.ContractPrice;
                foreach (var c in row.Components) snap.Components.Add(c.CloneClean());
                snap.StaleText = row.CapturedAt == default ? "" : $"上次 {row.CapturedAt:MM-dd HH:mm}";
                snap.ChangeAtText = ChangeTextOf(row);
            }
            else
            {
                snap.IsPending = true;   // 这家库里也没底，只能等网络
            }
            seed.Add(snap);
        }

        _all = seed;
        ApplyVisibility();
        Status = $"{Symbol} · 正在查询四家成分…";
    }

    /// <summary>「发现这次变化的时刻」的显示文案：当天只给时分秒，跨天才带日期。</summary>
    private static string ChangeTextOf(IndexSnapshotRow row)
    {
        if (row.DetectedAt == default) return "";
        var t = row.DetectedAt;
        return t.Date == DateTime.Today ? $"变化 {t:HH:mm:ss}" : $"变化 {t:MM-dd HH:mm:ss}";
    }

    /// <summary>窗口激活状态变了：前台 2 秒、后台 5 秒。</summary>
    public void SetActive(bool active)
    {
        var sec = active ? ActiveIntervalSec : IdleIntervalSec;
        RefreshSeconds = sec;
        if (_timer != null) _timer.Interval = TimeSpan.FromSeconds(sec);
    }

    [RelayCommand]
    private async Task Query()
    {
        var sym = (InputSymbol ?? "").Trim().ToUpperInvariant();
        if (sym.Length == 0) { Status = "请先输入币种"; return; }
        await SetSymbolAsync(sym);
    }

    /// <summary>手动刷新 = 强制立刻重查成分列表（不等那 60 秒），正在跑的那轮直接掐掉重来。</summary>
    [RelayCommand]
    private async Task Refresh()
    {
        _nextComponentsAt = DateTime.MinValue;
        await RefreshAsync(force: true);
    }

    /// <summary>
    /// 「已看过，更新基准」——把**当前**成分立刻存成新基准，等于"关窗再打开"的效果，但不用真关窗。
    ///
    /// 为什么需要它：基准只在**打开窗口时**读一次、**关闭窗口时**写一次。
    /// 窗口一直开着不关，基准就一直是老的，那几处高亮会永远挂着、每次看都像"又变了"。
    /// 这个按钮把「关窗时该做的那次写入」提前到你点它的这一刻（2026-10-09 老板要的）。
    ///
    /// 顺带清掉飞书那次变化的回看记录 —— 那是同一件事的两种残留，合并成一个动作，
    /// 底栏从此只有一个清除入口（原来的小 ✕ 已并入这里）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanApplyBaseline))]
    private void ApplyBaseline()
    {
        if (!HasSymbol || _all.Count == 0) return;

        try
        {
            // 1) 清掉「变化前」记录（飞书回看那次）
            _db.ClearPrevSnapshot(Symbol);
            _prevBaseline = new();
            HasPrevBaseline = false;

            // 2) 把眼前这份成分存成新基线 —— 和关窗时走同一条路，过滤规则也一致
            var fresh = _all.Where(s => s.HasData && s.StaleText.Length == 0).ToList();
            if (fresh.Count > 0) _db.SaveIndexSnapshot(Symbol, fresh);

            // 3) 重读一遍，往后每次刷新都跟这份新基线比
            _baseline = _db.LoadIndexSnapshot(Symbol);
        }
        catch { }

        // 4) 抹掉界面上的高亮标记。
        //    ⚠ 这里**不能重算差异** —— 重算等于又拿旧基线比一遍，高亮会原样回来。
        //    直接清标记 + 重建集合，行底色和「变 / 新增」标签才会跟着消失。
        foreach (var snap in _all)
            foreach (var c in snap.Components)
            {
                c.ChangeKind = ComponentChangeKind.None;
                c.OldWeight = null;
            }

        HasAnyDiff = false;
        ChangeText = "";
        UpdateBaselineText();
        ApplyVisibility();

        // 5) 基准已换成"刚才"，下一轮成分查询按正常节奏（60 秒）走即可，不必立刻重查
        _nextComponentsAt = DateTime.Now.AddSeconds(ComponentsIntervalSec);
    }

    /// <summary>有东西可"看过"时才让按钮可点：要么眼前有高亮，要么有飞书那次变化的记录。</summary>
    private bool CanApplyBaseline() => HasAnyDiff || HasPrevBaseline;

    /// <summary>关窗时把当前成分存成基线（供下次打开对比）。</summary>
    public void SaveSnapshot()
    {
        if (!HasSymbol || _all.Count == 0) return;

        // ⚠ 只存这一轮**真查回来**的：秒开铺的那一屏（StaleText 非空）是上次的旧数据，
        // 原样存回去会把基线时间刷成"现在"、成分却还是旧的 ——
        // 那段时间里真实发生的成分变化，下次对比就永远发现不了（2026-10-01）。
        var fresh = _all.Where(s => s.HasData && s.StaleText.Length == 0).ToList();
        if (fresh.Count == 0) return;
        try { _db.SaveIndexSnapshot(Symbol, fresh); } catch { }
    }

    /// <summary>
    /// 查一次成分。**流式**：四家各发各的，谁先回来就先画谁 ——
    /// 币安 / Bybit 稳定 0.3 秒，KuCoin / OKX 要 0.7~15 秒，
    /// 等齐了再画就是让快的陪慢的干等（2026-10-01 老板反馈「要等 7~8 秒」）。
    /// </summary>
    private async Task RefreshAsync(bool force = false)
    {
        if (!HasSymbol) return;

        // 正在查就不再起一轮 —— timer 每 2 秒 tick 一次，少了这道闸，一轮查询还没跑完
        // 就被下一轮取消掉，KuCoin 那种十几秒的一辈子查不完。手动刷新 / 换币种传 force=true 绕开。
        if (IsLoading && !force) return;

        // 还没到下次成分查询时间 → 这一轮只刷价格（零请求）
        if (DateTime.Now < _nextComponentsAt)
        {
            RefreshPricesFromBook();
            return;
        }

        // 掐掉上一轮还没跑完的（换币种 / 手动刷新会走到这里）
        try { _queryCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _queryCts = cts;

        IsLoading = true;
        try
        {
            // 有「变化前」的记录就用它当基线（能回看飞书那次变化），否则用普通快照基线
            var baseMap = HasPrevBaseline ? _prevBaseline : _baseline;

            var acc = new Dictionary<string, IndexSnapshot>(StringComparer.OrdinalIgnoreCase);
            var throttled = false;
            var ok = 0;

            await foreach (var snap in _service.FetchStreamAsync(Symbol, cts.Token))
            {
                if (cts.IsCancellationRequested) break;

                if (snap.Error.Contains("限流")) throttled = true;

                // 始终跟「打开时的基线」比，这样变化不会因为刷新被冲掉。
                // ⚠ 必须先确认这次真取到了数据 —— 否则接口失败时 Components 为空，
                // 会被算成"成分全被移除"，界面就一会儿整列移除、一会儿恢复正常（2026-10-01 修）。
                if (_baselineReady && snap.HasData && baseMap.TryGetValue(snap.Exchange, out var old))
                    IndexAlertService.ComputeDiff(snap, old.Components, old.CapturedAt, _weightThreshold);

                // 这家自己的「变化发现时间」（只有回看那次变化时才有）
                if (HasPrevBaseline && baseMap.TryGetValue(snap.Exchange, out var prow))
                    snap.ChangeAtText = ChangeTextOf(prow);

                if (snap.HasData) ok++;
                acc[snap.Exchange] = snap;

                PublishStream(acc);   // ← 到一家画一家，不等其余
            }

            if (cts.IsCancellationRequested) return;   // 被新查询顶掉了，状态交给它写

            // 排下一次：正常 60 秒后；任意一家被限流 → 退避到 5 分钟后再试
            _nextComponentsAt = DateTime.Now.AddSeconds(throttled ? ThrottledRetrySec : ComponentsIntervalSec);
            var throttledNote = throttled ? " · 限流中，5 分钟后重试" : "";

            Status = ok == 0
                ? $"四家均未取到 {Symbol} 的指数成分{throttledNote}"
                : $"{Symbol} · {ok}/4 家 · 成分 {DateTime.Now:HH:mm:ss}{throttledNote}";
        }
        catch (Exception ex)
        {
            Status = "查询失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_queryCts, cts)) IsLoading = false;
        }
    }

    /// <summary>
    /// 把「已经回来的几家 + 还没回来的占位」重新铺到界面。
    /// 顺序固定走 <see cref="ExchangeOrder"/>，所以卡片不会因为谁先回来而左右跳位；
    /// 还没回来的那家原地显示「查询中…」，不会整块闪掉。
    /// </summary>
    private void PublishStream(Dictionary<string, IndexSnapshot> acc)
    {
        var merged = new List<IndexSnapshot>(ExchangeOrder.Length);
        foreach (var ex in ExchangeOrder)
            merged.Add(acc.TryGetValue(ex, out var s) ? s : new IndexSnapshot { Exchange = ex, IsPending = true });

        // 四家里点差最大的那家给「最佳」角标（套利空间最大）；≥2 家有数据才有意义
        foreach (var s in merged) s.IsBestSpread = false;
        var withSpread = merged.Where(s => s.HasData && s.ContractPrice > 0).ToList();
        if (withSpread.Count >= 2)
            withSpread.OrderByDescending(s => s.Spread).First().IsBestSpread = true;

        _all = merged;
        ApplyVisibility();

        var changes = merged.Sum(s => s.Components.Count(c => c.IsChanged));
        HasAnyDiff = changes > 0;
        ChangeText = HasAnyDiff ? $"{changes} 处变化" : "";
    }

    /// <summary>
    /// 只刷新价格：从共享价格簿读主程序已经采到的标记价 / 指数价，**不发任何请求**。
    /// 币不在坑位时读不到 —— 价格保持上一次查到的值，等下次成分查询时一并更新。
    /// </summary>
    private void RefreshPricesFromBook()
    {
        if (_all.Count == 0) return;

        var touched = false;
        foreach (var snap in _all)
        {
            if (!SharedPriceBook.TryGet(snap.Exchange, Symbol, PriceFresh, out var mark, out var index)) continue;
            if (mark > 0m) snap.ContractPrice = mark;
            if (index > 0m) snap.IndexPrice = index;
            touched = true;
        }
        if (!touched) return;

        // 点差变了，「最佳」角标可能易主 —— 重算一遍
        foreach (var s in _all) s.IsBestSpread = false;
        var withSpread = _all.Where(s => s.HasData && s.ContractPrice > 0m).ToList();
        if (withSpread.Count >= 2)
            withSpread.OrderByDescending(s => s.Spread).First().IsBestSpread = true;

        ApplyVisibility();   // 与全量刷新走同一条重建路径，界面才会重新求值
        Status = $"{Symbol} · 价格 {DateTime.Now:HH:mm:ss}";
    }

    private void UpdateBaselineText()
    {
        // 正在回看「上次变化」：标注的是**发现变化的那一刻**，不是基线时间。
        // 原来显示的是基线的 CapturedAt —— 那比真实变化早一截，等于把时间标错了一格（2026-10-01 修）
        if (HasPrevBaseline)
        {
            var detected = _prevBaseline.Values.Max(v => v.DetectedAt);
            if (detected == default)
            {
                // 老记录没存 DetectedAt → 退回基线时间，至少给个参考（并注明它不是变化时刻）
                var fallback = _prevBaseline.Values.Max(v => v.CapturedAt);
                BaselineText = $"变化于 {fallback:MM-dd HH:mm}（旧记录，实为基线时间）";
                return;
            }
            BaselineText = $"变化于 {detected:MM-dd HH:mm:ss}（{AgoText(detected)}）";
            return;
        }

        if (_baseline.Count == 0)
        {
            BaselineText = "首次查看，本次将存为基线";
            return;
        }
        var newest = _baseline.Values.Max(v => v.CapturedAt);
        BaselineText = $"上次快照 {newest:MM-dd HH:mm}（{AgoText(newest)}）";
    }

    private static string AgoText(DateTime t)
    {
        var ago = DateTime.Now - t;
        return ago.TotalMinutes < 1 ? "刚刚"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} 分钟前"
            : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} 小时前"
            : $"{(int)ago.TotalDays} 天前";
    }

    public void Dispose()
    {
        _timer?.Stop();
        _timer = null;
        // 关窗时把还在跑的查询掐掉，否则它回来还会往已关闭的 VM 上写状态
        try { _queryCts?.Cancel(); _queryCts?.Dispose(); } catch { }
        _queryCts = null;
    }
}
