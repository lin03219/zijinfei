using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

/// <summary>链切换器上的一项</summary>
public partial class ChainOption : ObservableObject
{
    public string Cg { get; init; } = "";
    public string Display { get; init; } = "";
    public string Contract { get; init; } = "";
    /// <summary>该链是否有可用的持币数据源</summary>
    public bool Supported { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Bg))]
    [NotifyPropertyChangedFor(nameof(Fg))]
    private bool _isSelected;

    public string Bg => IsSelected ? "#1E90FF" : Supported ? "#F1EFE8" : "#F8F9FA";
    public string Fg => IsSelected ? "#FFFFFF" : Supported ? "#5F5E5A" : "#C8C8C8";
    public string Tip => Supported ? $"查看 {Display} 链上的持币分布" : $"{Display} 链暂无持币数据源，查不到";
}

/// <summary>
/// 币种分析 / 持币分布 共用的视图模型。
/// 两个模式共用一个窗口：外面点哪个按钮进来就是哪个模式，窗内也能切。
/// </summary>
public partial class CoinAnalysisViewModel : ObservableObject
{
    private readonly BinanceApiService _api = new();
    private readonly DatabaseService _db;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _holderCts;
    /// <summary>链切换专用取消源：快速连点下一个链时把上一个还在跑的请求作废
    /// （不作废的话请求会排队依次执行，界面先闪 A 再闪 B，最坏几秒才追上最后一次点击）</summary>
    private CancellationTokenSource? _chainCts;

    /// <summary>"analyze" 或 "holder"</summary>
    private string _mode = "analyze";

    [ObservableProperty] private string _symbol = string.Empty;
    [ObservableProperty] private string _status = "输入币种后点击分析";
    [ObservableProperty] private string _windowTitle = "币种分析";

    // ==================== 模式 ====================

    public bool IsAnalyzeMode => _mode == "analyze";
    public bool IsHolderMode => _mode == "holder";
    public bool IsMainForceMode => _mode == "mainforce";
    public bool IsAnalyzeTabSelected => IsAnalyzeMode;
    public bool IsHolderTabSelected => IsHolderMode;
    public string AnalyzeTabBg => IsAnalyzeMode ? "#4A90D9" : "Transparent";
    public string AnalyzeTabFg => IsAnalyzeMode ? "#FFFFFF" : "#5F5E5A";
    public string HolderTabBg => IsHolderMode ? "#34A853" : "Transparent";
    public string HolderTabFg => IsHolderMode ? "#FFFFFF" : "#5F5E5A";
    public string MainForceTabBg => IsMainForceMode ? "#D9822B" : "Transparent";
    public string MainForceTabFg => IsMainForceMode ? "#FFFFFF" : "#5F5E5A";

    private void RaiseModeProps()
    {
        OnPropertyChanged(nameof(IsAnalyzeMode));
        OnPropertyChanged(nameof(IsHolderMode));
        OnPropertyChanged(nameof(IsMainForceMode));
        OnPropertyChanged(nameof(IsAnalyzeTabSelected));
        OnPropertyChanged(nameof(IsHolderTabSelected));
        OnPropertyChanged(nameof(AnalyzeTabBg));
        OnPropertyChanged(nameof(AnalyzeTabFg));
        OnPropertyChanged(nameof(HolderTabBg));
        OnPropertyChanged(nameof(HolderTabFg));
        OnPropertyChanged(nameof(MainForceTabBg));
        OnPropertyChanged(nameof(MainForceTabFg));
        WindowTitle = IsHolderMode ? "持币分布" : IsMainForceMode ? "主力分析" : "币种分析";
    }

    [RelayCommand]
    private void SwitchToAnalyze()
    {
        if (IsAnalyzeMode) return;
        _mode = "analyze";
        RaiseModeProps();
        if (Result == null && !IsAnalyzing && !string.IsNullOrWhiteSpace(Symbol)) _ = AnalyzeAsync();
    }

    [RelayCommand]
    private void SwitchToHolder()
    {
        if (IsHolderMode) return;
        _mode = "holder";
        RaiseModeProps();
        if (HolderResult == null && !IsHolderLoading && !string.IsNullOrWhiteSpace(Symbol)) _ = QueryHolderAsync();
    }

    // ==================== 分析模式 ====================

    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private bool _isTechExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private AnalysisResult? _result;

    public bool HasResult => Result != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrevious))]
    private Models.AnalysisHistory? _previousAnalysis;

    public bool HasPrevious => PreviousAnalysis != null;
    [ObservableProperty] private int _scoreChange;
    [ObservableProperty] private string _scoreChangeText = "";

    // ==================== 持有模式 ====================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSkeleton))]
    private bool _isHolderLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHolderResult))]
    [NotifyPropertyChangedFor(nameof(HasSupply))]
    [NotifyPropertyChangedFor(nameof(Supply))]
    [NotifyPropertyChangedFor(nameof(HasOfficialSites))]
    [NotifyPropertyChangedFor(nameof(ShowSkeleton))]
    private HolderQueryResult? _holderResult;

    public bool HasHolderResult => HolderResult != null;
    public SupplyInfo? Supply => HolderResult?.Supply;
    public bool HasSupply => Supply != null && Supply.HasAny;

    /// <summary>官方区块链浏览器（项目方登记）—— 盯不住的币就靠这一行给出口</summary>
    public bool HasOfficialSites => HolderResult != null && HolderResult.OfficialSites.Count > 0;

    /// <summary>有主要链的合约地址；决定「各链合约地址」那个折叠卡显不显示
    /// （原生币没有合约，留着会是个空卡挡在官方浏览器上面）</summary>
    public bool HasContracts => MainContracts.Count > 0;

    /// <summary>当前选中链的持币分布</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDistribution))]
    [NotifyPropertyChangedFor(nameof(Top10Label))]
    [NotifyPropertyChangedFor(nameof(Top50Label))]
    private HolderDistribution? _distribution;

    public bool HasDistribution => Distribution != null && Distribution.HasRows;
    public string Top10Label => "前 10 大";
    public string Top50Label => Distribution != null && Distribution.Scanned < 50
        ? $"前 {Distribution.Scanned} 大"
        : "前 50 大";

    /// <summary>链切换器</summary>
    public ObservableCollection<ChainOption> ChainOptions { get; } = new();

    [ObservableProperty] private ChainOption? _selectedChain;

    /// <summary>不支持 / 失败 / 无数据时的提示（一句话）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHolderNotice))]
    private string _holderNotice = "";

    public bool HasHolderNotice => !string.IsNullOrWhiteSpace(HolderNotice);

    /// <summary>提示旁边是否给一个"切到 ETH"的出口</summary>
    [ObservableProperty] private bool _canSwitchToEth;

    /// <summary>点地址后短暂高亮的那个地址（1.5 秒后清空）</summary>
    [ObservableProperty] private string _copiedAddress = "";

    /// <summary>合约地址列表是否展开</summary>
    [ObservableProperty] private bool _isContractExpanded;

    /// <summary>可查链的提示文案</summary>
    [ObservableProperty] private string _supportedChainsText = "";

    /// <summary>另有几条链查不了持币（链切换器旁的一句小字）</summary>
    [ObservableProperty] private string _unsupportedChainsText = "";

    /// <summary>主要链上的合约地址 —— 只放本程序认识的那些，
    /// 避免 CoinGecko 的内部标识（huobi-token / near-protocol 等）裸奔占地方</summary>
    public ObservableCollection<HolderLink> MainContracts { get; } = new();

    /// <summary>其余链的条数（折叠显示）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOtherContracts))]
    [NotifyPropertyChangedFor(nameof(OtherContractsText))]
    private int _otherContractCount;

    public bool HasOtherContracts => OtherContractCount > 0;
    public string OtherContractsText => OtherContractCount > 0 ? $"另有 {OtherContractCount} 条" : "";

    /// <summary>骨架只在「还没解析出币种」时显示；解析完就交给各卡片自己填，避免重复渲染</summary>
    public bool ShowSkeleton => IsHolderLoading && HolderResult == null;

    // ==================== 构造 ====================

    public CoinAnalysisViewModel() : this(null!, "", "") { }
    public CoinAnalysisViewModel(DatabaseService db) : this(db, "", "") { }

    public CoinAnalysisViewModel(DatabaseService db, string initialSymbol = "", string autoAction = "")
    {
        _db = db;
        if (!string.IsNullOrWhiteSpace(initialSymbol))
        {
            Symbol = initialSymbol;
            if (autoAction == "holder") _mode = "holder";
            RaiseModeProps();

            // 坑位直达：自动执行对应模式
            if (autoAction == "analyze")
                _ = AnalyzeAsync();
            else if (autoAction == "holder")
                _ = QueryHolderAsync();
        }
        else
        {
            RaiseModeProps();
        }
    }

    // ==================== 分析 ====================

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        var sym = Symbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        IsAnalyzing = true;
        Result = null;
        PreviousAnalysis = null;
        Status = string.Format("正在拉取 {0} 数据...", sym);

        try
        {
            var raw = await _api.FetchAsync(sym, _cts.Token);
            if (_cts.IsCancellationRequested) return;

            Status = string.Format("正在分析 {0}...", sym);
            Result = await Task.Run(() => BinanceAnalyzer.Analyze(raw), _cts.Token);

            if (Result.Symbol == "")
                Status = string.Format("未找到 {0} 的数据", sym);
            else
            {
                Status = string.Format("{0} 分析完成", Result.Symbol);
                if (_db != null)
                {
                    try
                    {
                        PreviousAnalysis = await _db.GetLatestAnalysisAsync(Result.Symbol);
                        if (PreviousAnalysis != null)
                        {
                            ScoreChange = Result.Summary.Score - PreviousAnalysis.Score;
                            ScoreChangeText = ScoreChange > 0
                                ? string.Format("▲ 趋势转好 +{0}分", ScoreChange)
                                : ScoreChange < 0
                                    ? string.Format("▼ 趋势转差 {0}分", ScoreChange)
                                    : "● 趋势持平";
                        }
                        await _db.SaveAnalysisHistoryAsync(new Models.AnalysisHistory
                        {
                            Symbol = Result.Symbol,
                            Score = Result.Summary.Score,
                            Summary = Result.Summary.Summary,
                            Conclusion = Result.Summary.Conclusion,
                            Price = Result.Price,
                            Change24h = Result.Change24h,
                            CreatedAt = DateTime.Now
                        });
                    }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            Status = "分析已取消";
        }
        catch (Exception ex)
        {
            Status = "分析失败: " + ex.Message;
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    // ==================== 主力分析模式 ====================

    private readonly MainForceDataService _mainForceApi = new();
    /// <summary>60 秒结果缓存（按币种）。冷却期内再点，一个请求都不发，直接复用。</summary>
    private readonly Dictionary<string, (DateTime At, MainForceResult Result)> _mainForceCache = new();
    private CancellationTokenSource? _mainForceCts;

    private const int MainForceCoolSeconds = 60;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMainForce))]
    [NotifyPropertyChangedFor(nameof(MainForceHint))]
    private MainForceResult? _mainForceResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunMainForceCommand))]
    private bool _isMainForceRunning;

    [ObservableProperty] private string _mainForceStatusText = "";

    /// <summary>算出来了、而且真有数据（币安没这个币时不渲染面板）</summary>
    public bool HasMainForce => MainForceResult is { HasData: true };

    /// <summary>算过但没数据时给一句话说明</summary>
    public string MainForceHint => MainForceResult?.Error ?? "";

    private bool CanRunMainForce => !IsMainForceRunning;

    /// <summary>
    /// 点「主力」= 切到主力模式 + 开始分析。
    /// 三层防连点：① 计算中命令禁用；② 60 秒内再点直接复用缓存、零请求；③ 缓存按币种分开存。
    /// 不做自动刷新 —— 只有点击才跑。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunMainForce))]
    private async Task RunMainForceAsync()
    {
        if (!IsMainForceMode) { _mode = "mainforce"; RaiseModeProps(); }

        var sym = Symbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) { MainForceStatusText = "先填币种"; return; }

        // ②③ 冷却期内 → 复用上次结果，不发任何请求
        if (_mainForceCache.TryGetValue(sym, out var cached))
        {
            var age = (DateTime.Now - cached.At).TotalSeconds;
            if (age < MainForceCoolSeconds)
            {
                MainForceResult = cached.Result;
                MainForceStatusText = $"完成 {cached.At:HH:mm:ss} · {MainForceCoolSeconds - (int)age} 秒内不重复请求";
                return;
            }
        }

        _mainForceCts?.Cancel();
        _mainForceCts = new CancellationTokenSource();
        var ct = _mainForceCts.Token;

        IsMainForceRunning = true;
        MainForceStatusText = "计算中…";
        try
        {
            var raw = await _mainForceApi.FetchAsync(sym, ct);
            if (ct.IsCancellationRequested) return;

            var res = await Task.Run(() => MainForceAnalyzer.Analyze(raw, sym), ct);
            if (ct.IsCancellationRequested) return;

            MainForceResult = res;
            _mainForceCache[sym] = (DateTime.Now, res);
            MainForceStatusText = res.HasData
                ? $"完成 {DateTime.Now:HH:mm:ss} · {MainForceCoolSeconds} 秒内不重复请求"
                : (res.Error.Length > 0 ? res.Error : "无数据");
        }
        catch (OperationCanceledException) { MainForceStatusText = "已取消"; }
        catch (Exception ex) { MainForceStatusText = "分析失败: " + ex.Message; }
        finally { IsMainForceRunning = false; }
    }

    // ==================== 持有 ====================

    [RelayCommand]
    private async Task QueryHolderAsync()
    {
        var sym = Symbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;

        _holderCts?.Cancel();
        _holderCts = new CancellationTokenSource();
        _chainCts?.Cancel();
        _chainCts = new CancellationTokenSource();
        var ct = _holderCts.Token;

        // 先把骨架亮出来 —— 绝不空等网络
        HolderResult = null;
        Distribution = null;
        ChainOptions.Clear();
        SelectedChain = null;
        MainContracts.Clear();
        OnPropertyChanged(nameof(HasContracts));
        HolderNotice = "";
        CanSwitchToEth = false;
        IsHolderLoading = true;
        Status = string.Format("正在查询 {0} 的持币数据...", sym);

        try
        {
            // ① 币种 → 各链合约 + 供应量（CoinGecko）
            var q = await CoinGeckoService.QueryAsync(sym);
            if (ct.IsCancellationRequested) return;
            HolderResult = q;

            if (q.Error != null)
            {
                HolderNotice = q.Error;
                Status = q.Error;
                return;
            }

            if (q.Links.Count == 0)
            {
                HolderNotice = q.IsNativeCoin
                    ? "原生币，链上无代币合约"
                    : "未找到任何链上的合约地址";
                Status = string.Format("{0} 无合约地址数据", sym);
                return;
            }

            // ② 分成两拨：
            //    · 合约地址只列「本程序认识的链」，其余（CoinGecko 内部标识）折叠成一句计数
            //    · 链切换器只收「能查持币的链」—— 查不了的列出来只会误导
            MainContracts.Clear();
            foreach (var link in q.Links)
                if (!string.IsNullOrEmpty(ChainCatalog.KeyByCoingeckoId(link.Chain)))
                    MainContracts.Add(link);

            OtherContractCount = q.Links.Count - MainContracts.Count;
            OnPropertyChanged(nameof(HasContracts));

            var unsupportedCount = q.Links.Count(l => !HolderDistributionService.Supports(l.Chain));
            UnsupportedChainsText = unsupportedCount > 0
                ? $"另有 {unsupportedCount} 条链不支持持币查询"
                : "";

            foreach (var c in q.Links
                        .Where(l => HolderDistributionService.Supports(l.Chain))
                        .Select(l => new ChainOption
                        {
                            Cg = l.Chain,
                            Display = ShortChainName(l),
                            Contract = l.Contract,
                            Supported = true,
                        })
                        .OrderBy(c => c.Cg == "ethereum" ? 0 : 1))
                ChainOptions.Add(c);

            SupportedChainsText = ChainOptions.Count > 0
                ? string.Join(" · ", ChainOptions.Select(c => c.Display))
                : "";

            // ③ 默认选 ETH；ETH 不可用就选第一个可查链
            if (ChainOptions.Count == 0)
            {
                CanSwitchToEth = false;
                HolderNotice = string.Format(
                    "{0} 的合约在 {1} 上，但都没有可用的持币数据源，查不到",
                    sym, string.Join("、", MainContracts.Select(l => l.DisplayName)));
                Status = "该币暂无支持的链";
                return;
            }

            var first = ChainOptions.FirstOrDefault(c => c.Cg == "ethereum") ?? ChainOptions[0];
            CanSwitchToEth = first.Cg != "ethereum" && ChainOptions.Any(c => c.Cg == "ethereum");

            await LoadChainAsync(first, _chainCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            HolderNotice = "查询失败: " + ex.Message;
            Status = "查询失败";
        }
        finally
        {
            // 被取消说明有更新的查询在跑，loading 交给它，别在这里关掉
            if (!ct.IsCancellationRequested) IsHolderLoading = false;
        }
    }

    [RelayCommand]
    private async Task SelectChainAsync(ChainOption? opt)
    {
        if (opt == null || !opt.Supported) return;
        if (ReferenceEquals(opt, SelectedChain)) return;

        // 快速连点：作废上一个还在跑的链查询，保证界面最终落到最后点的那个链
        _chainCts?.Cancel();
        _chainCts = new CancellationTokenSource();

        Distribution = null;
        HolderNotice = "";
        CanSwitchToEth = opt.Cg != "ethereum" && ChainOptions.Any(c => c.Cg == "ethereum");
        try
        {
            await LoadChainAsync(opt, _chainCts.Token);
        }
        catch (OperationCanceledException) { }
        // loading 由 LoadChainAsync 收尾：被取消时不关，让新请求继续显示加载态
    }

    /// <summary>切到 ETH（提示条上的出口）</summary>
    [RelayCommand]
    private async Task SwitchToEthAsync()
    {
        var eth = ChainOptions.FirstOrDefault(c => c.Cg == "ethereum");
        if (eth != null) await SelectChainAsync(eth);
    }

    /// <summary>重试当前链</summary>
    [RelayCommand]
    private async Task RetryHolderAsync()
    {
        if (SelectedChain is { Supported: true } sel)
            await SelectChainAsync(sel);
        else
            await QueryHolderAsync();
    }

    private async Task LoadChainAsync(ChainOption opt, CancellationToken ct)
    {
        foreach (var c in ChainOptions) c.IsSelected = ReferenceEquals(c, opt);
        SelectedChain = opt;

        IsHolderLoading = true;
        try
        {
            var cfg = ConfigService.Load();
            var proxy = cfg.ProxyEnabled && !string.IsNullOrWhiteSpace(cfg.ProxyAddress) ? cfg.ProxyAddress : null;
            var dist = await HolderDistributionService.FetchAsync(opt.Cg, opt.Contract, proxy, ct);
            if (ct.IsCancellationRequested) return;

            if (dist == null)
            {
                HolderNotice = string.Format("{0} 链上的持币数据获取失败（数据源无响应）", opt.Display);
                Status = "获取失败";
                return;
            }

            Distribution = dist;
            Status = string.Format("{0} {1} 链持币分布查询完成", Symbol, opt.Display);
        }
        finally
        {
            // 被取消说明用户在点别的链，loading 交给新请求
            if (!ct.IsCancellationRequested) IsHolderLoading = false;
        }
    }

    /// <summary>链切换器上的短名（ETH / ARB / OP…）—— 用本程序链目录里的显示名，比 CoinGecko 长名省地方</summary>
    private static string ShortChainName(HolderLink link)
    {
        // unichain 在链目录里的短名恰好是 UNI，会和币种符号混，这里单独写成 Unichain
        if (link.Chain == "unichain") return "Unichain";
        var key = ChainCatalog.KeyByCoingeckoId(link.Chain);
        var def = key != null ? ChainCatalog.Get(key) : null;
        return def?.Display ?? link.DisplayName;
    }

    // ==================== 地址交互 ====================

    /// <summary>点地址 = 复制完整地址，行内闪一下"已复制"</summary>
    [RelayCommand]
    private async Task CopyAddressAsync(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        try { Clipboard.SetText(address); } catch { return; }

        CopiedAddress = address;
        await Task.Delay(1500);
        if (CopiedAddress == address) CopiedAddress = "";
    }

    /// <summary>点官方浏览器 chip = 用系统默认浏览器打开（地址来自 CoinGecko 登记，已过滤）</summary>
    [RelayCommand]
    private void OpenSite(OfficialSite? site)
    {
        var url = site?.Url;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Status = "打开失败: " + ex.Message; }
    }

    /// <summary>点 ↗ = 跳该链的区块浏览器</summary>
    [RelayCommand]
    private void OpenAddress(HolderRow? row)
    {
        var url = row?.Url;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}
