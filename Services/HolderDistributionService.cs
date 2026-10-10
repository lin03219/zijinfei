using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 持币分布（Blockscout 公开接口，免密钥、无配额）。
///
/// 实测结论（2026-09-24）：
///  - 可用链：ethereum / arbitrum-one / optimistic-ethereum / polygon-pos / xdai / unichain
///  - 不可用：BSC、Avalanche（无对应 Blockscout 实例，返回 404）→ 调用前先 <see cref="Supports"/> 判断
///  - 单页固定返回前 50 条，且**不提供持币人数** —— 所以集中度用"前 10 / 前 50 占比"表达
///  - 每条自带地址标签（Timelock / UniswapV3Pool / PoolManager 等），用于自动归类
/// </summary>
public static class HolderDistributionService
{
    /// <summary>CoinGecko 平台名 → Blockscout 基址</summary>
    private static readonly Dictionary<string, string> BaseUrls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ethereum"] = "https://eth.blockscout.com",
        ["arbitrum-one"] = "https://arbitrum.blockscout.com",
        ["optimistic-ethereum"] = "https://optimism.blockscout.com",
        ["polygon-pos"] = "https://polygon.blockscout.com",
        ["xdai"] = "https://gnosis.blockscout.com",
        ["unichain"] = "https://unichain.blockscout.com",
    };

    public static bool Supports(string cgChain) =>
        !string.IsNullOrWhiteSpace(cgChain) && BaseUrls.ContainsKey(cgChain);

    /// <summary>地址跳区块浏览器（按链选）</summary>
    private static readonly Dictionary<string, string> Explorers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ethereum"] = "https://etherscan.io/address/{0}",
        ["binance-smart-chain"] = "https://bscscan.com/address/{0}",
        ["polygon-pos"] = "https://polygonscan.com/address/{0}",
        ["arbitrum-one"] = "https://arbiscan.io/address/{0}",
        ["optimistic-ethereum"] = "https://optimistic.etherscan.io/address/{0}",
        ["base"] = "https://basescan.org/address/{0}",
        ["avalanche"] = "https://snowtrace.io/address/{0}",
        ["xdai"] = "https://gnosisscan.io/address/{0}",
        ["unichain"] = "https://uniscan.xyz/address/{0}",
        ["linea"] = "https://lineascan.build/address/{0}",
        ["scroll"] = "https://scrollscan.com/address/{0}",
        ["mantle"] = "https://mantlescan.xyz/address/{0}",
        ["celo"] = "https://celoscan.io/address/{0}",
        ["polygon-zkevm"] = "https://zkevm.polygonscan.com/address/{0}",
        ["blast"] = "https://blastscan.io/address/{0}",
        ["gnosis"] = "https://gnosisscan.io/address/{0}",
    };

    public static string ExplorerUrl(string cgChain, string address)
        => Explorers.TryGetValue(cgChain ?? "", out var t) && !string.IsNullOrWhiteSpace(address)
            ? string.Format(t, address)
            : "";

    // ==================== HTTP ====================

    private static readonly object _httpLock = new();
    private static HttpClient? _direct;
    private static readonly Dictionary<string, HttpClient> _proxied = new();

    private static HttpClient Client(string? proxy)
    {
        lock (_httpLock)
        {
            if (string.IsNullOrWhiteSpace(proxy))
                return _direct ??= NewClient(null);
            if (!_proxied.TryGetValue(proxy!, out var c))
                c = _proxied[proxy!] = NewClient(proxy);
            return c;
        }
    }

    private static HttpClient NewClient(string? proxy)
    {
        var c = string.IsNullOrWhiteSpace(proxy)
            ? new HttpClient()
            : new HttpClient(new HttpClientHandler { Proxy = new WebProxy(proxy!) });
        c.Timeout = TimeSpan.FromSeconds(20);
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FundingRateMonitor/1.0");
        return c;
    }

    // 免费接口也要有礼貌：串行（不并发）+ 最小间隔（不密集）。
    // 实测 Blockscout 响应头 x-ratelimit-remaining 起始约 180（按时间窗口恢复），
    // 本站点单次切链只用 2 个请求，间隔只是保险。
    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static DateTime _lastCallUtc = DateTime.MinValue;
    private const int MinGapMs = 300;

    private static async Task<string?> GetAsync(HttpClient client, string url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var gap = MinGapMs - (int)(DateTime.UtcNow - _lastCallUtc).TotalMilliseconds;
            if (gap > 0) await Task.Delay(gap, ct);
            _lastCallUtc = DateTime.UtcNow;

            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch { return null; }
        finally { _gate.Release(); }
    }

    // ==================== 缓存 ====================

    private static readonly Dictionary<string, (DateTime At, HolderDistribution Data)> _cache = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>取某条链上某个合约的持币分布；不支持该链或取数失败返回 null</summary>
    public static async Task<HolderDistribution?> FetchAsync(
        string cgChain, string contract, string? proxy, CancellationToken ct = default)
    {
        if (!Supports(cgChain) || string.IsNullOrWhiteSpace(contract)) return null;

        var key = cgChain + "|" + contract.ToLowerInvariant();
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheTtl)
                return hit.Data;
        }

        var baseUrl = BaseUrls[cgChain];
        var client = Client(proxy);

        // 1) 代币详情：decimals（换算数量）与链上总量（占比分母 —— 必须用同一份合约的总量）
        int decimals = 18;
        double totalSupplyRaw = 0;
        var metaJson = await GetAsync(client, $"{baseUrl}/api/v2/tokens/{contract}", ct);
        if (!string.IsNullOrEmpty(metaJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(metaJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("decimals", out var dec))
                {
                    if (dec.ValueKind == JsonValueKind.String && int.TryParse(dec.GetString(), out var dv) && dv is >= 0 and <= 36)
                        decimals = dv;
                    else if (dec.ValueKind == JsonValueKind.Number && dec.GetInt32() is >= 0 and <= 36)
                        decimals = dec.GetInt32();
                }
                if (root.TryGetProperty("total_supply", out var ts)) totalSupplyRaw = ParseDouble(ts);
            }
            catch { }
        }

        // 2) 前 50 大持币
        var holdersJson = await GetAsync(client, $"{baseUrl}/api/v2/tokens/{contract}/holders", ct);
        if (string.IsNullOrEmpty(holdersJson)) return null;

        var dist = new HolderDistribution();
        try
        {
            using var doc = JsonDocument.Parse(holdersJson);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return null;

            double sum10 = 0, sumAll = 0, burn = 0, pool = 0, lockP = 0, safeP = 0, lendP = 0, protoP = 0, addr = 0;
            int rank = 0;

            foreach (var it in items.EnumerateArray())
            {
                if (!it.TryGetProperty("address", out var a) || a.ValueKind != JsonValueKind.Object) continue;
                var hash = a.TryGetProperty("hash", out var h) ? (h.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(hash)) continue;

                var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                bool isContract = a.TryGetProperty("is_contract", out var ic) && ic.ValueKind == JsonValueKind.True;

                double valueRaw = it.TryGetProperty("value", out var v) ? ParseDouble(v) : 0;
                double amount = decimals > 0 ? valueRaw / Math.Pow(10, decimals) : valueRaw;
                double pct = totalSupplyRaw > 0 ? valueRaw / totalSupplyRaw * 100.0 : 0;

                var kind = Classify(hash, name, isContract);
                rank++;

                dist.Rows.Add(new HolderRow
                {
                    Rank = rank,
                    Address = hash,
                    Name = name,
                    Kind = kind,
                    Amount = amount,
                    SharePct = pct,
                    Url = ExplorerUrl(cgChain, hash),
                });

                sumAll += pct;
                if (rank <= 10) sum10 += pct;

                switch (kind)
                {
                    case HolderKind.Burn: burn += pct; break;
                    case HolderKind.Pool: pool += pct; break;
                    case HolderKind.Lock: lockP += pct; break;
                    case HolderKind.Safe: safeP += pct; break;
                    case HolderKind.Lending: lendP += pct; break;
                    case HolderKind.Protocol: protoP += pct; break;
                    default: addr += pct; break;
                }
            }

            dist.Scanned = dist.Rows.Count;

            // 迷你条相对榜首归一化（榜首满格）—— 按绝对百分比画的话，小额行几乎看不见
            double maxShare = 0;
            foreach (var r in dist.Rows) if (r.SharePct > maxShare) maxShare = r.SharePct;
            if (maxShare > 0)
                foreach (var r in dist.Rows) r.ShareBarPct = r.SharePct / maxShare * 100.0;

            dist.Top10Pct = Math.Round(sum10, 2);
            dist.Top50Pct = Math.Round(sumAll, 2);
            dist.BurnPct = Math.Round(burn, 2);
            dist.PoolPct = Math.Round(pool, 2);
            dist.LockPct = Math.Round(lockP, 2);
            dist.SafePct = Math.Round(safeP, 2);
            dist.LendingPct = Math.Round(lendP, 2);
            dist.ProtocolPct = Math.Round(protoP, 2);
            dist.AddressPct = Math.Round(addr, 2);
            dist.Legend = BuildLegend(dist);
        }
        catch { return null; }

        if (dist.Rows.Count == 0) return null;

        lock (_cache) { _cache[key] = (DateTime.UtcNow, dist); }
        return dist;
    }

    /// <summary>
    /// 归类规则（依据 Blockscout 自带的地址标签关键词 + 是否合约）。
    /// 判定顺序要紧：销毁 → 池子 → 锁仓 → 金库多签 → 借贷 → 其他合约 → 地址。
    ///
    /// ⚠ 实测样本（2026-09-24）：前 50 名里 Blockscout 带名的只有 4~17 条，且**全是合约名**
    /// （Timelock / GnosisSafeProxy / Aave v3 / Morpho / ERC1967Proxy …），**没有一条交易所归属**。
    /// 原因：交易所的币分散在几万个每用户充值地址里，单个余额小，天然挤不进余额榜前 50。
    /// 所以这里刻意**不判「是哪家交易所」**，只判「这是什么合约」—— 那才是这个数据能支撑的信息。
    /// </summary>
    private static HolderKind Classify(string address, string? name, bool isContract)
    {
        var a = address.ToLowerInvariant();
        if (a == "0x0000000000000000000000000000000000000000" ||
            a == "0x000000000000000000000000000000000000dead" ||
            a == "0x0000000000000000000000000000000000000001")
            return HolderKind.Burn;

        var n = (name ?? "").ToLowerInvariant();

        // 池子 / 做市（UniswapV3Pool、PoolManager、Pair…）—— 这不是「持仓」，是给人换币用的。
        // 实测 Blockscout 对交易对会直接给「PEPE / WETH」这种名字，没有 pool 字样，所以带「 / 」也算池子。
        if (n.Contains("pool") || n.Contains("pair") || n.Contains("manager") ||
            n.Contains("amm") || n.Contains("liquidity") || n.Contains(" / "))
            return HolderKind.Pool;

        // 锁仓 / 归属 —— 项目方筹码，解锁即抛压
        if (n.Contains("timelock") || n.Contains("vesting") || n.Contains("escrow") ||
            n.Contains("lockup"))
            return HolderKind.Lock;

        // 金库 / 多签 —— 项目方可控筹码
        if (n.Contains("vault") || n.Contains("safe") || n.Contains("multisig") ||
            n.Contains("gnosis") || n.Contains("treasury"))
            return HolderKind.Safe;

        // 借贷协议 —— 币已经被借出去做空或加杠杆
        if (n.Contains("aave") || n.Contains("morpho") || n.Contains("compound") ||
            n.Contains("maker") || n.Contains("ctoken") || n.Contains("lend"))
            return HolderKind.Lending;

        return isContract ? HolderKind.Protocol : HolderKind.Address;
    }

    /// <summary>
    /// 组装图例：只列占比 &gt; 0 的类别（占比为 0 的类别显示「—」没有意义），
    /// 每项自带悬停解释，XAML 侧直接 ToolTip="{Binding Tip}"。
    /// </summary>
    private static List<LegendItem> BuildLegend(HolderDistribution d)
    {
        var all = new (string name, string color, double pct, string tip)[]
        {
            ("销毁", "#888780", d.BurnPct,
                "打进无人掌握私钥的地址、永久取不出来的币。销毁越多，实际流通越少。"),
            ("流动性池", "#378ADD", d.PoolPct,
                "放在 DEX 池子里供人换币的部分。它不是「有人在持有」，看控盘度时应当扣掉。"),
            ("锁仓", "#7F77DD", d.LockPct,
                "项目方的锁仓 / 归属合约（Timelock、Vesting）。这部分会按时间表解锁，是最确定的未来抛压。"),
            ("金库·多签", "#EF9F27", d.SafePct,
                "项目方的金库与多签钱包（Vault、Safe）。属于项目方可随时动用的筹码。"),
            ("借贷", "#E24B4A", d.LendingPct,
                "借贷协议里的币（Aave、Morpho 等）。出现在这里说明这批币已经被借出去做空或加杠杆。"),
            ("合约", "#5DCAA5", d.ProtocolPct,
                "其他合约地址（各类代理、桥、分发合约）。识别不出具体用途的都归到这里。"),
            ("地址", "#D8D6CE", d.AddressPct,
                "排除上面几类之后剩下的普通钱包：个人、机构、做市商。"),
        };

        var list = new List<LegendItem>();
        foreach (var (name, color, pct, tip) in all)
        {
            if (pct <= 0) continue;
            list.Add(new LegendItem
            {
                Name = name,
                Color = color,
                Pct = pct,
                Text = pct.ToString("0.0", CultureInfo.InvariantCulture) + "%",
                Tip = tip,
            });
        }
        return list;
    }

    private static double ParseDouble(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number) return el.GetDouble();
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return d;
        return 0;
    }
}
