using System.Net.Http;
using System.Text.Json;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>CoinGecko API — 币种搜索 + 持币链接查询</summary>
public static class CoinGeckoService
{
    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "FundingRateMonitor/1.0" } }
    };

    // 免费档限额低，突发请求必被打回：所有请求串行 + 最小间隔 2 秒 + 失败退避重试。
    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static DateTime _lastCallUtc = DateTime.MinValue;
    private const int MinGapMs = 2000;

    /// <summary>统一出口：串行化 + 最小间隔 + 退避重试（429 / 网络抖动都靠它兜住）</summary>
    private static async Task<string> GetStringThrottledAsync(string url)
    {
        int[] backoffMs = { 0, 3000, 15000, 45000 };
        Exception? last = null;

        for (int attempt = 0; attempt < backoffMs.Length; attempt++)
        {
            await _gate.WaitAsync();
            try
            {
                var gap = MinGapMs - (int)(DateTime.UtcNow - _lastCallUtc).TotalMilliseconds;
                if (gap > 0) await Task.Delay(gap);
                _lastCallUtc = DateTime.UtcNow;
                return await _http.GetStringAsync(url);
            }
            catch (Exception ex)
            {
                last = ex;
            }
            finally
            {
                _gate.Release();
            }

            if (attempt < backoffMs.Length - 1) await Task.Delay(backoffMs[attempt + 1]);
        }
        throw last ?? new HttpRequestException("请求失败");
    }

    // 流通量缓存：币种详情市值用（240 分钟过期，避免频繁打免费接口）

    // CoinMarketCap 流通量缓存（币安口径市值用，240 分钟过期）

    private static readonly Dictionary<string, string> _chainMap = new()
    {
        {"ethereum",             "https://etherscan.io/token/{0}#balances"},
        {"binance-smart-chain",  "https://bscscan.com/token/{0}#balances"},
        {"polygon-pos",          "https://polygonscan.com/token/{0}#balances"},
        {"arbitrum-one",         "https://arbiscan.io/token/{0}#balances"},
        {"optimistic-ethereum",  "https://optimistic.etherscan.io/token/{0}#balances"},
        {"base",                 "https://basescan.org/token/{0}#balances"},
        {"avalanche",            "https://snowtrace.io/token/{0}#balances"},
        {"fantom",               "https://ftmscan.com/token/{0}#balances"},
        {"xdai",                 "https://gnosisscan.io/token/{0}#balances"},
        {"cronos",               "https://cronoscan.com/token/{0}#balances"},
        {"zksync",               "https://era.zksync.network/token/{0}#balances"},
        {"linea",                "https://lineascan.build/token/{0}#balances"},
        {"scroll",               "https://scrollscan.com/token/{0}#balances"},
        {"mantle",               "https://mantlescan.xyz/token/{0}#balances"},
        {"polygon-zkevm",        "https://zkevm.polygonscan.com/token/{0}#balances"},
        {"celo",                 "https://celoscan.io/token/{0}#balances"},
        {"solana",               "https://solscan.io/token/{0}#holders"},
        {"tron",                 "https://tronscan.org/#/token20/{0}"},
        {"near",                 "https://nearblocks.io/token/{0}"},
        {"sui",                  "https://suiscan.xyz/mainnet/coin/{0}"},
        {"aptos",                "https://aptoscan.com/coin/{0}"},
    };

    /// <summary>查询持有者链接</summary>
    /// <param name="forcedCoinId">手工指定的 CoinGecko coin id；用于同名币消歧（如 ONE 同时对应
    /// ONEchain 与 Harmony，交易所的 ONE 其实是 Harmony）。非空时跳过搜索，直接用该 id 取详情。</param>
    public static async Task<HolderQueryResult> QueryAsync(string symbol, string? forcedCoinId = null)
    {
        var result = new HolderQueryResult();

        // 步骤1: 搜索（有手工指定则跳过）
        try
        {
            string? coinId = string.IsNullOrWhiteSpace(forcedCoinId) ? null : forcedCoinId!.Trim();

            if (coinId == null)
            {
                var searchUrl = $"https://api.coingecko.com/api/v3/search?query={Uri.EscapeDataString(symbol)}";
                var searchJson = await GetStringThrottledAsync(searchUrl);
                using var searchDoc = JsonDocument.Parse(searchJson);
                var coins = searchDoc.RootElement.GetProperty("coins");

                if (coins.GetArrayLength() == 0)
                {
                    result.Error = "CoinGecko 未收录该币种";
                    return result;
                }

                // 匹配逻辑：先收集所有符号完全匹配的候选（可能多个，如 ONE 有 ONEchain / Harmony）
                var symUpper = symbol.Trim().ToUpperInvariant();
                var matches = new List<string>();
                foreach (var coin in coins.EnumerateArray())
                {
                    var coinSymbol = coin.GetProperty("symbol").GetString() ?? "";
                    if (coinSymbol.Equals(symUpper, StringComparison.OrdinalIgnoreCase))
                    {
                        var id = coin.GetProperty("id").GetString();
                        if (!string.IsNullOrWhiteSpace(id) && !matches.Contains(id!)) matches.Add(id!);
                    }
                }
                if (matches.Count == 0)
                {
                    // 退回按 name 匹配
                    foreach (var coin in coins.EnumerateArray())
                    {
                        var coinName = coin.GetProperty("name").GetString() ?? "";
                        if (coinName.Equals(symbol.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            var id = coin.GetProperty("id").GetString();
                            if (!string.IsNullOrWhiteSpace(id)) { matches.Add(id!); break; }
                        }
                    }
                }
                if (matches.Count == 0)
                {
                    result.Error = "CoinGecko 未收录该币种";
                    return result;
                }

                // 候选唯一直接用；多个则按交易所交易符号消歧
                coinId = matches.Count == 1
                    ? matches[0]
                    : (await PickByExchangeTickerAsync(symUpper, matches) ?? matches[0]);

                result.SearchName = coins[0].GetProperty("name").GetString() ?? "";
            }
            else
            {
                result.SearchName = "（手工指定 " + coinId + "）";
            }

            result.CoinId = coinId;

            // 步骤2: 详情（失败必须显式标记 —— 否则链路下游会把"接口请求失败"误判成"原生币"）
            var detailUrl = $"https://api.coingecko.com/api/v3/coins/{coinId}?localization=false&community_data=false&developer_data=false";
            // 串行 + 最小间隔 + 退避重试已在 GetStringThrottledAsync 内部完成，这里只负责把失败转成原因
            string detailJson;
            try
            {
                detailJson = await GetStringThrottledAsync(detailUrl);
            }
            catch (Exception ex2)
            {
                result.Error = $"链上数据源请求失败（{ex2.GetType().Name}）";
                return result;
            }
            using var detailDoc = JsonDocument.Parse(detailJson);
            var root = detailDoc.RootElement;

            // 价格与供应量
            if (root.TryGetProperty("market_data", out var market))
            {
                if (market.TryGetProperty("current_price", out var cp) && cp.TryGetProperty("usd", out var usd))
                    result.PriceUsd = usd.GetDouble();
                if (market.TryGetProperty("price_change_percentage_24h", out var chg))
                    result.Change24h = chg.GetDouble();

                // 供应量：持有窗口用；与链无关，任何链拿不到时它照样有值
                var sup = new SupplyInfo();
                if (root.TryGetProperty("symbol", out var smb) && smb.ValueKind == JsonValueKind.String)
                    sup.Symbol = (smb.GetString() ?? "").ToUpperInvariant();
                if (market.TryGetProperty("market_cap", out var mc) && mc.TryGetProperty("usd", out var mcu))
                    sup.MarketCap = mcu.GetDouble();
                if (market.TryGetProperty("fully_diluted_valuation", out var fd) && fd.TryGetProperty("usd", out var fdu))
                    sup.Fdv = fdu.GetDouble();
                if (market.TryGetProperty("circulating_supply", out var cs) && cs.ValueKind == JsonValueKind.Number)
                    sup.Circulating = cs.GetDouble();
                if (market.TryGetProperty("total_supply", out var tsp) && tsp.ValueKind == JsonValueKind.Number)
                    sup.Total = tsp.GetDouble();
                if (market.TryGetProperty("max_supply", out var mx) && mx.ValueKind == JsonValueKind.Number)
                    sup.Max = mx.GetDouble();
                result.Supply = sup;
            }

            // platforms
            var knownAddrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("platforms", out var platforms))
            {
                foreach (var chain in platforms.EnumerateObject())
                {
                    // CoinGecko 用空字符串的链名表示"原生币"（ETH / BTC / Harmony 等）
                    if (string.IsNullOrWhiteSpace(chain.Name)) { result.IsNativeCoin = true; continue; }
                    var addr = chain.Value.GetString();
                    if (string.IsNullOrWhiteSpace(addr)) continue;
                    knownAddrs.Add(addr);

                    var chainName = chain.Name;
                    var displayName = ChainDisplayName(chainName);

                    if (_chainMap.TryGetValue(chainName, out var template))
                    {
                        result.Links.Add(new HolderLink
                        {
                            Chain = chainName,
                            DisplayName = displayName,
                            Contract = addr,
                            Url = string.Format(template, addr)
                        });
                    }
                    else
                    {
                        // 兜底
                        result.Links.Add(new HolderLink
                        {
                            Chain = chainName,
                            DisplayName = displayName,
                            Contract = addr,
                            Url = $"https://www.coingecko.com/en/coins/{coinId}"
                        });
                    }
                }
            }

            // links.blockchain_site —— 项目方登记的官方区块链浏览器。
            // 用途：本程序盯不住的币（原生币 / 非 EVM 链）至少能给出「去哪看」的出口，
            // 而不是只甩一句「不支持」。
            //
            // 必须过滤，实测 CoinGecko 的登记里混着脏数据：
            //   STEEM 的 blockchain_site 第二条是 explorer.energi.network/token/0x18Cd… —— 毫无关系。
            //   ① 有合约的币 → 只保留 URL 里含已知合约地址的（UNI 的 8 条正好逐条对得上）
            //   ② 无合约的币（原生币）→ 丢弃任何含 EVM 地址的链接（原生币不可能有 EVM 合约）
            if (root.TryGetProperty("links", out var linksEl) &&
                linksEl.TryGetProperty("blockchain_site", out var sites) &&
                sites.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sites.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var url = (item.GetString() ?? "").Trim();
                    if (url.Length == 0) continue;
                    if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;

                    var low = url.ToLowerInvariant();
                    if (knownAddrs.Count > 0)
                    {
                        if (!knownAddrs.Any(a => low.Contains(a.ToLowerInvariant()))) continue;
                    }
                    else if (System.Text.RegularExpressions.Regex.IsMatch(low, "0x[0-9a-f]{40}"))
                    {
                        continue;
                    }

                    var siteName = SiteDisplayName(url);
                    if (result.OfficialSites.Any(x => x.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase)))
                        continue;   // 同一家浏览器只留一条
                    result.OfficialSites.Add(new OfficialSite { Name = siteName, Url = url });
                }
            }
        }
        catch (HttpRequestException) { result.Error = "网络错误，请稍后重试"; }
        catch (TaskCanceledException) { result.Error = "请求超时"; }
        catch (Exception ex) { result.Error = $"查询失败: {ex.Message}"; }

        return result;
    }

    /// <summary>常见链浏览器的显示短名；不在表里的退回主机名首段</summary>
    private static readonly Dictionary<string, string> SiteNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["etherscan.io"] = "Etherscan",
        ["bscscan.com"] = "BscScan",
        ["arbiscan.io"] = "Arbiscan",
        ["optimistic.etherscan.io"] = "OP Etherscan",
        ["polygonscan.com"] = "PolygonScan",
        ["snowtrace.io"] = "Snowtrace",
        ["basescan.org"] = "BaseScan",
        ["ethplorer.io"] = "Ethplorer",
        ["nearblocks.io"] = "NEAR Blocks",
        ["explorer.energi.network"] = "Energi",
        ["steemdb.io"] = "SteemDB",
        ["hiveblockexplorer.com"] = "Hive Explorer",
        ["solscan.io"] = "Solscan",
        ["tronscan.org"] = "Tronscan",
        ["blockscout.com"] = "Blockscout",
        ["mempool.space"] = "mempool.space",
        ["blockchair.com"] = "Blockchair",
        ["xrpscan.com"] = "XRPSCAN",
    };

    private static string SiteDisplayName(string url)
    {
        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            if (host.StartsWith("www.")) host = host[4..];
            if (SiteNames.TryGetValue(host, out var known)) return known;
            var head = host.Split('.')[0];
            return head.Length > 0 ? char.ToUpperInvariant(head[0]) + head[1..] : host;
        }
        catch { return url; }
    }

    /// <summary>
    /// 同名币消歧：交易所的符号才是有意义的锚点。
    /// 例：符号 ONE 在 CoinGecko 有两个候选，而交易所里的 ONE 只对应 Harmony ——
    /// 另一个候选 ONEchain 在交易所挂的符号其实是 CROSS。
    /// 做法：拉候选的报价源，只统计"关注的交易所"里 base 符号正好等于该符号的条目，
    /// 带 USDT 交易对的加权。得分最高者胜出，全部为 0 则返回 null（调用方退回原候选）。
    /// </summary>
    private static async Task<string?> PickByExchangeTickerAsync(string symUpper, List<string> candidates)
    {
        string[] tracked = { "binance", "okx", "okex", "bybit", "kucoin", "gate", "bitget" };
        int bestScore = 0;
        string? bestId = null;

        foreach (var cid in candidates.Take(4))
        {
            int score = 0;
            try
            {
                var url = $"https://api.coingecko.com/api/v3/coins/{cid}/tickers?include_exchange_logo=false&depth=false";
                var json = await GetStringThrottledAsync(url);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("tickers", out var arr))
                {
                    foreach (var t in arr.EnumerateArray())
                    {
                        var exId = t.TryGetProperty("market", out var mk) && mk.TryGetProperty("identifier", out var ei)
                            ? (ei.GetString() ?? "").ToLowerInvariant() : "";
                        if (!tracked.Any(k => exId.Contains(k))) continue;

                        var baseSym = (t.TryGetProperty("base", out var b) ? b.GetString() : "") ?? "";
                        if (!baseSym.Equals(symUpper, StringComparison.OrdinalIgnoreCase)) continue;
                        score += 10;

                        var targetSym = (t.TryGetProperty("target", out var tg) ? tg.GetString() : "") ?? "";
                        if (targetSym.Equals("USDT", StringComparison.OrdinalIgnoreCase)) score += 5;
                    }
                }
            }
            catch { }

            if (score > bestScore) { bestScore = score; bestId = cid; }
            await Task.Delay(200);
        }
        return bestId;
    }

    private static string ChainDisplayName(string chain)
    {
        return chain switch
        {
            "ethereum" => "以太坊",
            "binance-smart-chain" => "BSC",
            "polygon-pos" => "Polygon",
            "arbitrum-one" => "Arbitrum",
            "optimistic-ethereum" => "Optimism",
            "base" => "Base",
            "avalanche" => "Avalanche",
            "fantom" => "Fantom",
            "xdai" => "Gnosis",
            "cronos" => "Cronos",
            "zksync" => "zkSync",
            "linea" => "Linea",
            "scroll" => "Scroll",
            "mantle" => "Mantle",
            "polygon-zkevm" => "Polygon zkEVM",
            "celo" => "Celo",
            "solana" => "Solana",
            "tron" => "TRON",
            "near" => "NEAR",
            "sui" => "Sui",
            "aptos" => "Aptos",
            _ => chain
        };
    }
}

public class HolderQueryResult
{
    public string? CoinId { get; set; }
    public string? SearchName { get; set; }
    public double PriceUsd { get; set; }
    public double Change24h { get; set; }
    /// <summary>市值 / 流通量 / 总量 / 上限 / FDV（CoinGecko）</summary>
    public SupplyInfo Supply { get; set; } = new();
    public List<HolderLink> Links { get; set; } = new();
    /// <summary>官方区块链浏览器入口（CoinGecko links.blockchain_site，已过滤脏数据）</summary>
    public List<OfficialSite> OfficialSites { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>是否为原生币（CoinGecko 的 platforms 只给了空链名，如 ETH / BTC / Harmony）</summary>
    public bool IsNativeCoin { get; set; }
    public bool HasData => Links.Count > 0 || Error != null;
}

/// <summary>一个官方区块链浏览器入口</summary>
public class OfficialSite
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

public class HolderLink
{
    public string Chain { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Contract { get; set; } = "";
    public string Url { get; set; } = "";
}
