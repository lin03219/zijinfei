using System;
using System.Collections.Concurrent;

namespace FundingRateMonitor.Services;

/// <summary>
/// 进程内共享价格簿 —— 主程序采集到的「标记价 + 指数价」在这里留一份，供其它窗口复用。
///
/// 为什么需要它：主程序的四家价格来源各不相同（币安/Bybit 走 WebSocket，OKX/KuCoin 走
/// SharedExchangePoller REST），但**全都经过 <c>ExchangeManager.UpdateSlotPrice</c>**。
/// 在那里写一笔，任何窗口都能读到，不用各自再发一遍请求。
///
/// 覆盖范围：只对**坑位里的币**有数据（主程序只订阅坑位币）。坑位外的币读不到时，
/// 调用方自己兜底去查。
///
/// 交易所名做归一化：主程序内部用 "币安" / "BIT" / "OK" / "KU"，
/// 指数成分窗口用 "币安" / "Bybit" / "OKX" / "KuCoin"，统一成后者。
/// </summary>
public static class SharedPriceBook
{
    private readonly record struct Entry(decimal Mark, decimal Index, DateTime At);

    private static readonly ConcurrentDictionary<string, Entry> _map = new();

    /// <summary>主程序每拿到一次价格就写一笔（由 ExchangeManager.UpdateSlotPrice 调用）。</summary>
    public static void Update(string exchange, string symbol, decimal mark, decimal index)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return;
        _map[Normalize(exchange) + "|" + symbol.Trim().ToUpperInvariant()] = new Entry(mark, index, DateTime.Now);
    }

    /// <summary>
    /// 取一份足够新的价格。
    /// </summary>
    /// <param name="maxAge">超过这个年龄就算过期，返回 false（调用方自己查）。</param>
    /// <returns>标记价有效时返回 true；<paramref name="index"/> 可能是 0（该家暂未给指数价）。</returns>
    public static bool TryGet(string exchange, string symbol, TimeSpan maxAge,
                             out decimal mark, out decimal index)
    {
        mark = 0m;
        index = 0m;
        if (string.IsNullOrWhiteSpace(symbol)) return false;
        if (!_map.TryGetValue(Normalize(exchange) + "|" + symbol.Trim().ToUpperInvariant(), out var e)) return false;
        if (e.Mark <= 0m) return false;
        if (DateTime.Now - e.At > maxAge) return false;
        mark = e.Mark;
        index = e.Index;
        return true;
    }

    /// <summary>主程序内部代号 → 界面标准名。</summary>
    private static string Normalize(string exchange) => exchange switch
    {
        "BIT" => "Bybit",
        "OK" => "OKX",
        "KU" => "KuCoin",
        _ => exchange ?? "",
    };
}
