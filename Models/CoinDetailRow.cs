using CommunityToolkit.Mvvm.ComponentModel;

namespace FundingRateMonitor.Models;

public partial class CoinDetailRow : ObservableObject
{
    [ObservableProperty] private string _exchange = "";
    [ObservableProperty] private string _spotVolume = "—";
    [ObservableProperty] private string _contractVolume = "—";
    [ObservableProperty] private string _openInterest = "—";
    [ObservableProperty] private string _oiLongShort = "--";
    [ObservableProperty] private string _crossMargin = "";
    [ObservableProperty] private string _isolatedMargin = "";
    [ObservableProperty] private string _currentRate = "—";
    [ObservableProperty] private string _settlementInterval = "—";
    [ObservableProperty] private string _withdrawOn = "";
    [ObservableProperty] private string _withdrawOff = "";
    [ObservableProperty] private string _depositOn = "";
    [ObservableProperty] private string _depositOff = "";
    [ObservableProperty] private string _spotPrice = "—";
    [ObservableProperty] private string _markPrice = "—";

    // ==================== 充提：四列合并为「提币 / 充值」两列 ====================
    // 每格一行显示：蓝段 = 可用链（原「开提 / 充开」），红段 = 禁用链（原「关提 / 充关」），
    // 两段之间用 "·" 分隔（段内本来就是逗号，段间再用逗号会分不清）。
    // 格子里放不下由 XAML 截断，悬停的 ToolTip 给出完整清单。
    // 注意：未配 Key 的交易所，服务层会把 On/Off 都填成"需API"，必须合并成一份，
    // 否则格子里会变成"需API · 需API"。

    private const string ApiNeeded = "需API";

    /// <summary>蓝段（可用链）。两边都是"需API"时只留这一份，靠 ChainOnColor 自动转成灰字。</summary>
    private static string MainCell(string on, string off)
    {
        if (on == ApiNeeded || off == ApiNeeded) return ApiNeeded;
        return (on ?? "").Trim();
    }

    /// <summary>红段（禁用链）。仅两段都有内容时才带 "·" 前缀，避免开头出现孤零零的分隔符。</summary>
    private static string SubCell(string on, string off)
    {
        if (on == ApiNeeded || off == ApiNeeded) return "";
        var s = (off ?? "").Trim();
        if (s.Length == 0) return "";
        return ((on ?? "").Trim().Length == 0 ? "" : "· ") + s;
    }

    private static string TipMain(string on, string label)
    {
        var s = (on ?? "").Trim();
        if (s.Length == 0) return "";
        return s == ApiNeeded ? "需配置该交易所的 API Key 才能读取充提状态" : label + "：" + s;
    }

    private static string TipSub(string off, string label)
    {
        var s = (off ?? "").Trim();
        return (s.Length == 0 || s == ApiNeeded) ? "" : label + "：" + s;
    }

    public string WithdrawOnCell => MainCell(WithdrawOn, WithdrawOff);
    public string WithdrawOffCell => SubCell(WithdrawOn, WithdrawOff);
    public string WithdrawTipOn => TipMain(WithdrawOn, "可提");
    public string WithdrawTipOff => TipSub(WithdrawOff, "禁提");

    public string DepositOnCell => MainCell(DepositOn, DepositOff);
    public string DepositOffCell => SubCell(DepositOn, DepositOff);
    public string DepositTipOn => TipMain(DepositOn, "可充");
    public string DepositTipOff => TipSub(DepositOff, "禁充");
}
