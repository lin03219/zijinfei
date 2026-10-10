using System.Globalization;

namespace FundingRateMonitor.Models;

/// <summary>数字格式化：金额一律走这里，避免 K/M 混用</summary>
public static class NumberFmt
{
    /// <summary>币的数量 —— 单位规则：≥1 亿用「亿」，否则 ≥1 万用「万」（老板定的口径，2026-09-24）。
    /// 极小数（币价极高、持币极少）才保留小数。</summary>
    public static string Amount(double v)
    {
        var a = Math.Abs(v);
        if (a >= 100_000_000) return (v / 100_000_000).ToString("0.##", CultureInfo.InvariantCulture) + "亿";
        if (a >= 10_000) return (v / 10_000).ToString("0.##", CultureInfo.InvariantCulture) + "万";
        // 不到一万：只给整数（2000.1 → 2000）—— 小数在榜尾纯属噪音
        if (a >= 1) return Math.Round(v, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        if (a == 0) return "0";
        // 只有极小额（币价很高、持币数量很少）才保留小数，最多 4 位
        return v.ToString("0.####", CultureInfo.InvariantCulture);
    }

    /// <summary>美元金额（亿 / 万）</summary>
    public static string Usd(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return "—";
        var a = Math.Abs(v);
        if (a >= 100_000_000) return "$" + (v / 100_000_000).ToString("0.##", CultureInfo.InvariantCulture) + "亿";
        if (a >= 10_000) return "$" + (v / 10_000).ToString("0.##", CultureInfo.InvariantCulture) + "万";
        if (a >= 1) return "$" + v.ToString("0.##", CultureInfo.InvariantCulture);
        if (a == 0) return "—";
        return "$" + v.ToString("0.####", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// 持币地址归类（决定标签颜色，并汇总进分布图）。
///
/// 判定依据是 Blockscout 返回的地址标签关键词 + 是否合约 —— **不是权威标签库**，
/// 属于「尽力识别」：识别不出的合约落到 <see cref="Protocol"/>，非合约落到 <see cref="Address"/>。
///
/// 为什么把原来的「协议」一类拆开（2026-09-24）：
/// 实测 UNI/USDC/PEPE/USDT 前 50 名里，Blockscout 的标签**全是合约名**
/// （Timelock / GnosisSafeProxy / Aave v3 / Morpho / ERC1967Proxy …），一条交易所归属都没有
/// —— 交易所的币分散在几万个每用户充值地址里，单个余额小，天然挤不进余额榜前 50。
/// 所以这一列的价值不在「是哪家交易所」，而在「这是什么合约」：
/// 锁仓 = 未来抛压，金库/多签 = 项目方可控，借贷 = 已被借出做空。
/// </summary>
public enum HolderKind
{
    /// <summary>普通地址（非合约）</summary>
    Address = 0,
    /// <summary>销毁地址（零地址 / dead）</summary>
    Burn = 1,
    /// <summary>流动性池 / 做市池</summary>
    Pool = 2,
    /// <summary>锁仓 / 归属合约（Timelock、Vesting）—— 未来抛压来源</summary>
    Lock = 3,
    /// <summary>金库 / 多签（Vault、Safe）—— 项目方可控筹码</summary>
    Safe = 4,
    /// <summary>借贷协议（Aave、Morpho 等）—— 币已被借出去做空或加杠杆</summary>
    Lending = 5,
    /// <summary>其他合约（兜底）</summary>
    Protocol = 6,
}

/// <summary>前 N 大持币中的一行</summary>
public class HolderRow
{
    public int Rank { get; set; }
    public string Address { get; set; } = "";
    /// <summary>Blockscout 给出的地址名（如 Timelock / UniswapV3Pool），可能为空</summary>
    public string? Name { get; set; }
    public HolderKind Kind { get; set; }
    /// <summary>持币数量（已按 decimals 换算）</summary>
    public double Amount { get; set; }
    /// <summary>占该链上总量的百分比</summary>
    public double SharePct { get; set; }
    /// <summary>区块浏览器链接</summary>
    public string Url { get; set; } = "";

    public string ShortAddress => Address.Length > 14
        ? Address[..10] + "…" + Address[^6..]
        : Address;

    public string KindText => Kind switch
    {
        HolderKind.Burn => "销毁",
        HolderKind.Pool => "流动性池",
        HolderKind.Lock => "锁仓",
        HolderKind.Safe => "金库·多签",
        HolderKind.Lending => "借贷",
        HolderKind.Protocol => "合约",
        _ => "地址",
    };

    /// <summary>标签优先显示 Blockscout 的具名标签（Timelock 等），没有才退到类别名</summary>
    public string TagText => string.IsNullOrWhiteSpace(Name) ? KindText : Name!.Trim();

    public string KindFg => Kind switch
    {
        HolderKind.Burn => "#5F5E5A",
        HolderKind.Pool => "#185FA5",
        HolderKind.Lock => "#534AB7",
        HolderKind.Safe => "#854F0B",
        HolderKind.Lending => "#A32D2D",
        HolderKind.Protocol => "#0F6E56",
        _ => "#5F5E5A",
    };

    public string KindBg => Kind switch
    {
        HolderKind.Burn => "#F1EFE8",
        HolderKind.Pool => "#E6F1FB",
        HolderKind.Lock => "#EEEDFE",
        HolderKind.Safe => "#FAEEDA",
        HolderKind.Lending => "#FCEBEB",
        HolderKind.Protocol => "#E1F5EE",
        _ => "#F1EFE8",
    };

    /// <summary>占比迷你条的相对比例（相对榜首归一化，0~100）—— 放大差异，方便横向比较</summary>
    public double ShareBarPct { get; set; }

    /// <summary>迷你条像素宽（固定 46px 基准，由模型算好；
    /// 不在 XAML 里用 ElementName 取父宽，避免 DataTemplate 内命名作用域的坑）</summary>
    public double ShareBarWidth => ShareBarPct <= 0 ? 0 : Math.Max(1.0, Math.Round(46 * ShareBarPct / 100.0, 1));

    /// <summary>隔行浅底（斑马纹）</summary>
    public bool IsAlt => Rank % 2 == 0;

    public string AmountText => NumberFmt.Amount(Amount);

    public string ShareText => SharePct >= 10 ? SharePct.ToString("0.0", CultureInfo.InvariantCulture) + "%"
        : SharePct >= 1 ? SharePct.ToString("0.00", CultureInfo.InvariantCulture) + "%"
        : SharePct > 0 ? SharePct.ToString("0.000", CultureInfo.InvariantCulture) + "%"
        : "—";
}

/// <summary>分布图的一项（图例 + 堆叠条共用；带悬停解释）</summary>
public class LegendItem
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public string Text { get; set; } = "";
    public string Tip { get; set; } = "";
    /// <summary>堆叠条占比（用于百分比宽度）</summary>
    public double Pct { get; set; }
}

/// <summary>某条链上的持币分布汇总</summary>
public class HolderDistribution
{
    /// <summary>实际拿到的条数（Blockscout 单页上限 50）</summary>
    public int Scanned { get; set; }
    public double Top10Pct { get; set; }
    public double Top50Pct { get; set; }
    public double BurnPct { get; set; }
    public double PoolPct { get; set; }
    public double LockPct { get; set; }
    public double SafePct { get; set; }
    public double LendingPct { get; set; }
    public double ProtocolPct { get; set; }
    public double AddressPct { get; set; }
    public List<HolderRow> Rows { get; set; } = new();

    /// <summary>图例（只含占比 &gt; 0 的类别，由服务端组装）</summary>
    public List<LegendItem> Legend { get; set; } = new();

    /// <summary>界面只展示前 20 名</summary>
    public List<HolderRow> Top20 => Rows.Count > 20 ? Rows.GetRange(0, 20) : Rows;

    public string Top10Text => Fmt(Top10Pct);
    public string Top50Text => Fmt(Top50Pct);

    public string FooterText => Scanned > 20
        ? $"显示前 20 名 · 本页共 {Scanned} 条"
        : $"共 {Scanned} 条";

    public bool HasRows => Rows.Count > 0;

    private static string Fmt(double v) =>
        v <= 0 ? "—" : v.ToString("0.0", CultureInfo.InvariantCulture) + "%";
}

/// <summary>供应量（来自 CoinGecko，与链无关）</summary>
public class SupplyInfo
{
    public double MarketCap { get; set; }
    public double Fdv { get; set; }
    public double Circulating { get; set; }
    public double Total { get; set; }
    public double Max { get; set; }

    /// <summary>币种符号（如 KSM）。数据层保留备用，界面不显示 —— 数量类统一用「枚」
    /// （老板 2026-09-30：显示「枚」比显示币种更直接）。</summary>
    public string Symbol { get; set; } = "";

    public string MarketCapText => NumberFmt.Usd(MarketCap);
    public string FdvText => NumberFmt.Usd(Fdv);

    /// <summary>数量 + 单位「枚」，如「1890.88万枚」。</summary>
    private string Qty(double v) => NumberFmt.Amount(v) + "枚";

    public string CirculatingText => Circulating > 0 ? Qty(Circulating) : "—";
    public string TotalText => Total > 0 ? Qty(Total) : "—";
    public string MaxText => Max > 0 ? Qty(Max) : "—";
    public bool HasAny => MarketCap > 0 || Circulating > 0 || Total > 0;
}
