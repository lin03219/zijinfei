using System.Net.Http;
using System.Text.Json;

namespace FundingRateMonitor.Services;

/// <summary>CoinGecko API — 币种搜索 + 持币链接查询</summary>
public static class CoinGeckoService
{
    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "FundingRateMonitor/1.0" } }
    };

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
    public static async Task<HolderQueryResult> QueryAsync(string symbol)
    {
        var result = new HolderQueryResult();

        // 步骤1: 搜索
        try
        {
            var searchUrl = $"https://api.coingecko.com/api/v3/search?query={Uri.EscapeDataString(symbol)}";
            var searchJson = await _http.GetStringAsync(searchUrl);
            using var searchDoc = JsonDocument.Parse(searchJson);
            var coins = searchDoc.RootElement.GetProperty("coins");

            if (coins.GetArrayLength() == 0)
            {
                result.Error = "CoinGecko 未收录该币种";
                return result;
            }

            // 匹配逻辑
            string? coinId = null;
            var symUpper = symbol.Trim().ToUpperInvariant();
            foreach (var coin in coins.EnumerateArray())
            {
                var coinSymbol = coin.GetProperty("symbol").GetString() ?? "";
                var coinName = coin.GetProperty("name").GetString() ?? "";
                if (coinSymbol.Equals(symUpper, StringComparison.OrdinalIgnoreCase))
                {
                    coinId = coin.GetProperty("id").GetString();
                    break;
                }
            }
            if (coinId == null)
            {
                // 按 name 匹配
                foreach (var coin in coins.EnumerateArray())
                {
                    var coinName = coin.GetProperty("name").GetString() ?? "";
                    if (coinName.Equals(symbol.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        coinId = coin.GetProperty("id").GetString();
                        break;
                    }
                }
            }
            if (coinId == null)
            {
                result.Error = "CoinGecko 未收录该币种";
                return result;
            }
            result.CoinId = coinId;
            result.SearchName = coins[0].GetProperty("name").GetString() ?? "";

            // 步骤2: 详情
            var detailUrl = $"https://api.coingecko.com/api/v3/coins/{coinId}?localization=false&community_data=false&developer_data=false";
            var detailJson = await _http.GetStringAsync(detailUrl);
            using var detailDoc = JsonDocument.Parse(detailJson);
            var root = detailDoc.RootElement;

            // 价格
            if (root.TryGetProperty("market_data", out var market))
            {
                if (market.TryGetProperty("current_price", out var cp) && cp.TryGetProperty("usd", out var usd))
                    result.PriceUsd = usd.GetDouble();
                if (market.TryGetProperty("price_change_percentage_24h", out var chg))
                    result.Change24h = chg.GetDouble();
            }

            // platforms
            if (root.TryGetProperty("platforms", out var platforms))
            {
                foreach (var chain in platforms.EnumerateObject())
                {
                    var addr = chain.Value.GetString();
                    if (string.IsNullOrWhiteSpace(addr)) continue;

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
        }
        catch (HttpRequestException) { result.Error = "网络错误，请稍后重试"; }
        catch (TaskCanceledException) { result.Error = "请求超时"; }
        catch (Exception ex) { result.Error = $"查询失败: {ex.Message}"; }

        return result;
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
    public List<HolderLink> Links { get; set; } = new();
    public string? Error { get; set; }
    public bool HasData => Links.Count > 0 || Error != null;
}

public class HolderLink
{
    public string Chain { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Contract { get; set; } = "";
    public string Url { get; set; } = "";
}
