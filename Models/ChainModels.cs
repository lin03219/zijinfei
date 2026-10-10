using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FundingRateMonitor.Models;

/// <summary>地址身份类型</summary>
public enum AddressKind
{
    Unknown,          // 未知
    Contract,         // 合约（池子 / 路由 / 协议）
    ExchangeChannel,  // 交易所提币通道：nonce 极高 + 代币余额≈0
    ExchangeWallet,   // 交易所钱包：来自内置标签库
    MarketMaker,      // 做市商 / 高频地址：频繁双向 + 大额
    Pool,             // DEX 池子
}

/// <summary>转账的业务方向（相对交易所的语义）</summary>
public enum TransferDirection
{
    Normal,           // 普通转账
    IntoExchange,     // 流入交易所 —— 抛压信号
    OutOfExchange,    // 流出交易所 —— 提币囤货 / 转去做市
    ExchangeInternal, // 交易所之间
    Aggregation,      // 归集：短时间内多地址汇入同一地址
    PoolInteraction,  // 与 DEX 池子交互
}

/// <summary>资金流分类 —— 决定"这笔到底重不重要"</summary>
public enum TransferCategory
{
    Unknown,        // 认不出（普通钱包）
    Deposit,        // 散户充值：普通地址 → 交易所每用户充值地址（噪音）
    HotIn,          // 热钱包流入：普通地址 → 交易所热钱包（备货）
    HotOut,         // 提币：交易所热钱包 → 普通地址（撤离/转做市）
    Aggregation,    // 归集：交易所地址 → 同一家交易所地址（内部调拨，最强信号）
    CrossExchange,  // 跨所调拨：不同交易所之间
    MarketMakerAction, // 做市商动作：做市商 ↔ 交易所（调库存，常是行情前兆）
}

/// <summary>
/// 链定义。RPC 地址按 publicnode 命名规则由 RpcSlug 推导；
/// 只收录 2026-09-23 实测可用的免费公共节点。
/// </summary>
public sealed class ChainDef
{
    public string Key { get; init; } = "";
    public string Display { get; init; } = "";
    /// <summary>RPC 子域名；不填则与 Key 相同</summary>
    public string? RpcSlug { get; init; }
    /// <summary>CoinGecko /asset_platforms 的 id，用于把币映射到该链的合约地址</summary>
    public string Cg { get; init; } = "";
    public int ChainId { get; init; }
    public string BadgeBg { get; init; } = "#F1EFE8";
    public string BadgeFg { get; init; } = "#5F5E5A";
    /// <summary>HTTP 主端点覆盖（默认按 Slug 推导）</summary>
    public string? HttpUrlOverride { get; init; }
    /// <summary>HTTP 备用端点：主端点对该方法返 403/400 时自动改走这里</summary>
    public string? HttpFallback { get; init; }
    /// <summary>该链没有可用的免费 WSS 订阅端点 —— 只识别、不订阅（避免无限重连刷日志）</summary>
    public bool NoSubscribe { get; init; }
    /// <summary>出块秒数（回溯时估算事件时刻用，不必精确）</summary>
    public double BlockSeconds { get; init; } = 12;

    private string Slug => string.IsNullOrEmpty(RpcSlug) ? Key : RpcSlug!;
    public string WssUrl => $"wss://{Slug}-rpc.publicnode.com";
    public string HttpUrl => HttpUrlOverride ?? $"https://{Slug}-rpc.publicnode.com";
    public bool IsEvm => ChainId > 0;
}

public static class ChainCatalog
{
    public static readonly IReadOnlyDictionary<string, ChainDef> All = new Dictionary<string, ChainDef>
    {
        // ---- EVM（实测 22 条可用）----
        ["bsc"] = new() { Key = "bsc", Display = "BSC", Cg = "binance-smart-chain", ChainId = 56, BadgeBg = "#FAEEDA", BadgeFg = "#854F0B", BlockSeconds = 0.75 },
        ["ethereum"] = new() { Key = "ethereum", Display = "ETH", Cg = "ethereum", ChainId = 1, BadgeBg = "#E6F1FB", BadgeFg = "#185FA5" },
        ["base"] = new() { Key = "base", Display = "BASE", Cg = "base", ChainId = 8453, BadgeBg = "#EEEDFE", BadgeFg = "#534AB7", BlockSeconds = 2 },
        // ARB 的 publicnode 对 eth_getLogs 一律返 403（不是限流，是该节点按方法限权）：
        // HTTP 走官方备用端点，WSS 订阅仍用 publicnode（实测正常）。
        ["arbitrum-one"] = new() { Key = "arbitrum-one", Display = "ARB", Cg = "arbitrum-one", ChainId = 42161, BadgeBg = "#E1F5EE", BadgeFg = "#0F6E56", BlockSeconds = 0.26, HttpFallback = "https://arb1.arbitrum.io/rpc" },
        ["optimism"] = new() { Key = "optimism", Display = "OP", Cg = "optimistic-ethereum", ChainId = 10, BadgeBg = "#FCEBEB", BadgeFg = "#A32D2D", BlockSeconds = 2 },
        ["polygon-bor"] = new() { Key = "polygon-bor", Display = "POL", Cg = "polygon-pos", ChainId = 137, BadgeBg = "#EEEDFE", BadgeFg = "#3C3489", BlockSeconds = 2.1 },
        ["avalanche-c-chain"] = new() { Key = "avalanche-c-chain", Display = "AVAX", Cg = "avalanche", ChainId = 43114, BadgeBg = "#FCEBEB", BadgeFg = "#791F1F", BlockSeconds = 2 },
        ["linea"] = new() { Key = "linea", Display = "LINEA", Cg = "linea", ChainId = 59144, BadgeBg = "#F1EFE8", BadgeFg = "#444441" },
        ["scroll"] = new() { Key = "scroll", Display = "SCROLL", Cg = "scroll", ChainId = 534352, BadgeBg = "#FAEEDA", BadgeFg = "#633806" },
        ["mantle"] = new() { Key = "mantle", Display = "MNT", Cg = "mantle", ChainId = 5000, BadgeBg = "#E1F5EE", BadgeFg = "#085041" },
        ["blast"] = new() { Key = "blast", Display = "BLAST", Cg = "blast", ChainId = 81457, BadgeBg = "#FAEEDA", BadgeFg = "#854F0B" },
        ["gnosis"] = new() { Key = "gnosis", Display = "GNOSIS", Cg = "xdai", ChainId = 100, BadgeBg = "#EAF3DE", BadgeFg = "#3B6D11" },
        ["celo"] = new() { Key = "celo", Display = "CELO", Cg = "celo", ChainId = 42220, BadgeBg = "#EAF3DE", BadgeFg = "#27500A" },
        ["sonic"] = new() { Key = "sonic", Display = "SONIC", Cg = "sonic", ChainId = 146, BadgeBg = "#E1F5EE", BadgeFg = "#0F6E56" },
        ["unichain"] = new() { Key = "unichain", Display = "UNI", Cg = "unichain", ChainId = 130, BadgeBg = "#FBEAF0", BadgeFg = "#993556" },
        ["berachain"] = new() { Key = "berachain", Display = "BERA", Cg = "berachain", ChainId = 80094, BadgeBg = "#FAEEDA", BadgeFg = "#633806" },
        ["opbnb"] = new() { Key = "opbnb", Display = "opBNB", Cg = "opbnb", ChainId = 204, BadgeBg = "#FAEEDA", BadgeFg = "#854F0B" },
        ["taiko"] = new() { Key = "taiko", Display = "TAIKO", Cg = "taiko", ChainId = 167000, BadgeBg = "#FBEAF0", BadgeFg = "#72243E" },
        ["ink"] = new() { Key = "ink", Display = "INK", Cg = "ink", ChainId = 57073, BadgeBg = "#EEEDFE", BadgeFg = "#534AB7" },
        ["soneium"] = new() { Key = "soneium", Display = "SONEIUM", Cg = "soneium", ChainId = 1868, BadgeBg = "#F1EFE8", BadgeFg = "#444441" },
        ["metis-andromeda"] = new() { Key = "metis-andromeda", Display = "METIS", RpcSlug = "metis", Cg = "metis-andromeda", ChainId = 1088, BadgeBg = "#E1F5EE", BadgeFg = "#085041" },
        // HyperEVM：publicnode 与官方端点实测都没有 WSS（404/405）→ 标记为只识别、不订阅
        ["hyperevm"] = new() { Key = "hyperevm", Display = "HYPER", RpcSlug = "hyperliquid", Cg = "hyperevm", ChainId = 999, BadgeBg = "#E1F5EE", BadgeFg = "#0F6E56", NoSubscribe = true, BlockSeconds = 1 },
        // ---- 非 EVM（一期只识别、不订阅；订阅协议不同，二期单独适配）----
        ["solana"] = new() { Key = "solana", Display = "SOL", Cg = "solana", BadgeBg = "#EEEDFE", BadgeFg = "#534AB7" },
        ["sui"] = new() { Key = "sui", Display = "SUI", Cg = "sui", BadgeBg = "#E6F1FB", BadgeFg = "#0C447C" },
        ["starknet"] = new() { Key = "starknet", Display = "STARK", Cg = "starknet", BadgeBg = "#F1EFE8", BadgeFg = "#2C2C2A" },
        ["bitcoin"] = new() { Key = "bitcoin", Display = "BTC", Cg = "ordinals", BadgeBg = "#FAEEDA", BadgeFg = "#633806" },
    };

    public static ChainDef? Get(string key) => All.TryGetValue(key, out var d) ? d : null;
    public static string DisplayOf(string key) => Get(key)?.Display ?? key.ToUpperInvariant();

    /// <summary>CoinGecko platform id -> 本程序链 Key</summary>
    public static string? KeyByCoingeckoId(string cgId)
    {
        foreach (var kv in All)
            if (string.Equals(kv.Value.Cg, cgId, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        return null;
    }
}

/// <summary>某个币在某条链上的合约</summary>
public sealed class TokenContract
{
    public string Symbol { get; init; } = "";
    public string ChainKey { get; init; } = "";
    public string Address { get; init; } = "";
    /// <summary>代币精度，未知时按 18 处理</summary>
    public int Decimals { get; set; } = 18;
    public string ChainDisplay => ChainCatalog.DisplayOf(ChainKey);
    public string ShortAddress => Address.Length > 10 ? Address[..6] + "…" + Address[^4..] : Address;
}

/// <summary>一条链上抓到的转账事件（界面流水行）</summary>
public sealed class ChainTransferEvent
{
    public DateTime Time { get; init; } = DateTime.Now;
    public string Symbol { get; init; } = "";
    public string ChainKey { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public decimal Amount { get; init; }
    public decimal UsdValue { get; init; }
    public TransferDirection Direction { get; init; } = TransferDirection.Normal;
    // 品牌标签用 set 而非 init：库里存的是**落库那一刻**的判定结果，那时标签表
    // 可能还没收录该地址，于是写死了兜底词。窗口恢复历史时要用当前表刷一遍
    // （见 ChainMonitorService.RelabelFromTable），只补不覆盖。
    public string FromLabel { get; set; } = "";
    public string ToLabel { get; set; } = "";
    public string TxHash { get; init; } = "";
    public ulong BlockNumber { get; init; }
    /// <summary>这条是加币时回溯补进来的（时刻按出块速度估算）</summary>
    public bool IsBackfill { get; init; }

    public string ChainDisplay => ChainCatalog.DisplayOf(ChainKey);
    public string ChainBadgeBg => ChainCatalog.Get(ChainKey)?.BadgeBg ?? "#F1EFE8";
    public string ChainBadgeFg => ChainCatalog.Get(ChainKey)?.BadgeFg ?? "#5F5E5A";

    public string TimeText
    {
        get
        {
            var span = DateTime.Now - Time;
            if (span.TotalSeconds < 60) return "刚刚";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
            return $"{(int)span.TotalDays} 天前";
        }
    }

    public string UsdText => ChainSymbolState.FormatMoney(UsdValue);

    /// <summary>
    /// 方向文案。
    /// "交易所"目前只有"是 / 不是"这一层的通用判断，还分不出是哪一家
    /// —— 要显示"转入币安 / 转出 BIT"必须接地址标签库。
    /// 非交易所的转账不再一律写"普通转账"（毫无信息量），改成给出对手方类型。
    /// </summary>
    public string DirectionText => Direction switch
    {
        // 认得出是哪家交易所就直接写出来（"流入币安"），认不出就退回通用说法
        TransferDirection.IntoExchange => ToLabel is "未知" or "" ? "流入交易所" : $"流入{ToLabel}",
        TransferDirection.OutOfExchange => FromLabel is "未知" or "" ? "流出交易所" : $"流出{FromLabel}",
        TransferDirection.ExchangeInternal => $"{FromLabel} ↔ {ToLabel}",
        TransferDirection.Aggregation => "集中归集",
        TransferDirection.PoolInteraction => "池子交互",
        _ => FromLabel == "未知" && ToLabel == "未知" ? "地址未识别" : $"{FromLabel} → {ToLabel}",
    };

    /// <summary>界面着色：流入交易所标红（抛压），流出标绿（囤货）</summary>
    public string DirectionColor => Direction switch
    {
        TransferDirection.IntoExchange => "#E24B4A",
        TransferDirection.OutOfExchange => "#639922",
        TransferDirection.Aggregation => "#854F0B",
        TransferDirection.ExchangeInternal => "#888888",
        _ => "#8C8C8C",
    };

    /// <summary>资金流分类（由两端地址的标签与身份推出）</summary>
    public TransferCategory Category { get; init; } = TransferCategory.Unknown;

    public string CategoryText
    {
        get
        {
            var s = Category switch
            {
                TransferCategory.Aggregation   => "归集",
                TransferCategory.HotIn         => "热钱包流入",
                TransferCategory.HotOut        => "提币",
                TransferCategory.Deposit       => "散户充值",
                TransferCategory.CrossExchange => "跨所调拨",
                TransferCategory.MarketMakerAction => "做市商动作",
                _                              => "—",
            };
            return IsBackfill ? s + "·补" : s;
        }
    }

    /// <summary>橙=归集（最强信号）· 红=流入 · 绿=提币 · 紫=做市商动作 · 灰=散户充值</summary>
    public string CategoryColor => Category switch
    {
        TransferCategory.Aggregation   => "#BA7517",
        TransferCategory.HotIn         => "#E24B4A",
        TransferCategory.HotOut        => "#639922",
        TransferCategory.Deposit       => "#888780",
        TransferCategory.CrossExchange => "#534AB7",
        TransferCategory.MarketMakerAction => "#7B61C4",
        _                              => "#8C8C8C",
    };

    /// <summary>是否计入主指标（热钱包进出 / 归集 / 跨所）——散户充值、做市商动作都不算</summary>
    public bool IsMainMetric => Category is TransferCategory.HotIn
                                          or TransferCategory.HotOut
                                          or TransferCategory.Aggregation
                                          or TransferCategory.CrossExchange;

    /// <summary>
    /// 对净额的影响：热钱包流入记正、提币记负；
    /// 归集与跨所属于交易所内部调动、做市商动作属于第三方库存调动，都不产生净方向；
    /// 散户充值同样单列，不计入。
    /// </summary>
    public decimal NetContribution => Category switch
    {
        TransferCategory.HotIn  => UsdValue,
        TransferCategory.HotOut => -UsdValue,
        _                       => 0m,
    };

    public string PathText => Short(From) + " → " + Short(To);

    private static string Short(string a) => a.Length > 10 ? a[..6] + "…" + a[^4..] : a;
}

/// <summary>某个币的链上汇总状态</summary>
public partial class ChainSymbolState : ObservableObject
{
    private readonly HashSet<string> _activeChains = new();

    public ChainSymbolState(string symbol) { Symbol = symbol; }

    public string Symbol { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetFlowText))]
    [NotifyPropertyChangedFor(nameof(NetFlowColor))]
    [NotifyPropertyChangedFor(nameof(NetFlowArrow))]
    private decimal _netExchangeFlow;    // 正 = 净流入交易所

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BigCountText))]
    private int _bigCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BigCountText))]
    private int _totalCount;
    [ObservableProperty] private DateTime? _lastBigAt;
    [ObservableProperty] private string _activeChainsText = "";

    public string NetFlowText
    {
        get
        {
            var v = Math.Abs(NetExchangeFlow);
            if (v < 1) return "—";
            var s = v >= 1_000_000 ? (v / 1_000_000).ToString("0.00") + "M"
                  : v >= 1_000 ? (v / 1_000).ToString("0.#") + "K"
                  : v.ToString("0");
            return (NetExchangeFlow >= 0 ? "净流入交易所 $" : "净流出交易所 $") + s;
        }
    }

    public string NetFlowColor => NetExchangeFlow switch
    {
        > 1 => "#E24B4A",     // 净流入：红
        < -1 => "#639922",    // 净流出：绿
        _ => "#AAAAAA",
    };

    public string NetFlowArrow => NetExchangeFlow switch { > 1 => "↓", < -1 => "↑", _ => "" };

    public string BigCountText => BigCount > 0 ? $"大额 {BigCount} 笔 / 共 {TotalCount} 笔" : $"共 {TotalCount} 笔";

    public void NoteChain(string chainKey)
    {
        if (_activeChains.Add(chainKey))
            ActiveChainsText = string.Join(" · ",
                _activeChains.Select(ChainCatalog.DisplayOf).OrderBy(x => x, StringComparer.Ordinal));
    }

    // ==================== 资金流分类汇总 ====================
    // 主指标净额 = 热钱包流入 − 提币；散户充值与归集都不产生净方向，单独列出
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MainNetText))]
    [NotifyPropertyChangedFor(nameof(MainNetColor))]
    [NotifyPropertyChangedFor(nameof(MainNetArrow))]
    [NotifyPropertyChangedFor(nameof(MainNetAllText))]
    [NotifyPropertyChangedFor(nameof(MainNetAllColor))]
    private decimal _hotInFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MainNetText))]
    [NotifyPropertyChangedFor(nameof(MainNetColor))]
    [NotifyPropertyChangedFor(nameof(MainNetArrow))]
    [NotifyPropertyChangedFor(nameof(MainNetAllText))]
    [NotifyPropertyChangedFor(nameof(MainNetAllColor))]
    private decimal _hotOutFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AggText))]
    [NotifyPropertyChangedFor(nameof(HasSubFlows))]
    private decimal _aggFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AggText))]
    private int _aggCount;

    // 跨所调拨：与归集同类（都是交易所内部/之间搬动，不产生净方向），但语义不同。
    // 原来两者一起累加进 AggFlow → 界面上「归集 $98.9万」其实掺着跨所（2026-09-30 拆开）。
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CrossText))]
    [NotifyPropertyChangedFor(nameof(HasSubFlows))]
    private decimal _crossFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CrossText))]
    private int _crossCount;

    [ObservableProperty]
    private decimal _depositFlow;

    [ObservableProperty]
    private int _depositCount;

    // 做市商动作：单独一类。做市商给交易所打币 = 备货（可能转手砸盘），
    // 交易所打给做市商 = 供货。两者都不并进热钱包净额，避免把第三方库存算成交易所动作。
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MmText))]
    [NotifyPropertyChangedFor(nameof(MmColor))]
    [NotifyPropertyChangedFor(nameof(MainNetAllText))]
    [NotifyPropertyChangedFor(nameof(MainNetAllColor))]
    [NotifyPropertyChangedFor(nameof(HasSubFlows))]
    private decimal _mmInFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MmText))]
    [NotifyPropertyChangedFor(nameof(MmColor))]
    [NotifyPropertyChangedFor(nameof(MainNetAllText))]
    [NotifyPropertyChangedFor(nameof(MainNetAllColor))]
    [NotifyPropertyChangedFor(nameof(HasSubFlows))]
    private decimal _mmOutFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MmText))]
    private int _mmCount;

    public decimal MainNet => HotInFlow - HotOutFlow;

    public string MainNetText
    {
        get
        {
            var v = Math.Abs(MainNet);
            if (v < 1) return "—";
            return (MainNet >= 0 ? "净流入 " : "净流出 ") + Money(v);
        }
    }

    public string MainNetColor => MainNet switch { > 1 => "#E24B4A", < -1 => "#639922", _ => "#AAAAAA" };
    public string MainNetArrow => MainNet switch { > 1 => "↓", < -1 => "↑", _ => "" };

    /// <summary>
    /// 含做市商的净额：做市商把货打进交易所同样是卖压（第三方库存），
    /// 只看热钱包会低估。两个口径同屏给，谁在主导一眼就看出来。
    /// </summary>
    public decimal MainNetAll => MainNet + (MmInFlow - MmOutFlow);
    public string MainNetAllText
    {
        get
        {
            var v = Math.Abs(MainNetAll);
            if (v < 1) return "含做市商 —";
            // ↓ = 币净流入交易所（与首页坑位、矩阵统一，2026-09-30）
            return (MainNetAll >= 0 ? "↓ 含做市商 " : "↑ 含做市商 ") + Money(v);
        }
    }
    public string MainNetAllColor => MainNetAll switch { > 1 => "#E24B4A", < -1 => "#639922", _ => "#AAAAAA" };
    public string AggText => AggFlow < 1 ? "—" : Money(AggFlow) + $" /{AggCount}笔";
    public string CrossText => CrossFlow < 1 ? "—" : Money(CrossFlow) + $" /{CrossCount}笔";

    /// <summary>归集 / 跨所 / 做市三项是否至少一项有值。
    /// 全空时卡片那一行整行隐藏 —— 这三项在多数币上长期为空，白占两行版面（2026-09-30）。</summary>
    public bool HasSubFlows => AggFlow >= 1 || CrossFlow >= 1 || MmVolume >= 1;
    public decimal MmVolume => MmInFlow + MmOutFlow;
    /// <summary>做市商：**进 / 出分开给**。原来只给合计（进+出）配一个箭头，
    /// 那个合计看着像净额，实际把进和出都算了 —— 最容易误读的一处（2026-09-30 改）。</summary>
    public string MmText => MmVolume < 1 ? "—"
        : $"进 {Money(MmInFlow)} / 出 {Money(MmOutFlow)} /{MmCount}笔";
    /// <summary>做市商汇总的方向色：入 = 红、出 = 绿</summary>
    public string MmColor => MmVolume < 1 ? "#AAAAAA" : (MmInFlow >= MmOutFlow ? "#E24B4A" : "#639922");

    /// <summary>按交易所拆分的资金流（界面矩阵用）</summary>
    public System.Collections.ObjectModel.ObservableCollection<ExchangeFlowRow> Flows { get; } =
        new System.Collections.ObjectModel.ObservableCollection<ExchangeFlowRow>();

    private ExchangeFlowRow FlowOf(string brand)
    {
        foreach (var r in Flows) if (r.Brand == brand) return r;
        var n = new ExchangeFlowRow(brand);
        Flows.Add(n);
        return n;
    }

    /// <summary>
    /// 金额一律按中文口径：亿 / 万。
    /// （原来用 M / K，同一屏里混着 $1.24M、$900K、$527.5K，数量级要比着看才好判断。）
    /// </summary>
    public static string FormatMoney(decimal v)
        => v >= 100_000_000 ? "$" + (v / 100_000_000).ToString("0.##") + "亿"
         : v >= 10_000 ? "$" + (v / 10_000).ToString("0.#") + "万"
         : "$" + v.ToString("0");

    private static string Money(decimal v) => FormatMoney(v);

    /// <summary>给 ExchangeFlowRow 复用的金额格式化</summary>
    internal static string MoneyOf(decimal v) => Money(v);

    public void Apply(ChainTransferEvent e, decimal bigThresholdUsd, bool hotOnly = true)
    {
        TotalCount++;
        NoteChain(e.ChainKey);

        // 兼容旧的"净流入交易所"（含散户充值）：坑位卡片与旧窗口仍作参考
        if (e.Direction == TransferDirection.IntoExchange) NetExchangeFlow += e.UsdValue;
        else if (e.Direction == TransferDirection.OutOfExchange) NetExchangeFlow -= e.UsdValue;

        // 交易所在哪一端 —— 决定这笔算到哪家头上
        var exLabel = e.Category switch
        {
            TransferCategory.HotIn or TransferCategory.Deposit => e.ToLabel,
            TransferCategory.HotOut or TransferCategory.Aggregation => e.FromLabel,
            // 做市商动作：交易所那一端才带品牌，按方向取
            TransferCategory.MarketMakerAction => e.Direction == TransferDirection.OutOfExchange
                                                 ? e.FromLabel : e.ToLabel,
            _ => "",
        };
        var brand = exLabel is "未知" or "交易所" or "" ? "" : exLabel;

        switch (e.Category)
        {
            case TransferCategory.HotIn:
                HotInFlow += e.UsdValue;
                if (brand.Length > 0) FlowOf(brand).HotIn += e.UsdValue;
                break;
            case TransferCategory.HotOut:
                HotOutFlow += e.UsdValue;
                if (brand.Length > 0) FlowOf(brand).HotOut += e.UsdValue;
                break;
            case TransferCategory.Aggregation:
                AggFlow += e.UsdValue; AggCount++;
                if (brand.Length > 0) { var r = FlowOf(brand); r.Agg += e.UsdValue; r.AggCount++; }
                break;
            case TransferCategory.CrossExchange:
                CrossFlow += e.UsdValue; CrossCount++;
                break;
            case TransferCategory.MarketMakerAction:
                // 单列统计，同时按交易所拆开 —— 做市商在给谁家调库存
                if (e.Direction == TransferDirection.OutOfExchange)
                {
                    MmOutFlow += e.UsdValue;
                    if (brand.Length > 0) FlowOf(brand).MmOut += e.UsdValue;
                }
                else
                {
                    MmInFlow += e.UsdValue;
                    if (brand.Length > 0) FlowOf(brand).MmIn += e.UsdValue;
                }
                MmCount++;
                break;
            case TransferCategory.Deposit:
                // 界面已不再单列这一档（它是散户噪音、本就不计入净额），
                // 但保留累加，以便"关掉只算热钱包"时仍能计进流入。
                DepositFlow += e.UsdValue; DepositCount++;
                if (!hotOnly) HotInFlow += e.UsdValue;
                break;
        }

        if (e.UsdValue >= bigThresholdUsd)
        {
            BigCount++;
            LastBigAt = e.Time;
        }
    }

    public void ResetSession()
    {
        NetExchangeFlow = 0; BigCount = 0; TotalCount = 0; LastBigAt = null;
        HotInFlow = 0; HotOutFlow = 0; AggFlow = 0; AggCount = 0;
        CrossFlow = 0; CrossCount = 0;
        DepositFlow = 0; DepositCount = 0;
        MmInFlow = 0; MmOutFlow = 0; MmCount = 0;
        Flows.Clear();
    }
}

/// <summary>按交易所拆分的资金流（矩阵里的一行）</summary>
public partial class ExchangeFlowRow : ObservableObject
{
    public ExchangeFlowRow(string brand) : this(brand, brand) { }

    public ExchangeFlowRow(string brand, string label) { Brand = brand; Label = label; }

    /// <summary>聚合键（合并行用固定键 "__others__"，所以缓存不会随行数变化而膨胀）</summary>
    public string Brand { get; }
    /// <summary>界面显示名（"其他 4 家"这类与 Brand 不同）</summary>
    public string Label { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotInText))]
    [NotifyPropertyChangedFor(nameof(NetText))]
    [NotifyPropertyChangedFor(nameof(NetColor))]
    [NotifyPropertyChangedFor(nameof(NetAllText))]
    [NotifyPropertyChangedFor(nameof(NetAllColor))]
    private decimal _hotIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotOutText))]
    [NotifyPropertyChangedFor(nameof(NetText))]
    [NotifyPropertyChangedFor(nameof(NetColor))]
    [NotifyPropertyChangedFor(nameof(NetAllText))]
    [NotifyPropertyChangedFor(nameof(NetAllColor))]
    private decimal _hotOut;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AggText))]
    private decimal _agg;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AggText))]
    private int _aggCount;

    // 矩阵界面已不再显示这一列（散户充值属噪音），但 ChainMonitorViewModel 的聚合仍按列取值，
    // 保留字段避免断链（2026-09-30）。
    [ObservableProperty]
    private decimal _deposit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MmText))]
    [NotifyPropertyChangedFor(nameof(MmColor))]
    [NotifyPropertyChangedFor(nameof(MmTip))]
    [NotifyPropertyChangedFor(nameof(NetAllText))]
    [NotifyPropertyChangedFor(nameof(NetAllColor))]
    private decimal _mmIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MmText))]
    [NotifyPropertyChangedFor(nameof(MmColor))]
    [NotifyPropertyChangedFor(nameof(MmTip))]
    [NotifyPropertyChangedFor(nameof(NetAllText))]
    [NotifyPropertyChangedFor(nameof(NetAllColor))]
    private decimal _mmOut;

    public decimal Net => HotIn - HotOut;
    /// <summary>含做市商的净额（同 ChainSymbolState.MainNetAll 口径）</summary>
    public decimal NetAll => Net + (MmIn - MmOut);
    public decimal MmVolume => MmIn + MmOut;
    /// <summary>体量：排序用（谁的动静大谁排前面）</summary>
    public decimal Volume => HotIn + HotOut + Agg + MmVolume;

    public string HotInText => HotIn < 1 ? "—" : ChainSymbolState.MoneyOf(HotIn);
    public string HotOutText => HotOut < 1 ? "—" : ChainSymbolState.MoneyOf(HotOut);
    public string AggText => Agg < 1 ? "—" : ChainSymbolState.MoneyOf(Agg) + (AggCount > 1 ? $" /{AggCount}笔" : "");

    // 矩阵三列统一：**↓ = 币净流入交易所（红，抛压）· ↑ = 净流出（绿）**，
    // 与首页坑位、上方卡片完全一致。
    // 做市商这里：↓ = 做市商把币打进交易所（红，备货），↑ = 交易所提给做市商（绿）。
    // （2026-09-30 改：原来矩阵用 ↑ 表示流入、卡片用 ↓，两处方向相反，最容易看反。）
    public string MmText => MmVolume < 1 ? "—"
        : (MmIn >= MmOut ? "↓ " : "↑ ") + ChainSymbolState.MoneyOf(MmVolume);
    public string MmColor => MmVolume < 1 ? "#AAAAAA" : (MmIn >= MmOut ? "#E24B4A" : "#639922");
    public string MmTip => MmVolume < 1 ? ""
        : $"做市商进出该交易所合计 {ChainSymbolState.MoneyOf(MmVolume)}（打进交易所 {ChainSymbolState.MoneyOf(MmIn)} / 交易所提出 {ChainSymbolState.MoneyOf(MmOut)}）";

    /// <summary>净额（只算热钱包）：↓ = 净流入交易所</summary>
    public string NetText => Math.Abs(Net) < 1 ? "—"
        : (Net > 0 ? "↓ " : "↑ ") + ChainSymbolState.MoneyOf(Math.Abs(Net));
    public string NetColor => Net switch { > 1 => "#E24B4A", < -1 => "#639922", _ => "#AAAAAA" };

    /// <summary>净额（热钱包 + 做市商）：↓ = 净流入交易所</summary>
    public string NetAllText => Math.Abs(NetAll) < 1 ? "—"
        : (NetAll > 0 ? "↓ " : "↑ ") + ChainSymbolState.MoneyOf(Math.Abs(NetAll));
    public string NetAllColor => NetAll switch { > 1 => "#E24B4A", < -1 => "#639922", _ => "#AAAAAA" };
}

/// <summary>链连接状态（链状态抽屉）</summary>
public partial class ChainConnectionStatus : ObservableObject
{
    public ChainConnectionStatus(string chainKey)
    {
        ChainKey = chainKey;
        Display = ChainCatalog.DisplayOf(chainKey);
    }

    public string ChainKey { get; }
    public string Display { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProblem))]
    [NotifyPropertyChangedFor(nameof(StateColor))]
    private string _state = "未启动";   // 未启动 / 连接中 / 正常 / 重连中

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContractCountText))]
    private int _contractCount;

    [ObservableProperty] private int _todayEvents;
    [ObservableProperty] private string _monitoredSymbols = "";
    [ObservableProperty] private long _lastBlock;

    // 只有"刚断开、正在退避重试"才算异常。连续失败到阈值后会转成"不可用"
    // （低频静默重试），那种情况不该一直挂在界面上当红字 —— 会盖住真正的问题。
    public bool IsProblem => State is "重连中";
    public string ContractCountText => $"{ContractCount} 个合约";

    public string StateColor => State switch
    {
        "正常" => "#639922",
        "连接中" => "#1E90FF",
        "重连中" => "#E24B4A",
        "不可用" => "#C8A200",   // 黄：暂时拿不到订阅，会自动低频重试
        "仅识别" => "#AAAAAA",   // 灰：该链没有免费订阅端点，只做地址识别
        _ => "#AAAAAA",
    };
}
