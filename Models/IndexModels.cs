using System.Collections.Generic;
using System.Linq;

namespace FundingRateMonitor.Models;

/// <summary>
/// 从库里读回来的一条成分快照（某币 × 某家 一行）。
///
/// 拆出来是因为读取口要带的信息变多了：除了成分本身，还要能拿到指数价 / 合约价
/// （界面打开时先用它渲染一屏，不用干等网络 —— 2026-10-01「秒开」），
/// 以及「变化前快照」特有的 <see cref="DetectedAt"/>。
/// </summary>
public sealed class IndexSnapshotRow
{
    /// <summary>这份快照是什么时候采集的。</summary>
    public System.DateTime CapturedAt { get; init; }

    /// <summary>
    /// 「变化前快照」专用：**发现这次变化**的时刻。
    /// 普通快照（基线）恒为 <see cref="System.DateTime.MinValue"/> —— 那种场合没有"变化"可言。
    /// </summary>
    public System.DateTime DetectedAt { get; init; }

    public string IndexSymbol { get; init; } = "";
    public decimal IndexPrice { get; init; }
    public decimal ContractPrice { get; init; }
    public List<IndexComponent> Components { get; init; } = new();
}

/// <summary>指数成分里的单个市场：某交易所的一条现货（或期货）报价。</summary>
public class IndexComponent
{
    /// <summary>交易所原始名（各接口大小写/命名不一，如 binance_futures、OKX_LINEAR_PERPETUAL）。</summary>
    public string Exchange { get; set; } = "";
    /// <summary>交易对（如 ONE/USDT）。</summary>
    public string Pair { get; set; } = "";
    /// <summary>该市场的价格。</summary>
    public decimal Price { get; set; }
    /// <summary>权重，0~1。</summary>
    public decimal Weight { get; set; }

    public bool IsSelf { get; set; }

    /// <summary>
    /// 复制一份「干净」的成分（不带差异标记）。
    ///
    /// 界面「秒开」铺的那一屏必须和基线里的对象**分开**：差异计算会给基线里的对象
    /// 打上 Removed 标记、再把它 Add 回当前列表；两边若共享同一个对象引用，
    /// 刚铺上屏的那一屏会被连带改脏，出现重复行（2026-10-01）。
    /// </summary>
    public IndexComponent CloneClean() => new()
    {
        Exchange = Exchange,
        Pair = Pair,
        Price = Price,
        Weight = Weight,
        IsSelf = IsSelf,
    };

    // ---- 与上次快照对比后的差异标记（界面据此高亮）----
    // ⚠️ 这两个必须 [JsonIgnore]：它们只是「本轮对比」的临时标记，不属于成分本身。
    // 一旦随快照落库，下一轮就会被当成「这个市场真实存在过」，导致重复推送（2026-09-30 修的幽灵行）。
    /// <summary>变化类型。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ComponentChangeKind ChangeKind { get; set; } = ComponentChangeKind.None;

    /// <summary>变化前的旧权重（仅「权重变化」时有值）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? OldWeight { get; set; }

    public bool IsChanged => ChangeKind != ComponentChangeKind.None;
    public bool IsAdded => ChangeKind == ComponentChangeKind.Added;
    public bool IsRemoved => ChangeKind == ComponentChangeKind.Removed;
    public bool IsWeightChanged => ChangeKind == ComponentChangeKind.WeightChanged;

    /// <summary>权重显示：有变化时显示「旧 → 新」，否则只有新值。</summary>
    public string WeightDisplay => OldWeight.HasValue
        ? $"{OldWeight.Value * 100:0.##}% → {Weight * 100:0.##}%"
        : WeightText;

    /// <summary>差异行的背景色（无变化返回空串，界面据此决定是否上色）。</summary>
    public string RowBackground => ChangeKind switch
    {
        ComponentChangeKind.Added => "#F2FBF6",
        ComponentChangeKind.Removed => "#FDF3F3",
        ComponentChangeKind.WeightChanged => "#FFFBF0",
        _ => "",
    };

    /// <summary>差异标签文字。</summary>
    public string ChangeLabel => ChangeKind switch
    {
        ComponentChangeKind.Added => "新增",
        ComponentChangeKind.Removed => "移除",
        ComponentChangeKind.WeightChanged => "变",
        _ => "",
    };

    /// <summary>权重条的填充色：自身市场用品牌色，其余用灰；新增用绿、移除用灰。</summary>
    public string BarColor => ChangeKind switch
    {
        ComponentChangeKind.Added => "#1A7F4B",
        ComponentChangeKind.Removed => "#C9CED6",
        _ => IsSelf ? "#E34D59" : "#C9CED6",
    };

    /// <summary>成分价。0 或 −1 表示该市场本轮不报价（商品指数里的传统市场常见），显示 — 免得像真实价格。</summary>
    public string PriceText => Price <= 0
        ? "—"
        : Price >= 1 ? Price.ToString("N4") : Price.ToString("0.########");
    public string WeightText => (Weight * 100).ToString("0.00") + "%";

    /// <summary>权重的百分数形式（0~100 的 double），供权重条的 MultiBinding 用。</summary>
    public double WeightPct => (double)(Weight * 100m);
}

/// <summary>成分相对上次快照的变化类型。</summary>
public enum ComponentChangeKind { None, Added, Removed, WeightChanged }

/// <summary>权重变化明细。</summary>
public class ComponentWeightChange
{
    public string Exchange { get; set; } = "";
    public string Pair { get; set; } = "";
    public decimal OldWeight { get; set; }
    public decimal NewWeight { get; set; }
    public string Text => $"{Exchange}  {OldWeight * 100:0.##}% → {NewWeight * 100:0.##}%";
}

/// <summary>
/// 一家交易所的成分差异。**只比交易所层面**（成分市场增删 + 权重）——
/// 指数价/合约价/点差是秒级刷新的，比它们没有意义。
/// </summary>
public class IndexSnapshotDiff
{
    public string Exchange { get; set; } = "";
    public System.DateTime? BaselineAt { get; set; }

    public List<IndexComponent> Added { get; set; } = new();
    public List<IndexComponent> Removed { get; set; } = new();
    public List<ComponentWeightChange> WeightChanges { get; set; } = new();

    public bool HasChange => Added.Count > 0 || Removed.Count > 0 || WeightChanges.Count > 0;
    public int ChangeCount => Added.Count + Removed.Count + WeightChanges.Count;

    /// <summary>一句话概要，如「新增 1 · 权重变动 2」。</summary>
    public string Summary
    {
        get
        {
            if (!HasChange) return "";
            var parts = new List<string>();
            if (Added.Count > 0) parts.Add("新增 " + Added.Count);
            if (Removed.Count > 0) parts.Add("移除 " + Removed.Count);
            if (WeightChanges.Count > 0) parts.Add("权重变动 " + WeightChanges.Count);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>逐条明细（给飞书消息和 ToolTip 用）。</summary>
    public string DetailText
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            foreach (var c in Removed) sb.AppendLine($"移除 {c.Exchange}（原权重 {c.Weight * 100:0.##}%）");
            foreach (var c in Added) sb.AppendLine($"新增 {c.Exchange}（权重 {c.Weight * 100:0.##}%）");
            foreach (var w in WeightChanges) sb.AppendLine($"权重 {w.Text}");
            return sb.ToString().TrimEnd();
        }
    }
}

/// <summary>某家交易所对某个币的「指数成分」快照。</summary>
public class IndexSnapshot
{
    /// <summary>本程序内的交易所名：币安 / BIT / OK / KU。</summary>
    public string Exchange { get; set; } = "";
    /// <summary>该所的指数符号（ONEUSDT / ONE-USDT / ONEUSD / .KONEUSDT）。</summary>
    public string IndexSymbol { get; set; } = "";
    /// <summary>交易所公布的指数价。</summary>
    public decimal IndexPrice { get; set; }
    /// <summary>该所的合约价（标记价）。</summary>
    public decimal ContractPrice { get; set; }
    public List<IndexComponent> Components { get; set; } = new();
    /// <summary>取不到时的原因（例如该币在这家没有永续）。</summary>
    public string Error { get; set; } = "";

    /// <summary>合约价/指数价是否复用了主程序已采到的值（true = 这一轮没发价格请求）。</summary>
    public bool PriceReused { get; set; }

    /// <summary>四家里点差最大的那家（套利空间最大），界面上给个「最佳」角标。</summary>
    public bool IsBestSpread { get; set; }

    // ---- 卡片上的小标记（都由 ViewModel 填好，界面直接绑，不在这里算）----

    /// <summary>这一家还在查（秒开时的占位），界面显示「查询中…」。</summary>
    public bool IsPending { get; set; }

    /// <summary>秒开时显示「上次 15:40」；网络回来的那一家整条被替换，标记自然消失。</summary>
    public string StaleText { get; set; } = "";

    /// <summary>「这次变化是什么时候被发现的」——回看模式下每家各有各的时间。空串 = 不显示。</summary>
    public string ChangeAtText { get; set; } = "";

    /// <summary>空状态文案：还没回来就说「查询中…」，回来了才说失败原因。</summary>
    public string EmptyText => IsPending ? "查询中…" : Error;

    public bool HasData => Components.Count > 0;

    /// <summary>界面上的「平台数」。</summary>
    public int PlatformCount => Components.Count;

    /// <summary>
    /// 点差 =（指数价 − 合约价）÷ 合约价。
    /// 分母是**合约价**，不是指数价 —— 按老板现有工具反推验证过
    /// （OKX: 指数 0.0023132 / 合约 0.002233 → 3.59%，与他的界面一致）。
    /// </summary>
    public decimal Spread => ContractPrice > 0 ? (IndexPrice - ContractPrice) / ContractPrice : 0;

    public string SpreadText => ContractPrice > 0 ? (Spread * 100).ToString("0.00") + "%" : "—";

    /// <summary>该交易所自身上市价在它自己指数里的权重（界面上的「XX权重」）。</summary>
    public decimal SelfWeight { get; set; }
    public string SelfWeightText => HasData ? (SelfWeight * 100).ToString("0.00") : "—";

    /// <summary>
    /// 按权重把成分价加权回去，用于和交易所公布的指数价对照。
    /// **只统计「有报价」的成分（Price &gt; 0），并按有效权重归一化** ——
    /// 商品指数里的传统市场（ICE / NYMEX 等）会给 0 或 −1，直接加权会把指数价拉低、
    /// 甚至算成负数（老板 2026-09-30 要求修）。权重和也按有效成分算，避免分母偏大。
    /// </summary>
    public decimal WeightedPrice
    {
        get
        {
            var valid = Components.Where(c => c.Price > 0m).ToList();
            var wsum = valid.Sum(c => c.Weight);
            return wsum <= 0m ? 0m : valid.Sum(c => c.Price * c.Weight) / wsum;
        }
    }

    /// <summary>指数内部成分价差（最高价 vs 最低价）—— 同样只取有报价的成分。</summary>
    public decimal MaxPrice => Components.Where(c => c.Price > 0m).Select(c => c.Price).DefaultIfEmpty(0m).Max();
    public decimal MinPrice => Components.Where(c => c.Price > 0m).Select(c => c.Price).DefaultIfEmpty(0m).Min();
    public string RangeText => HasData && MinPrice > 0 ? ((MaxPrice - MinPrice) / MinPrice * 100).ToString("0.00") + "%" : "—";

    /// <summary>策略提示：点差为正（合约比指数便宜）→ 做多该所合约 + 做空指数。</summary>
    public string Hint => !HasData ? "" : (Spread > 0 ? $"{Exchange}多 · 指数做空" : $"{Exchange}空 · 指数做多");

    public string IndexPriceText => IndexPrice >= 1 ? IndexPrice.ToString("N4") : IndexPrice.ToString("0.########");
    public string ContractPriceText => ContractPrice >= 1 ? ContractPrice.ToString("N4") : ContractPrice.ToString("0.########");

    /// <summary>
    /// 点差文字色：正=红、负=绿、无数据=灰（中方习惯）。
    /// 用 C# 算好再给界面 —— WPF 的 DataTrigger 只支持等值比较，判断不了正负区间。
    /// </summary>
    public string SpreadColor => !HasData || ContractPrice <= 0 ? "#A8AEB8"
        : Spread > 0 ? "#E34D59"
        : Spread < 0 ? "#1A7F4B"
        : "#1F2329";

    /// <summary>点差块的底色，与 <see cref="SpreadColor"/> 配套。</summary>
    public string SpreadBg => !HasData || ContractPrice <= 0 ? "#F7F8FA"
        : Spread > 0 ? "#FDECEE"
        : Spread < 0 ? "#F2FBF6"
        : "#F7F8FA";
}
