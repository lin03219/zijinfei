using System.Text.Json;

namespace FundingRateMonitor.Models;

/// <summary>
/// 主力分析的原始数据容器（币安公开 REST，无需 API Key）。
/// 只装裁决版 5 块要用的 8 个端点，权重约 9（现货 6 + 合约 3）。
/// </summary>
public class MainForceRawData
{
    public JsonElement? SpotDaily      { get; set; }   // 现货日线 1d/1000（箱体 / POC / VWAP）
    public JsonElement? SpotTicker     { get; set; }   // 现货 24h 行情（现价 / 涨跌 / H / L）
    public JsonElement? Premium        { get; set; }   // premiumIndex（标记价 / 指数价 → 基差）
    public JsonElement? OpenInterest   { get; set; }   // 当前未平仓量
    public JsonElement? OiHist         { get; set; }   // 近 30 天 OI 序列（4h/180）
    public JsonElement? PositionRatio  { get; set; }   // 大户多空持仓比（4h/180）
    public JsonElement? FundingRate    { get; set; }   // 最近一期资金费率
    public JsonElement? FundingInfo    { get; set; }   // 结算周期表（算年化用）
}

/// <summary>主力分析裁决版结果</summary>
public class MainForceResult
{
    public string Symbol   { get; set; } = "";
    public double Price    { get; set; }
    public double Change24h{ get; set; }
    public double High24h  { get; set; }
    public double Low24h   { get; set; }
    public string DataNote { get; set; } = "";

    public MainForceCost       Cost        { get; set; } = new();   // ① 庄家成本
    public MainForceStage      Stage       { get; set; } = new();   // ② 当前阶段
    public List<MainForceLevel> DumpLevels { get; set; } = new();   // ③ 砸盘分档
    public string              HedgeComment{ get; set; } = "";      // ④ 对冲视角解读
    public MainForceGate       Gates       { get; set; } = new();   // ⑤ 对冲命门四格

    public bool   HasData { get; set; }
    public string Error   { get; set; } = "";
}

/// <summary>① 庄家成本（区间 + 埋伏期 + 现价倍数）</summary>
public class MainForceCost
{
    public double Low  { get; set; }
    public double High { get; set; }
    public double Base { get; set; }               // 单一估计（箱体 VWAP，退化时用 POC）
    public double POC90 { get; set; }
    public bool   HasBox { get; set; }
    public double BoxTop { get; set; }
    public double AmbushGain { get; set; }         // 箱体结束后最高涨幅
    public string AmbushPeriod { get; set; } = ""; // 2026-06-29 ~ 08-29（62 天）
    public double Multiple { get; set; }           // 现价 / 成本
    public string Source { get; set; } = "";
    public string Confidence { get; set; } = "";
    public string Display { get; set; } = "—";     // $0.0391 ~ $0.0477
}

/// <summary>② 五阶段判定（威科夫）</summary>
public class MainForceStage
{
    public string Primary   { get; set; } = "";
    public string Secondary { get; set; } = "";
    public string Evidence  { get; set; } = "";
    public List<MainForceStageItem> All { get; set; } = new();

    /// <summary>次高阶段的一句话（没有就不显示）</summary>
    public string SecondaryText => string.IsNullOrEmpty(Secondary) ? "" : $" · 次高 {Secondary}";
}

public class MainForceStageItem
{
    public string Name { get; set; } = "";
    public int    Score { get; set; }
    public bool   IsPrimary { get; set; }
    public bool   IsSecondary { get; set; }

    public string Bg     => IsPrimary ? "#FDF0D5" : IsSecondary ? "#FFF8E8" : "#F2F3F5";
    public string Fg     => IsPrimary ? "#8A5A00" : IsSecondary ? "#B08A3A" : "#9AA3B2";
    public string BorderColor => IsPrimary ? "#EF9F27" : IsSecondary ? "#F0DCB0" : "#E3E5E9";
    public string Weight => IsPrimary ? "Bold" : "Normal";
}

/// <summary>③ 砸盘分档里的一档</summary>
public class MainForceLevel
{
    public string Name { get; set; } = "";
    public double Price { get; set; }
    public string PriceText { get; set; } = "";
    public double DiffPct { get; set; }
    public string DiffText { get; set; } = "";
    public string DiffColor { get; set; } = "#C0392B";
}

/// <summary>⑤ 对冲命门四格</summary>
public class MainForceGate
{
    public List<MainForceGateCell> Cells { get; set; } = new();
}

public class MainForceGateCell
{
    public string Title { get; set; } = "";
    public string Value { get; set; } = "";
    public string Note  { get; set; } = "";
    public bool   Warn  { get; set; }

    public string Bg          => Warn ? "#FDF3F3" : "#FFFFFF";
    public string BorderColor => Warn ? "#E8B4B4" : "#E3E5E9";
    public string ValueColor  => Warn ? "#C0392B" : "#1F2329";
}
