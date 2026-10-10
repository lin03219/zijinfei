using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 四家交易所的「指数成分」查询 —— 全部走官方公开接口，无需 API Key。
///
/// 端点（2026-09-27 实测，符号规则各家不同）：
///   币安   GET fapi.binance.com/fapi/v1/constituents?symbol=ONEUSDT
///   OKX    GET www.okx.com/api/v5/market/index-components?index=ONE-USDT
///   Bybit  GET api.bybit.com/v5/market/index-price-components?indexName=ARKUSDT
///          （indexName = **合约符号本身**。不能拼 {symbol}USD —— BTC/ETH 碰巧两种都有效，
///            但 ARK 只有 ARKUSDT 有效、ARKUSD 直接 indexName is invalid；带前缀的币更明显：
///            币的合约可能叫 1000PEPEUSDT。所以要先从 /v5/market/instruments-info?category=linear
///            建「baseCoin → 合约符号」映射（缓存 6 小时），不能靠字符串拼）
///   KuCoin GET api-futures.kucoin.com/api/v1/index/query?symbol=.KONEUSDT
///          （KuCoin 的指数符号是 `.K` + 合约的 baseCurrency + quoteCurrency；BTC 的 baseCurrency
///            是 XBT 不是 BTC，所以**必须**先从 /api/v1/contracts/active 取 indexSymbol，不能拼字符串）
///
/// 点差口径 =（指数价 − 合约价）÷ 合约价。分母是**合约价**，按老板现有工具反推验证过。
/// 限速实测：币安 fapi 池 2400 权重/分钟，本接口约 2 权重/次；KuCoin 2000/窗口。按需查询毫无压力。
///
/// **价格复用**：合约价/指数价优先从 <see cref="SharedPriceBook"/> 读（主程序对坑位币本来就在采），
/// 命中就省掉一次请求；币不在坑位时自动兜底自己查。**成分列表 + 权重永远是自己查**
/// —— 主程序只关心费率/价格，从来没采过成分。
/// </summary>
public class IndexConstituentsService
{
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 10,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    { Timeout = TimeSpan.FromSeconds(12) };

    static IndexConstituentsService()
    {
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    /// <summary>KuCoin 合约符号 → 指数符号，缓存 6 小时（一次请求返回全部 689 个合约）。</summary>
    private static Dictionary<string, string>? _kucoinIndexMap;
    private static DateTime _kucoinMapAt = DateTime.MinValue;

    /// <summary>Bybit「基础币 → 线性合约符号」映射，缓存 6 小时（一次请求返回全部线性合约）。</summary>
    private static Dictionary<string, string>? _bybitContractMap;
    private static DateTime _bybitMapAt = DateTime.MinValue;

    private static readonly object _mapLock = new();

    /// <summary>价格复用的新鲜度上限：主程序 3 秒一轮 / WS 秒级推送，30 秒足够宽松。</summary>
    private static readonly TimeSpan PriceMaxAge = TimeSpan.FromSeconds(30);

    /// <summary>四家一起拉。返回顺序固定：币安 → Bybit → OKX → KuCoin。</summary>
    public async Task<List<IndexSnapshot>> FetchAllAsync(string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        var tasks = new[] { FetchBinanceAsync(sym), FetchBybitAsync(sym), FetchOkxAsync(sym), FetchKucoinAsync(sym) };
        var r = await Task.WhenAll(tasks);
        var list = new List<IndexSnapshot> { r[0], r[1], r[2], r[3] };

        // 成分按权重降序 —— 一眼看出这个指数由谁主导（差异计算按「交易所|交易对」匹配，不受顺序影响）
        foreach (var s in list)
            s.Components.Sort((a, b) => b.Weight.CompareTo(a.Weight));

        return list;
    }

    /// <summary>
    /// **流式版本：谁先回来先返回谁**，不再等最慢的一家。
    ///
    /// 为什么必须这样（2026-10-01 老板反馈「打开窗口要等 7~8 秒」）：
    /// 四家的响应时间差了一个数量级 —— 同网络实测币安 / Bybit 稳定 0.3 秒，
    /// 而 KuCoin 的合约映射表要 7.9 秒、成分接口在 0.7~15 秒之间随机跳（还见过 30 秒超时）。
    /// 原来的 <see cref="FetchAllAsync"/> 用 WhenAll 等齐了才交给界面，
    /// 于是 0.3 秒就能拿到的币安也得陪跑 7~15 秒。
    /// 现在改成一家一交，界面收到一家就画一家。
    /// </summary>
    public async IAsyncEnumerable<IndexSnapshot> FetchStreamAsync(
        string symbol, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        var pending = new List<Task<IndexSnapshot>>
        {
            FetchBinanceAsync(sym), FetchBybitAsync(sym), FetchOkxAsync(sym), FetchKucoinAsync(sym)
        };

        while (pending.Count > 0)
        {
            if (ct.IsCancellationRequested) yield break;

            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);

            IndexSnapshot snap;
            try { snap = await done.ConfigureAwait(false); }
            catch { continue; }   // 单家异常不能把整轮拖崩

            // 成分按权重降序 —— 一眼看出这个指数由谁主导（差异匹配按「交易所|交易对」，不受顺序影响）
            snap.Components.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            yield return snap;
        }
    }

    /// <summary>
    /// 预热两张符号映射表（Bybit 全量线性合约 470 KB、KuCoin 全量合约 1.4 MB）。
    /// 实测拉一次要 0.5~8 秒 —— **打开窗口时才拉就是白等这一下**。
    /// 程序启动后后台跑一遍，之后 6 小时内都命中静态缓存，打开路径里就只剩成分请求了。
    /// </summary>
    public static void Prewarm()
    {
        _ = Task.Run(async () =>
        {
            try { await GetBybitContractMapAsync().ConfigureAwait(false); } catch { }
            try { await GetKucoinIndexMapAsync().ConfigureAwait(false); } catch { }
        });
    }

    // ==================== 币安 ====================
    private async Task<IndexSnapshot> FetchBinanceAsync(string symbol)
    {
        var snap = new IndexSnapshot { Exchange = "币安", IndexSymbol = symbol + "USDT" };
        try
        {
            var json = await _http.GetStringAsync($"https://fapi.binance.com/fapi/v1/constituents?symbol={snap.IndexSymbol}");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("constituents", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    snap.Components.Add(new IndexComponent
                    {
                        Exchange = Str(el, "exchange"),
                        Pair = Str(el, "symbol"),
                        Price = Dec(el, "price"),
                        Weight = Dec(el, "weight"),
                    });
                }
                // 币安这个接口不直接给指数价，先用成分加权算一份兜底
                snap.IndexPrice = snap.WeightedPrice;
            }

            // 合约价 + 指数价：优先复用主程序采到的（币安官方指数价，比加权自算更准）
            if (!TryReusePrice(snap, symbol))
            {
                var mk = await _http.GetStringAsync($"https://fapi.binance.com/fapi/v1/premiumIndex?symbol={snap.IndexSymbol}");
                using var mdoc = JsonDocument.Parse(mk);
                snap.ContractPrice = Dec(mdoc.RootElement, "markPrice");
            }

            ComputeSelf(snap, "binance");
        }
        catch (Exception ex) { snap.Error = Friendly(snap.Exchange, ex); }
        return snap;
    }

    // ==================== OKX ====================
    private async Task<IndexSnapshot> FetchOkxAsync(string symbol)
    {
        var snap = new IndexSnapshot { Exchange = "OKX", IndexSymbol = symbol + "-USDT" };
        try
        {
            // OKX 的指数名有两套：主流是 {symbol}-USDT，个别只有 -USD，两个都试
            var found = false;
            var lastMsg = "";
            JsonElement data = default;
            foreach (var name in new[] { symbol + "-USDT", symbol + "-USD" })
            {
                var js = await _http.GetStringAsync($"https://www.okx.com/api/v5/market/index-components?index={name}");
                using var d0 = JsonDocument.Parse(js);
                if (!d0.RootElement.TryGetProperty("data", out var dd) || dd.ValueKind != JsonValueKind.Object)
                {
                    lastMsg = Str(d0.RootElement, "msg");
                    continue;
                }
                data = dd.Clone();          // ⚠ 必须 Clone：using 释放后原 JsonElement 不能再用
                snap.IndexSymbol = name;
                found = true;
                break;
            }

            if (!found)
            {
                snap.IndexSymbol = symbol + "-USDT";
                snap.Error = lastMsg.Length > 0
                    ? $"OKX 上没有该币的指数（{lastMsg}）"
                    : "OKX 上没有该币的指数";
                return snap;
            }

            if (data.TryGetProperty("components", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    snap.Components.Add(new IndexComponent
                    {
                        Exchange = Str(el, "exch"),
                        Pair = Str(el, "symbol"),
                        Price = Dec(el, "symPx"),
                        Weight = Dec(el, "wgt"),
                    });
                }
            }
            snap.IndexPrice = Dec(data, "last");

            if (!TryReusePrice(snap, symbol))
            {
                var mk = await _http.GetStringAsync($"https://www.okx.com/api/v5/public/mark-price?instType=SWAP&instId={symbol}-USDT-SWAP");
                using var mdoc = JsonDocument.Parse(mk);
                if (mdoc.RootElement.TryGetProperty("data", out var md) && md.ValueKind == JsonValueKind.Array && md.GetArrayLength() > 0)
                    snap.ContractPrice = Dec(md[0], "markPx");
            }

            ComputeSelf(snap, "OKX");
        }
        catch (Exception ex) { snap.Error = Friendly(snap.Exchange, ex); }
        return snap;
    }

    // ==================== Bybit ====================
    private async Task<IndexSnapshot> FetchBybitAsync(string symbol)
    {
        var snap = new IndexSnapshot { Exchange = "Bybit", IndexSymbol = symbol + "USDT" };
        try
        {
            // indexName 必须用**合约符号本身**（ARKUSDT），不能拼 {symbol}USD。
            // 先从合约列表取真实符号，这样 ARKUSDT / 1000PEPEUSDT 这类都能对上。
            var contract = await GetBybitContractSymbolAsync(symbol);
            var candidates = new List<string>();
            if (contract.Length > 0) candidates.Add(contract);
            if (!candidates.Contains(symbol + "USDT")) candidates.Add(symbol + "USDT");
            if (!candidates.Contains(symbol + "USD")) candidates.Add(symbol + "USD");   // 少数指数是纯 USD 计价

            var found = false;
            var lastMsg = "";
            foreach (var name in candidates)
            {
                var json = await _http.GetStringAsync($"https://api.bybit.com/v5/market/index-price-components?indexName={name}");
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var code = root.TryGetProperty("retCode", out var rc) && rc.ValueKind == JsonValueKind.Number ? rc.GetInt32() : -1;
                if (code != 0) { lastMsg = Str(root, "retMsg"); continue; }
                if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                { lastMsg = "result 为空"; continue; }

                snap.IndexSymbol = name;
                if (result.TryGetProperty("components", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        snap.Components.Add(new IndexComponent
                        {
                            Exchange = Str(el, "exchange"),
                            Pair = Str(el, "spotPair"),
                            Price = Dec(el, "price"),
                            Weight = Dec(el, "weight"),
                        });
                    }
                }
                snap.IndexPrice = Dec(result, "lastPrice");
                found = true;
                break;
            }

            if (!found)
            {
                // 合约列表里没有这个币 → 才是真的「没有永续」；有合约却查不到 → 报接口原因
                snap.Error = contract.Length == 0
                    ? "该币在 Bybit 没有永续合约（无指数）"
                    : "Bybit 指数查询失败：" + lastMsg;
                return snap;
            }

            if (!TryReusePrice(snap, symbol))
            {
                var cs = snap.IndexSymbol.Length > 0 ? snap.IndexSymbol : symbol + "USDT";
                var tk = await _http.GetStringAsync($"https://api.bybit.com/v5/market/tickers?category=linear&symbol={cs}");
                using var tdoc = JsonDocument.Parse(tk);
                if (tdoc.RootElement.TryGetProperty("result", out var tr) &&
                    tr.TryGetProperty("list", out var tl) && tl.ValueKind == JsonValueKind.Array && tl.GetArrayLength() > 0)
                    snap.ContractPrice = Dec(tl[0], "markPrice");
            }

            ComputeSelf(snap, "Bybit");
        }
        catch (Exception ex) { snap.Error = Friendly(snap.Exchange, ex); }
        return snap;
    }

    /// <summary>从 Bybit 线性合约列表里找出这个币的真实合约符号（找不到返回空串）。</summary>
    private static async Task<string> GetBybitContractSymbolAsync(string symbol)
    {
        var map = await GetBybitContractMapAsync();
        return map.TryGetValue(symbol, out var s) ? s : "";
    }

    /// <summary>拉 Bybit 全部线性合约，建「baseCoin → 合约符号」映射（缓存 6 小时）。</summary>
    private static async Task<Dictionary<string, string>> GetBybitContractMapAsync()
    {
        lock (_mapLock)
        {
            if (_bybitContractMap != null && (DateTime.UtcNow - _bybitMapAt).TotalHours < 6)
                return _bybitContractMap;
        }

        var items = new List<(string Base, string Sym)>();
        try
        {
            var json = await _http.GetStringAsync("https://api.bybit.com/v5/market/instruments-info?category=linear&limit=1000");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("result", out var r) &&
                r.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var baseCoin = Str(el, "baseCoin");
                    var sym = Str(el, "symbol");
                    var quote = Str(el, "quoteCoin");
                    if (baseCoin.Length == 0 || sym.Length == 0) continue;
                    if (!string.Equals(quote, "USDT", StringComparison.OrdinalIgnoreCase)) continue;
                    items.Add((baseCoin, sym));
                }
            }
        }
        catch { }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (b, s) in items)                       // 第一轮：精确名优先
            if (!map.ContainsKey(b)) map[b] = s;
        foreach (var (b, s) in items)                       // 第二轮：剥离前导数字的别名（1000PEPE → PEPE），只做兜底
        {
            var t = System.Text.RegularExpressions.Regex.Replace(b, @"^\d+", "");
            if (t.Length > 0 && !string.Equals(t, b, StringComparison.OrdinalIgnoreCase) && !map.ContainsKey(t))
                map[t] = s;
        }

        lock (_mapLock) { _bybitContractMap = map; _bybitMapAt = DateTime.UtcNow; }
        return map;
    }

    // ==================== KuCoin ====================
    private async Task<IndexSnapshot> FetchKucoinAsync(string symbol)
    {
        var snap = new IndexSnapshot { Exchange = "KuCoin" };
        try
        {
            var contractSym = symbol + "USDTM";
            var map = await GetKucoinIndexMapAsync();
            if (!map.TryGetValue(contractSym, out var indexSym) || string.IsNullOrEmpty(indexSym))
            {
                snap.Error = "该币在 KuCoin 没有永续合约（无指数）";
                return snap;
            }
            snap.IndexSymbol = indexSym;

            var json = await _http.GetStringAsync($"https://api-futures.kucoin.com/api/v1/index/query?symbol={indexSym}");
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("dataList", out var list) ||
                list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            {
                snap.Error = "KuCoin 未返回该指数的成分";
                return snap;
            }
            var latest = list[0];   // 返回的是每分钟序列，第一条最新
            snap.IndexPrice = Dec(latest, "value");
            if (latest.TryGetProperty("decomposionList", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    snap.Components.Add(new IndexComponent
                    {
                        Exchange = Str(el, "exchange"),
                        Pair = contractSym,      // KuCoin 不给交易对，用它的合约符号
                        Price = Dec(el, "price"),
                        Weight = Dec(el, "weight"),
                    });
                }
            }

            if (!TryReusePrice(snap, symbol))
            {
                var mk = await _http.GetStringAsync($"https://api-futures.kucoin.com/api/v1/mark-price/{contractSym}/current");
                using var mdoc = JsonDocument.Parse(mk);
                if (mdoc.RootElement.TryGetProperty("data", out var md) && md.ValueKind == JsonValueKind.Object)
                    snap.ContractPrice = Dec(md, "value");
            }

            ComputeSelf(snap, "kucoin");
        }
        catch (Exception ex) { snap.Error = Friendly(snap.Exchange, ex); }
        return snap;
    }

    /// <summary>拉 KuCoin 全量合约，建「合约符号 → 指数符号」映射（缓存 6 小时）。</summary>
    private static async Task<Dictionary<string, string>> GetKucoinIndexMapAsync()
    {
        lock (_mapLock)
        {
            if (_kucoinIndexMap != null && (DateTime.UtcNow - _kucoinMapAt).TotalHours < 6)
                return _kucoinIndexMap;
        }
        var json = await _http.GetStringAsync("https://api-futures.kucoin.com/api/v1/contracts/active");
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var sym = Str(el, "symbol");
                    var idx = Str(el, "indexSymbol");
                    if (sym.Length > 0 && idx.Length > 0) map[sym] = idx;
                }
            }
        }
        lock (_mapLock) { _kucoinIndexMap = map; _kucoinMapAt = DateTime.UtcNow; }
        return map;
    }

    // ==================== 公共小工具 ====================

    /// <summary>
    /// 复用主程序已经采到的标记价/指数价（币在坑位里时才命中）。
    /// 命中即省掉一次价格请求；未命中（币不在坑位 / 数据过期）返回 false，调用方自己查兜底。
    /// </summary>
    private static bool TryReusePrice(IndexSnapshot snap, string symbol)
    {
        if (!SharedPriceBook.TryGet(snap.Exchange, symbol, PriceMaxAge, out var mark, out var index)) return false;
        snap.ContractPrice = mark;
        if (index > 0m) snap.IndexPrice = index;   // 指数价缺失时保留接口自己给的值
        snap.PriceReused = true;
        return true;
    }

    /// <summary>把「该交易所自己的现货市场」在指数里的权重找出来，标在成分行上。</summary>
    private static void ComputeSelf(IndexSnapshot snap, params string[] keys)
    {
        var self = snap.Components.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.Exchange) &&
            keys.Any(k => string.Equals(c.Exchange, k, StringComparison.OrdinalIgnoreCase)));
        if (self == null) { snap.SelfWeight = 0; return; }
        self.IsSelf = true;
        snap.SelfWeight = self.Weight;
    }

    /// <summary>
    /// 把异常翻译成人话。交易所限流时返回的是 418/429（币安原文 "I'm a teapot" / "Too many requests"），
    /// 直接透出去看不出所以然，统一提示成「限流中」。
    /// </summary>
    private static string Friendly(string exchange, Exception ex)
    {
        var m = ex.Message ?? "";
        if (m.Contains("418") || m.Contains("429") ||
            m.Contains("Too Many", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Way too many", StringComparison.OrdinalIgnoreCase))
            return exchange + " 限流中（请求过于频繁），稍后自动重试";
        return "接口异常：" + m;
    }

    private static string Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static decimal Dec(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return 0;
        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
        return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
