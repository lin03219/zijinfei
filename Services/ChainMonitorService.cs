using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 链上大额转账监控。
///
/// 设计要点：
///  1. 以坑位币种为入口 —— 币加入坑位即自动开始监控，用户不需要维护任何地址。
///  2. 币 → 链上合约地址 复用 CoinGeckoService.QueryAsync（自带价格）。
///  3. 每一条链一条 WebSocket 连接，该链上所有币共享此连接（各自一个 eth_subscribe）。
///  4. 地址身份靠链上特征自动识别，不依赖付费标签库。
/// </summary>
public sealed class ChainMonitorService : IDisposable
{
    private const string TransferTopic = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";

    private readonly AppConfig _config;
    private readonly IWebProxy? _proxy;
    private readonly HttpClient _http;
    private readonly object _lock = new();

    private readonly Dictionary<string, ChainWsConnection> _conns = new();        // chainKey -> 连接
    private readonly Dictionary<string, List<TokenContract>> _symbolContracts = new();
    private readonly Dictionary<string, string> _contractToSymbol = new();        // 合约(小写) -> 币
    private readonly Dictionary<string, ChainSymbolState> _states = new();
    private readonly Dictionary<string, ChainConnectionStatus> _statuses = new();
    private readonly Dictionary<string, AddressRecord> _addrCache = new();        // 地址 -> 身份
    private readonly Dictionary<string, decimal> _prices = new();                 // 币 -> USD

    /// <summary>
    /// 内置交易所地址表（随程序发布 chain_labels.json）：chainId -> (地址小写 -> 交易所名)。
    /// 数据整理自 Etherscan 标签库的公开版本 —— **免密钥、离线可用、零请求、零限流**。
    /// 只在地址不是合约时才查它：否则币安那些名字里带 "Binance" 的代币合约会被误判成交易所。
    /// </summary>
    private static Dictionary<string, Dictionary<string, Dictionary<string, string>>>? _labelTable;
    private static readonly Dictionary<string, Dictionary<string, string>> _emptyBuckets = new();

    /// <summary>chainId -> { hot: {地址: 品牌}, dep: {...}, ex: {...} }</summary>
    private static Dictionary<string, Dictionary<string, string>> LabelTableOf(int chainId)
    {
        if (_labelTable == null)
        {
            var t = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
            try
            {
                // 优先程序目录的 chain_labels.json（可替换），没有就用 exe 内嵌的那份
                var json = AppResources.ReadText("chain_labels.json");
                if (!string.IsNullOrEmpty(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    foreach (var ch in doc.RootElement.EnumerateObject())
                    {
                        if (ch.Value.ValueKind != JsonValueKind.Object) continue;
                        var buckets = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var bk in ch.Value.EnumerateObject())
                        {
                            if (bk.Value.ValueKind != JsonValueKind.Object) continue;
                            var inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var kv in bk.Value.EnumerateObject())
                                if (kv.Value.ValueKind == JsonValueKind.String)
                                    inner[kv.Name] = kv.Value.GetString() ?? "";
                            buckets[bk.Name] = inner;
                        }
                        t[ch.Name] = buckets;
                    }
                }
            }
            catch { }
            _labelTable = t;
        }
        return _labelTable.TryGetValue(chainId.ToString(), out var m) ? m : _emptyBuckets;
    }

    /// <summary>
    /// 查内置交易所表。分三个桶：hot=热钱包 / dep=交易所的每用户充值地址 / ex=类型未知。
    /// **dep 是散户噪音，主指标必须排掉它**；hot 才是真正代表交易所动作的地址。
    /// </summary>
    private static bool TryBrandOf(string chainKey, string address,
                                   out string brand, out bool isHot, out bool isDeposit)
    {
        brand = ""; isHot = false; isDeposit = false;
        var def = ChainCatalog.Get(chainKey);
        if (def == null || def.ChainId <= 0) return false;

        var buckets = LabelTableOf(def.ChainId);
        if (buckets.TryGetValue("hot", out var h) && h.TryGetValue(address, out var b1))
        { brand = b1; isHot = true; return true; }
        if (buckets.TryGetValue("dep", out var d) && d.TryGetValue(address, out var b2))
        { brand = b2; isDeposit = true; return true; }
        if (buckets.TryGetValue("ex", out var e) && e.TryGetValue(address, out var b3))
        { brand = b3; return true; }
        return false;
    }

    /// <summary>
    /// 跨链品牌回退：本链桶查不到时，去**其他 EVM 链**的 hot / ex 桶找同一个地址。
    ///
    /// 为什么需要它：标签库是**按链分桶**的，同一个地址只要数据源把它归到了别的链，
    /// 本链就查不到 —— 币安在 BASE 上的主力热钱包 0x3304…566a 就是这样，
    /// AVAX 桶里白纸黑字写着「币安」，BASE 桶里没有，于是被 nonce 启发式兜成
    /// 没名没姓的「交易所」，界面上只能显示"流出交易所"（2026-10-01 老板发现）。
    ///
    /// 依据：EOA 由私钥派生，同一个地址在不同 EVM 链上必然是同一个主体控制的。
    ///
    /// 两条边界：
    /// ① **只对已确认非合约的地址调用**（由调用方保证）—— CREATE2 能让不同实体
    ///    在不同链上占同一个地址，合约不在复用范围；
    /// ② **dep 桶不参与** —— 那是交易所给每个用户开的充值地址（ETH 上就有 2.4 万条），
    ///    跨链复用毫无意义，只会凭空多出误判。
    ///
    /// 两轮扫描：先全链找 hot（能顺带拿到"这是热钱包"这个属性），找不到再全链找 ex。
    /// </summary>
    private static bool TryBrandCrossChain(string chainKey, string address, out string brand, out bool isHot)
    {
        brand = ""; isHot = false;
        var def = ChainCatalog.Get(chainKey);
        if (def == null || def.ChainId <= 0) return false;

        LabelTableOf(def.ChainId);   // 确保表已惰性加载（下面拿到的都是同一份引用）
        var others = ChainCatalog.All.Values
            .Where(d => d.ChainId > 0 && d.ChainId != def.ChainId)
            .Select(d => LabelTableOf(d.ChainId))
            .ToArray();
        if (others.Length == 0) return false;

        foreach (var bk in others)
            if (bk.TryGetValue("hot", out var h) && h.TryGetValue(address, out var b1))
            { brand = b1; isHot = true; return true; }

        foreach (var bk in others)
            if (bk.TryGetValue("ex", out var e) && e.TryGetValue(address, out var b2))
            { brand = b2; return true; }

        return false;
    }

    /// <summary>查内置交易所表；命中返回交易所名，未命中返回空串</summary>
    private static string BrandOf(string chainKey, string address)
        => TryBrandOf(chainKey, address, out var b, out _, out _) ? b : "";

    /// <summary>交易所关键字 → 统一显示名（与生成脚本保持一致）</summary>
    private static readonly (string Key, string Name)[] _brandKeys =
    {
        ("binance", "币安"), ("okx", "OKX"), ("okex", "OKX"), ("bybit", "Bybit"),
        ("kucoin", "KuCoin"), ("gate.io", "Gate"), ("gateio", "Gate"), ("bitget", "Bitget"),
        ("coinbase", "Coinbase"), ("kraken", "Kraken"), ("mexc", "MEXC"), ("htx", "HTX"),
        ("huobi", "HTX"), ("upbit", "Upbit"), ("bithumb", "Bithumb"), ("bitfinex", "Bitfinex"),
        ("gemini", "Gemini"), ("bitstamp", "Bitstamp"), ("bitmart", "BitMart"), ("lbank", "LBank"),
        ("bingx", "BingX"), ("coinex", "CoinEx"), ("poloniex", "Poloniex"), ("bitrue", "Bitrue"),
        ("phemex", "Phemex"), ("crypto.com", "Crypto.com"),
    };

    private static string? MatchBrand(string text)
    {
        var t = text.ToLowerInvariant();
        foreach (var (k, n) in _brandKeys) if (t.Contains(k)) return n;
        return null;
    }

    /// <summary>内置地址表概况（设置界面显示）：上次更新时间 + 地址数</summary>
    public static string LabelTableInfo()
    {
        try
        {
            // 磁盘上有就显示它的更新时间（说明是外置文件），用的是 exe 内嵌的则标明「内置」
            var diskAt = AppResources.DiskWriteTime("chain_labels.json");
            LabelTableOf(1);   // 触发加载（磁盘文件或内嵌资源）
            int n = 0;
            if (_labelTable != null)
                foreach (var kv in _labelTable)
                    foreach (var bk in kv.Value.Values) n += bk.Count;
            if (n == 0) return "地址表缺失";
            return diskAt.HasValue
                ? $"上次 {diskAt.Value:MM-dd HH:mm} · {n:N0} 个地址"
                : $"内置 · {n:N0} 个地址";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 联网重抓地址表（eth-labels 开源数据集的 GitHub 源，免密钥），
    /// 成功则**合并**进程序目录的 chain_labels.json 并立即热加载。返回新增地址数，0 表示失败。
    ///
    /// 2026-10-01 换源：原来用的 eth-labels.com API 已整站下线（404）。
    /// 现改为直接拉它背后的开源仓库（dawsbot/eth-labels，默认分支 `v1`）的 accounts.csv ——
    /// 约 12MB、覆盖全部链，**只在内存里解析、不落盘**，最终只写出一份约 1.5MB 的
    /// chain_labels.json（覆盖旧的），磁盘净增≈0。
    /// 采用**合并**而非覆盖：老表里有我人工核实补录的地址，不能被冲掉。
    /// </summary>
    public async Task<int> RefreshLabelTableAsync()
    {
        const string url = "https://raw.githubusercontent.com/dawsbot/eth-labels/v1/data/csv/accounts.csv";

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in ChainCatalog.All.Values)
            if (d.ChainId > 0) wanted.Add(d.ChainId.ToString());

        // 起点 = 现有表（磁盘优先，其次 exe 内嵌），新数据往里面补
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
        try
        {
            var oldJson = AppResources.ReadText("chain_labels.json");
            if (!string.IsNullOrEmpty(oldJson))
            {
                var parsed = JsonSerializer.Deserialize<
                    Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(oldJson);
                if (parsed != null)
                {
                    foreach (var kv in parsed)
                    {
                        var nb = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var b in kv.Value)
                            nb[b.Key] = new Dictionary<string, string>(b.Value, StringComparer.OrdinalIgnoreCase);
                        result[kv.Key] = nb;
                    }
                }
            }
        }
        catch { }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FundingRateMonitor/1.0");

        string csv;
        try { csv = await http.GetStringAsync(url); }
        catch (Exception ex) { Log($"地址表下载失败：{ex.GetType().Name}"); return 0; }
        if (csv.Length < 1000) { Log("地址表内容异常（过短），保持原表不动"); return 0; }

        int added = 0;
        foreach (var rawLine in csv.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            var f = SplitCsvLine(line);
            if (f.Count < 4) continue;

            var addr = f[0].Trim().ToLowerInvariant();
            var chain = f[1].Trim();
            if (addr.Length != 42 || !addr.StartsWith("0x")) continue;
            if (!wanted.Contains(chain)) continue;

            var brand = MatchBrand(f[2] + " " + f[3]);
            if (brand == null) continue;

            if (!result.TryGetValue(chain, out var buckets))
            {
                buckets = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                result[chain] = buckets;
            }
            foreach (var bn in new[] { "hot", "dep", "ex" })
                if (!buckets.ContainsKey(bn)) buckets[bn] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var tag = f[3];
            var bucket = System.Text.RegularExpressions.Regex.IsMatch(tag, @"\b(hot\s*wallet|hot)\b",
                             System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "hot"
                       : System.Text.RegularExpressions.Regex.IsMatch(tag, @"\b(dep|deposit)\b",
                             System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "dep" : "ex";

            if (!buckets[bucket].ContainsKey(addr))
            {
                buckets[bucket][addr] = brand;
                added++;
            }
        }

        // ⚠ 即使「没有新增」也必须落盘 —— 否则程序目录永远没有 chain_labels.json，
        //   下次启动又判定"超 7 天未更新"，于是每次开机都白下载 12MB。
        //   落盘只刷新 mtime，7 天内不会再拉。
        if (added == 0) Log("地址表已是最新（无新增地址），仅刷新本地时间戳");

        int total = 0;
        foreach (var kv in result)
            foreach (var bk in kv.Value.Values) total += bk.Count;

        try
        {
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_labels.json");
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(result), new UTF8Encoding(false));
            _labelTable = null;              // 下次查表重新加载
            lock (_lock) _addrCache.Clear(); // 旧的身份判定按新表重来
            Log($"地址表已更新：新增 {added:N0} 个，合计 {total:N0} 个");
        }
        catch (Exception ex) { Log($"地址表写入失败：{ex.GetType().Name}"); return 0; }

        return total == 0 ? 0 : Math.Max(added, 1);   // 返回 >0 表示"这次确实处理过"
    }

    /// <summary>
    /// 启动时调用：程序目录还没有 chain_labels.json、或它超过 <paramref name="maxAgeDays"/> 天
    /// 没更新过，就**后台**自动拉一次。不阻塞启动，失败也不影响使用（继续用 exe 内嵌的那份）。
    /// </summary>
    public void EnsureLabelTableFresh(int maxAgeDays = 7)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_labels.json");
                if (System.IO.File.Exists(path) &&
                    (DateTime.Now - System.IO.File.GetLastWriteTime(path)).TotalDays < maxAgeDays)
                    return;

                Log($"地址表超过 {maxAgeDays} 天未更新，开始自动更新…");
                var n = await RefreshLabelTableAsync();
                if (n > 0) Log($"地址表自动更新完成，新增 {n:N0} 个地址");
            }
            catch { }
        });
    }

    /// <summary>极简 CSV 行解析：支持字段被双引号包裹、以及 "" 转义。够用且不引第三方库。</summary>
    private static List<string> SplitCsvLine(string line)
    {
        var res = new List<string>(8);
        var sb = new System.Text.StringBuilder();
        bool inQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuote)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuote = false;
                }
                else sb.Append(ch);
            }
            else
            {
                if (ch == '"') inQuote = true;
                else if (ch == ',') { res.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
        }
        res.Add(sb.ToString());
        return res;
    }
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public event Action<ChainTransferEvent>? OnTransfer;
    public event Action<string>? OnLog;
    public event Action? OnStatusChanged;
    /// <summary>某个币的合约解析完成并已开始订阅（symbol, 合约数）</summary>
    public event Action<string, int>? OnSymbolReady;

    /// <summary>某个币无法纳入链上监控（symbol, 原因）—— 界面据此给出说明而不是留白</summary>
    public event Action<string, string>? OnSymbolSkipped;

    /// <summary>该币累计收到的原始转账笔数（含未达阈值的），每秒最多推送一次</summary>
    public event Action<string, int>? OnRawCountChanged;

    private readonly Dictionary<string, int> _rawCounts = new();
    private readonly Dictionary<string, DateTime> _rawTickAt = new();
    private readonly Dictionary<string, DateTime> _priceAt = new();     // 币 -> 上次刷新价格的时间
    private System.Threading.Timer? _dailyTimer;

    /// <summary>当日统计的起点（每次每日归零后重置）</summary>
    private DateTime _sessionStart = DateTime.Now;

    /// <summary>每日归零已完成（界面据此清空流水与计数）</summary>
    public event Action? OnDailyReset;

    /// <summary>当日统计起点，界面显示"自 X 起"用</summary>
    public DateTime SessionStart { get { lock (_lock) return _sessionStart; } }

    /// <summary>某币已收到的原始转账笔数（含未达阈值的）</summary>
    public int RawCountOf(string symbol)
    {
        lock (_lock) return _rawCounts.TryGetValue(symbol, out var n) ? n : 0;
    }

    /// <summary>已推送给界面的历史事件上限（环形）；供后打开的窗口回放</summary>
    private const int MaxHistory = 800;
    private readonly List<ChainTransferEvent> _history = new();

    /// <summary>
    /// 取历史事件（**时间正序**，只含当前仍在监控的币）。
    /// 正序是给回放用的：视图逐条 Insert(0, e)，最后正好倒成"新的在最上面"。
    /// （早先返回倒序，回放后整个列表是反的 —— 老的在上面。）
    /// </summary>
    public IReadOnlyList<ChainTransferEvent> HistorySnapshot()
    {
        lock (_lock)
        {
            var alive = new HashSet<string>(_symbolContracts.Keys, StringComparer.OrdinalIgnoreCase);
            return _history.Where(e => alive.Contains(e.Symbol))
                           .OrderBy(e => e.Time)
                           .ToList();
        }
    }

    // ==================== 每日归零 / 价格刷新 ====================

    /// <summary>挂上"每 15 分钟醒一次"的定时器：跨日则归零，否则顺手刷新过期价格</summary>
    private void StartDailyTimer()
    {
        _dailyTimer?.Dispose();
        _dailyTimer = new System.Threading.Timer(_ => OnDailyTick(), null,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15));
    }

    private void OnDailyTick()
    {
        if (_disposed) return;
        try
        {
            DateTime start;
            lock (_lock) start = _sessionStart;
            // 跨日 -> 归零；同一日内 -> 只刷新价格
            if (DateTime.Now.Date != start.Date)
            {
                ResetDaily();
                return;
            }
            _ = RefreshStalePricesAsync();
        }
        catch { }
    }

    /// <summary>
    /// 把"当日"统计全部归零。
    /// 只清计数与流水；**不动**合约解析结果、订阅连接、地址身份缓存、价格缓存
    /// —— 那些清了要重新联网，与"当日统计"无关。
    /// </summary>
    public void ResetDaily()
    {
        lock (_lock)
        {
            foreach (var s in _states.Values) s.ResetSession();
            foreach (var st in _statuses.Values) st.TodayEvents = 0;
            _history.Clear();
            _rawCounts.Clear();
            _rawTickAt.Clear();
            _sessionStart = DateTime.Now;
        }
        _identifyCooldown.Clear();
        Log("已按日归零：净流入/流出、大额笔数、原始计数、流水全部清零（订阅与缓存保留）");
        OnDailyReset?.Invoke();
        OnStatusChanged?.Invoke();
    }

    /// <summary>价格超过 60 分钟就重新取一次（不重取合约，合约不会变）</summary>
    private async Task RefreshStalePricesAsync()
    {
        List<string> syms;
        lock (_lock) syms = _symbolContracts.Keys.ToList();

        foreach (var s in syms)
        {
            if (_disposed || _cts == null || _cts.IsCancellationRequested) return;

            bool due;
            lock (_lock) due = !_priceAt.TryGetValue(s, out var t) || (DateTime.Now - t).TotalMinutes >= 60;
            if (!due) continue;

            try
            {
                var q = await CoinGeckoService.QueryAsync(s);
                if (q.PriceUsd > 0) lock (_lock) _prices[s] = (decimal)q.PriceUsd;
                lock (_lock) _priceAt[s] = DateTime.Now;
            }
            catch { }
        }
    }

    /// <summary>大额阈值（USD），低于此值不进入流水</summary>
    public decimal BigThresholdUsd { get; set; } = 100_000m;

    public IReadOnlyDictionary<string, ChainSymbolState> States => _states;
    public IReadOnlyDictionary<string, ChainConnectionStatus> Statuses => _statuses;

    /// <summary>当前已纳入链上监控的币种</summary>
    public IReadOnlyList<string> Symbols
    {
        get { lock (_lock) return _symbolContracts.Keys.ToList(); }
    }

    public ChainMonitorService(AppConfig config, IWebProxy? proxy)
    {
        _config = config;
        _proxy = proxy;
        var handler = new HttpClientHandler();
        if (proxy != null) { handler.Proxy = proxy; handler.UseProxy = true; }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FundingRateMonitor/1.0");
    }

    private void Log(string msg)
    {
        OnLog?.Invoke("[链上] " + msg);
        // 同时落盘，便于排查（程序目录 chain_debug.log）
        try
        {
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_debug.log");
            // 日志滚动：超过 5 MB 就挪成 .old（只留一代），避免长期运行无限增长
            var fi = new System.IO.FileInfo(path);
            if (fi.Exists && fi.Length > 5 * 1024 * 1024)
            {
                var old = path + ".old";
                if (System.IO.File.Exists(old)) System.IO.File.Delete(old);
                System.IO.File.Move(path, old);
            }
            System.IO.File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    // ==================== 启动 / 停止 ====================

    public void Start()
    {
        _cts = new CancellationTokenSource();
        StartDailyTimer();
        Log("链上监控已启动（每日 00:00 自动归零当日统计）");
    }

    /// <summary>把坑位币种纳入链上监控：解析合约 -> 建链连接 -> 订阅</summary>
    public async Task AddSymbolAsync(string symbol)
    {
        symbol = symbol.ToUpperInvariant().Trim();
        lock (_lock)
        {
            if (_symbolContracts.ContainsKey(symbol)) return;
            _symbolContracts[symbol] = new List<TokenContract>();
            _states[symbol] = new ChainSymbolState(symbol);
        }

        try
        {
            Log($"开始解析 {symbol} 的链上合约…");
            // 同名币消歧：交易所符号与 CoinGecko 的 id 常常对不上（币安的 ONE 是 Harmony，
            // 而 CoinGecko 按符号取第一个会拿到 ONEchain）。允许用 chain_overrides.json 手工指定。
            var overrides = LoadOverrides();
            overrides.TryGetValue(symbol, out var forcedCoinId);
            if (!string.IsNullOrEmpty(forcedCoinId)) Log($"{symbol} 使用手工指定的 coinId：{forcedCoinId}");

            var q = await CoinGeckoService.QueryAsync(symbol, forcedCoinId);
            if (q == null || string.IsNullOrWhiteSpace(q.CoinId))
            {
                Log($"{symbol} 未在 CoinGecko 找到，跳过链上监控（{q?.Error}）");
                OnSymbolSkipped?.Invoke(symbol, "CoinGecko 未收录该币，无法定位合约");
                return;
            }
            if (q.PriceUsd > 0) _prices[symbol] = (decimal)q.PriceUsd;
            Log($"{symbol} coinId={q.CoinId}，价格 ${q.PriceUsd:0.####}，CoinGecko 返回 {q.Links.Count} 条链记录");

            var list = new List<TokenContract>();
            foreach (var link in q.Links)
            {
                var chainKey = ChainCatalog.KeyByCoingeckoId(link.Chain);
                if (chainKey == null) continue;                       // 该链本程序不支持，跳过
                var def = ChainCatalog.Get(chainKey);
                if (def == null || !def.IsEvm) continue;              // 一期只处理 EVM 链
                if (string.IsNullOrWhiteSpace(link.Contract)) continue;

                list.Add(new TokenContract
                {
                    Symbol = symbol,
                    ChainKey = chainKey,
                    Address = link.Contract.ToLowerInvariant(),
                });
            }

            if (list.Count == 0)
            {
                // 三种情况必须分开说：否则"接口请求失败"会被当成"原生币"，排查方向直接跑偏
                var reason = !string.IsNullOrEmpty(q.Error) ? q.Error
                    : q.IsNativeCoin ? "原生币，链上无代币合约"
                    : q.Links.Count > 0 ? "该币只在非 EVM 链上（如 Solana / Harmony），暂不支持"
                    : "未找到可监控的链上合约";
                Log($"{symbol} {reason}");
                OnSymbolSkipped?.Invoke(symbol, reason);
                return;
            }

            // 代币精度必须从链上取：USDT/USDC 等是 6 位，默认 18 会把金额算小 10^12 倍，
            // 结果全部低于阈值被丢掉（现象是"一直在收数据但永远没有大额"）。
            await Task.WhenAll(list.Select(async c =>
            {
                try
                {
                    var def = ChainCatalog.Get(c.ChainKey);
                    if (def == null) return;
                    var hex = await RpcChainAsync(def, "eth_call",
                        new object[] { new { to = c.Address, data = "0x313ce567" }, "latest" });
                    if (string.IsNullOrEmpty(hex) || !hex.StartsWith("0x") || hex.Length <= 2) return;
                    var big = BigInteger.Parse("0" + hex.Substring(2), System.Globalization.NumberStyles.HexNumber);
                    if (big >= 1 && big <= 36) c.Decimals = (int)big;
                }
                catch { }
            }));

            lock (_lock)
            {
                _symbolContracts[symbol] = list;
                foreach (var c in list) _contractToSymbol[c.Address] = symbol;
            }

            Log($"{symbol} 解析到 {list.Count} 个合约：{string.Join("、", list.Select(c => $"{c.ChainDisplay}(精度{c.Decimals})"))}");

            // 逐链建立连接并订阅
            foreach (var grp in list.GroupBy(c => c.ChainKey))
                await EnsureChainAsync(grp.Key, grp.ToList());

            OnSymbolReady?.Invoke(symbol, list.Count);

            // 从本地库恢复最近的大额明细（重启软件后窗口里仍能看到历史）
            RestoreHistoryFromDb(symbol);

            // 再往前的历史用 HTTP 回溯补一段（后台、串行、攒够就停）
            _ = Task.Run(() => BackfillAsync(symbol, list));
        }
        catch (Exception ex)
        {
            Log($"{symbol} 解析失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 读取程序目录的 chain_overrides.json：{"交易所符号": "CoinGecko coin id"}。
    /// 用于同名币消歧，例如 {"ONE": "harmony"}。
    /// </summary>
    private static Dictionary<string, string> LoadOverrides()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // 优先程序目录的 chain_overrides.json（可替换），没有就用 exe 内嵌的那份
            var json = AppResources.ReadText("chain_overrides.json");
            if (string.IsNullOrEmpty(json)) return map;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var key = p.Name.Trim();
                if (key.StartsWith("_")) continue;   // 下划线开头视为注释，忽略
                var v = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
                if (string.IsNullOrWhiteSpace(v)) continue;
                map[key.ToUpperInvariant()] = v!.Trim();
            }
        }
        catch { }
        return map;
    }

    public void RemoveSymbol(string symbol)
    {
        symbol = symbol.ToUpperInvariant().Trim();
        List<TokenContract>? removes;
        lock (_lock)
        {
            if (!_symbolContracts.Remove(symbol, out removes)) return;
            _states.Remove(symbol);
            _prices.Remove(symbol);
            if (removes != null)
                foreach (var c in removes) _contractToSymbol.Remove(c.Address);
        }
        if (removes == null) return;

        foreach (var grp in removes.GroupBy(c => c.ChainKey))
        {
            ChainWsConnection? conn;
            lock (_lock) _conns.TryGetValue(grp.Key, out conn);
            if (conn == null) continue;
            foreach (var c in grp) conn.RemoveContract(c.Address);
            UpdateChainStatus(grp.Key);
        }
        Log($"已移除 {symbol} 的链上监控");
    }

    private async Task EnsureChainAsync(string chainKey, List<TokenContract> contracts)
    {
        var def = ChainCatalog.Get(chainKey);
        if (def == null) return;

        // 该链没有可用的免费 WSS 端点：只登记状态，不建立连接（否则会无限重连刷日志）
        if (def.NoSubscribe)
        {
            lock (_lock)
            {
                if (!_statuses.TryGetValue(chainKey, out var st0))
                {
                    st0 = new ChainConnectionStatus(chainKey) { State = "仅识别" };
                    _statuses[chainKey] = st0;
                    Log($"{def.Display} 无可用订阅端点，只做地址识别（不订阅）");
                }
                st0.ContractCount += contracts.Count;
            }
            OnStatusChanged?.Invoke();
            return;
        }

        ChainWsConnection? conn;
        lock (_lock)
        {
            if (!_conns.TryGetValue(chainKey, out conn))
            {
                conn = new ChainWsConnection(chainKey, def.WssUrl, _proxy);
                conn.OnTransferRaw += HandleRawTransfer;
                conn.OnLog += m => Log(m);
                conn.OnStateChanged += _ => UpdateChainStatus(chainKey);
                _conns[chainKey] = conn;
                _statuses[chainKey] = new ChainConnectionStatus(chainKey) { State = "连接中" };
                Log($"准备连接 {def.Display}：{def.WssUrl}");
            }
        }

        foreach (var c in contracts) conn.AddContract(c.Address);
        UpdateChainStatus(chainKey);

        if (!conn.Started)
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => conn.RunAsync(ct), ct);
        }
        await Task.CompletedTask;
    }

    private void UpdateChainStatus(string chainKey)
    {
        lock (_lock)
        {
            if (!_statuses.TryGetValue(chainKey, out var st)) return;
            if (_conns.TryGetValue(chainKey, out var conn)) st.State = conn.State;

            var syms = new HashSet<string>();
            var cnt = 0;
            if (_symbolContracts != null)
            {
                foreach (var kv in _symbolContracts)
                    foreach (var c in kv.Value)
                        if (c.ChainKey == chainKey) { syms.Add(kv.Key); cnt++; }
            }
            st.ContractCount = cnt;
            st.MonitoredSymbols = string.Join(" · ", syms);
        }
        OnStatusChanged?.Invoke();
    }

    // ==================== 事件处理 ====================

    private void HandleRawTransfer(string chainKey, string contract, string from, string to, BigInteger rawValue, ulong block)
    {
        string symbol;
        lock (_lock)
        {
            if (!_contractToSymbol.TryGetValue(contract, out symbol!)) return;
        }

        // 不论金额大小都计数：用于向界面证明"链路确实在收数据"（每秒最多推一次，避免刷爆 UI 线程）
        bool tick;
        int total;
        lock (_lock)
        {
            _rawCounts.TryGetValue(symbol, out var prev);
            total = prev + 1;
            _rawCounts[symbol] = total;
            var nowUtc = DateTime.UtcNow;
            tick = !_rawTickAt.TryGetValue(symbol, out var lastAt) || (nowUtc - lastAt).TotalSeconds >= 1;
            if (tick) _rawTickAt[symbol] = nowUtc;
        }
        if (tick) OnRawCountChanged?.Invoke(symbol, total);

        EmitEvent(chainKey, contract, from, to, rawValue, block, false);
    }

    /// <summary>
    /// 把一条原始 Transfer 变成界面事件：阈值过滤 → 地址打标 → 汇总 → 落库。
    /// 返回事件本身（未保留则返回 null），回溯时据此统计保留条数。
    /// backfill=true 时不计入"已收 N 笔"（那是实时链路的存活证明），时刻用估算值。
    /// </summary>
    private ChainTransferEvent? EmitEvent(string chainKey, string contract, string from, string to,
                                         BigInteger rawValue, ulong block, bool backfill, DateTime? estTime = null)
    {
        string symbol;
        lock (_lock)
        {
            if (!_contractToSymbol.TryGetValue(contract, out symbol!)) return null;
        }

        decimal price;
        int decimals;
        lock (_lock)
        {
            _prices.TryGetValue(symbol, out price);
            decimals = _symbolContracts.TryGetValue(symbol, out var l)
                ? (l.FirstOrDefault(c => c.Address == contract)?.Decimals ?? 18) : 18;
        }

        // 0 值转账要单独挡掉：部分代币会发 value=0 的 Transfer，算出来 usd 正好是 0，
        // 会从"usd > 0 且小于阈值"这个判断里漏过去，界面上多出一行 $0。
        if (rawValue <= 0) return null;

        decimal amount = (decimal)rawValue / Pow10(decimals);
        decimal usd = amount * price;

        // 先按"最低可能门槛"粗筛：价格未知、金额过小的一律丢弃（否则会以 $0 混进流水）。
        // 散户充值用更低的门槛 —— 充值地址是每用户一对（ETH 上两万多个），
        // 单笔金额远小于热钱包/归集动作，用同一个门槛这一档会永远是空的。
        var coarse = Math.Max(1_000m, BigThresholdUsd / 10m);
        if (price <= 0 || usd <= 0 || usd < coarse) return null;

        // 地址身份：先查内置表/缓存（零请求）；**两端都认不出时同步补查一次**。
        // 这里必须同步 —— 原来只在事后 Task.Run 补查，赶不上当前这一笔，
        // 导致任何地址的**第一笔必然判成「未知」**，分类跟着落空（归集/跨所/做市全空）。
        // 大额事件一天只有几笔，为标对多等一两秒是值得的（2026-09-30 修）。
        var fromRec = PeekAddress(chainKey, from);
        var toRec = PeekAddress(chainKey, to);
        if (NeedsIdentify(fromRec)) fromRec = IdentifyBlocking(chainKey, from, fromRec);
        if (NeedsIdentify(toRec)) toRec = IdentifyBlocking(chainKey, to, toRec);

        var dir = DecideDirection(fromRec, toRec);
        var category = ClassifyTransfer(fromRec, toRec);

        // 精筛：散户充值仍走低门槛，其余用配置的大额线
        var threshold = category == TransferCategory.Deposit ? coarse : BigThresholdUsd;
        if (usd < threshold) return null;

        var ev = new ChainTransferEvent
        {
            Time = estTime ?? DateTime.Now,
            Symbol = symbol,
            ChainKey = chainKey,
            From = from,
            To = to,
            Amount = amount,
            UsdValue = usd,
            Direction = dir,
            Category = category,
            FromLabel = fromRec.Text,
            ToLabel = toRec.Text,
            BlockNumber = block,
            IsBackfill = backfill,
        };

        lock (_lock)
        {
            if (_states.TryGetValue(symbol, out var s)) s.Apply(ev, BigThresholdUsd, _config.ChainHotOnly);
            if (_statuses.TryGetValue(chainKey, out var st)) st.TodayEvents++;
            // 留一份历史，供后打开的窗口回放
            _history.Insert(0, ev);
            if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
        }
        OnTransfer?.Invoke(ev);
        OnStatusChanged?.Invoke();
        if (!backfill) PersistEvent(ev);   // 回溯的攒够了批量写，避免几百次单独连接

        // 后台补查身份，供后续同一地址的事件使用
        _ = Task.Run(async () =>
        {
            try
            {
                await IdentifyAsync(chainKey, from);
                await IdentifyAsync(chainKey, to);
            }
            catch { }
        });
        return ev;
    }

    // ==================== 落库 / 回溯 ====================

    private DatabaseService? _db;
    private DatabaseService? Db
    {
        get
        {
            if (_db != null) return _db;
            try { _db = new DatabaseService(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fundingrate.db")); }
            catch { }
            return _db;
        }
    }

    private void PersistEvent(ChainTransferEvent e)
    {
        _ = Task.Run(() => { try { Db?.SaveChainEvent(e); } catch { } });
    }

    /// <summary>把库里存过的大额明细读回内存历史（窗口打开时即可见，不用等新事件）</summary>
    private void RestoreHistoryFromDb(string symbol)
    {
        try
        {
            var old = Db?.QueryChainEvents(symbol, MaxHistory);
            if (old == null || old.Count == 0) return;
            // 落库时标签表可能还没收录这些地址（写死成兜底词「交易所」）——
            // 用当前表刷一遍真名，零请求、只补不覆盖。
            foreach (var e in old) RelabelFromTable(e);
            lock (_lock)
            {
                foreach (var e in old) _history.Add(e);
                _history.Sort((a, b) => b.Time.CompareTo(a.Time));   // 新的在前，与实时插入一致
                if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);

                // ⚠️ 恢复的历史必须**回放给统计**。只塞进 _history 的话，重启后现象是：
                // 窗口流水区有数据、但窗口卡片的净额/笔数、首页坑位的链上栏全是 0
                // （两处都只靠 Apply / OnTransfer 累加）。2026-09-30 修。
                foreach (var e in old)
                {
                    if (_states.TryGetValue(symbol, out var s)) s.Apply(e, BigThresholdUsd, _config.ChainHotOnly);
                    if (_statuses.TryGetValue(e.ChainKey, out var st)) st.TodayEvents++;
                }
            }
            // 首页坑位的累加挂在 OnTransfer 订阅里（内部会 Dispatcher 回 UI 线程），放在锁外调用
            foreach (var e in old) OnTransfer?.Invoke(e);

            Log($"{symbol} 从本地库恢复 {old.Count} 条大额明细（已回放统计）");
        }
        catch { }
    }

    /// <summary>
    /// 用**当前**标签表（含跨链回退）刷新一条旧记录的品牌，**只补不覆盖**。
    ///
    /// 为什么需要：库里存的是落库那一刻的判定结果。那时标签表若还没收录该地址，
    /// 就写死了兜底词「交易所」（或"未知"），此后一直显示"流出交易所"。
    /// 但地址本身没变、表更新过之后就能认出它是币安 —— 打开窗口时就该显示真名。
    /// 纯内存查表、零请求；查不到就原样保留，绝不会把已经认对的结果改差。
    /// （库里那条不动，下次恢复会再刷一遍，结果一致。）
    /// </summary>
    private static void RelabelFromTable(ChainTransferEvent e)
    {
        e.FromLabel = BetterLabel(e.ChainKey, e.From, e.FromLabel);
        e.ToLabel = BetterLabel(e.ChainKey, e.To, e.ToLabel);
    }

    /// <summary>表里认得出品牌就用它，认不出保留原值（原值可能已是"币安"这类有效结果）</summary>
    private static string BetterLabel(string chainKey, string address, string current)
    {
        if (TryBrandOf(chainKey, address, out var b, out _, out _)) return b;
        if (TryBrandCrossChain(chainKey, address, out var cb, out _)) return cb;
        return current;
    }

    /// <summary>回溯串行闸：一次只补一个币，同时加 3 个币也不会打爆免费节点</summary>
    private readonly SemaphoreSlim _backfillGate = new(1, 1);

    /// <summary>
    /// 补数据：币**加入坑位**那一刻（以及每次重启后重新纳管）就把最近的历史大额明细补进本地库，
    /// 之后由 WSS 实时订阅接着采，不会断档。
    ///
    /// **增量**：先查本地库里这个币这条链已存到哪个块，只补「那个块 → 最新块」。
    /// 软件常驻时缺口往往只有几十块，几片就补完 —— 请求量极小，也不容易撞限流。
    /// （原来每次无脑拉满 24 小时，既不必要、又容易触发 403。）
    ///
    /// **窗口上限 24 小时**：公共免费节点只保留约 1 天历史日志（实测 publicnode 距
    /// 10,000 块即返 403、距 7 天一律 403），再往前拉也拿不到，不必浪费请求。
    ///
    /// **限流保护**：片间 600ms；某条链连续 3 片拿不到就**停手**，留给下次再补；
    /// 单片被节点以「结果超过 20000 条」拒绝时，自动把片拆小一半重试。
    /// </summary>
    private async Task BackfillAsync(string symbol, List<TokenContract> list)
    {
        var hours = _config.ChainBackfillHours;
        var maxKeep = Math.Max(20, _config.ChainBackfillMax);
        if (hours <= 0) return;

        await _backfillGate.WaitAsync();
        try
        {
            var t0 = DateTime.Now;
            int scanned = 0, kept = 0;
            var pending = new List<ChainTransferEvent>();

            foreach (var c in list)
            {
                if (kept >= maxKeep) break;
                var def = ChainCatalog.Get(c.ChainKey);
                if (def == null || def.ChainId <= 0) continue;

                var latest = ParseHexULong(await RpcRawChainAsync(def, "eth_blockNumber", Array.Empty<object>()));
                if (latest == 0) { Log($"{symbol} {def.Display} 补数据跳过：取不到最新块"); continue; }

                double blkSec = def.BlockSeconds > 0 ? def.BlockSeconds : 12;
                ulong window = (ulong)Math.Max(1, hours * 3600 / blkSec);
                ulong floorBlk = latest > window ? latest - window : 1;   // 再往前节点也不给

                // 增量：库里有就接着往下补；没有（首次纳管）就补满窗口
                var last = Db?.GetLastChainBlock(symbol, c.ChainKey) ?? 0UL;
                ulong start = (last > 0 && last < latest) ? last + 1 : floorBlk;
                if (start < floorBlk) start = floorBlk;
                if (start > latest)
                {
                    Log($"{symbol} {def.Display} 已是最新（块 {last}），无需补");
                    continue;
                }

                int chunk = 800;              // 单次请求的块跨度；公共节点实测这个量稳
                int shards = 0, retries = 0, miss = 0;
                ulong reached = 0;            // 实际补到的最旧块（写进日志，让缺口看得见）
                ulong to = latest;

                while (to >= start && to > 0 && kept < maxKeep)
                {
                    ulong from = to > (ulong)chunk ? to - (ulong)chunk + 1 : 1;
                    if (from < start) from = start;

                    var raw = await RpcRawChainAsync(def, "eth_getLogs", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["fromBlock"] = "0x" + from.ToString("x"),
                            ["toBlock"]   = "0x" + to.ToString("x"),
                            ["address"]   = c.Address,
                            ["topics"]    = new[] { TransferTopic },
                        }
                    });

                    if (raw == null)
                    {
                        // 拿不到这一段：可能是节点限流/403，也可能是这一片结果超过 20000 条上限
                        if (chunk > 100 && retries < 3)
                        {
                            chunk = Math.Max(100, chunk / 2);   // 拆小一半，同一段再试
                            retries++;
                            continue;
                        }
                        miss++;
                        if (miss >= 3) break;                   // 连续拿不到 → 停手，留给下次
                        if (from <= start) break;
                        to = from - 1;
                        retries = 0;
                        await Task.Delay(600);
                        continue;
                    }

                    miss = 0; retries = 0; shards++; reached = from;

                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var lg in doc.RootElement.EnumerateArray())
                            {
                                if (!lg.TryGetProperty("topics", out var tp) || tp.GetArrayLength() != 3) continue;
                                var data = lg.TryGetProperty("data", out var de) ? de.GetString() : null;
                                if (string.IsNullOrEmpty(data) || data == "0x") continue;
                                var f = TopicToAddress(tp[1].GetString());
                                var t = TopicToAddress(tp[2].GetString());
                                if (f.Length == 0 || t.Length == 0) continue;
                                ulong blk = lg.TryGetProperty("blockNumber", out var bn) ? ParseHexULong(bn.GetString()) : 0;
                                scanned++;
                                // getLogs 不带时间戳，按出块速度估算（界面上会标'·补'）
                                var est = DateTime.Now - TimeSpan.FromSeconds((latest - blk) * blkSec);
                                var ev = EmitEvent(c.ChainKey, c.Address, f, t,
                                                   ParseBigIntegerHex(data), blk, true, est);
                                if (ev != null) { pending.Add(ev); kept++; }
                                if (kept >= maxKeep) break;
                            }
                        }
                    }
                    catch { }

                    if (from <= start) break;
                    to = from - 1;
                    await Task.Delay(600);   // 免费节点有限流：片间留足间隔
                }

                var covered = reached > 0
                    ? $"补到块 {reached}（约 {(latest - reached) * blkSec / 3600.0:0.#} 小时前）"
                    : "本段无数据";
                Log($"{symbol} {def.Display} 补数据：{shards} 片 / 保留 {kept} 条 / 失败 {miss} 次 · {covered}"
                    + (miss >= 3 ? "（节点拒绝，已停手，下次继续）" : ""));
            }

            if (pending.Count > 0) { try { Db?.SaveChainEvents(pending); } catch { } }
            Log($"{symbol} 补数据完成：扫描 {scanned} 条、保留 {kept} 条、耗时 {(DateTime.Now - t0).TotalSeconds:0} 秒");
        }
        catch (Exception ex)
        {
            Log($"{symbol} 补数据失败：{ex.GetType().Name} {ex.Message}");
        }
        finally { _backfillGate.Release(); }
    }

    /// <summary>只读：内置交易所表优先，其次缓存；全程不做网络请求</summary>
    private AddressRecord PeekAddress(string chainKey, string address)
    {
        if (TryBrandOf(chainKey, address, out var brand, out var isHot, out var isDep))
            return new AddressRecord
            {
                Kind = AddressKind.ExchangeWallet,
                Brand = brand,
                IsHot = isHot,
                IsDeposit = isDep,
            };

        if (_knownLabels.TryGetValue(address, out var known))
            return new AddressRecord { Kind = known };

        lock (_lock)
        {
            if (_addrCache.TryGetValue(address, out var hit)) return CrossChainFill(chainKey, address, hit);
        }
        return new AddressRecord();
    }

    /// <summary>
    /// 给缓存里「已认出是交易所、但没品牌」的记录补一个跨链品牌。
    /// 只有 nonce 启发式判出来的 ExchangeChannel 会走到这里 ——
    /// 它已经过了 getCode、确认是非合约的 EOA，跨链复用最安全。
    /// 纯内存查表、零请求；只是返回一份补好品牌的新记录，原缓存不动
    /// （新旧记录 Kind 相同，不会因为"身份变了"而产生幽灵行）。
    /// </summary>
    private static AddressRecord CrossChainFill(string chainKey, string address, AddressRecord rec)
    {
        if (rec.Kind != AddressKind.ExchangeChannel || !string.IsNullOrEmpty(rec.Brand)) return rec;
        if (!TryBrandCrossChain(chainKey, address, out var brand, out _)) return rec;
        return new AddressRecord
        {
            Kind = rec.Kind,
            Nonce = rec.Nonce,
            Brand = brand,
            IsHot = rec.IsHot,
            IsDeposit = rec.IsDeposit,
        };
    }

    /// <summary>内置表与缓存都没给出结论时才需要去查（有 Kind 或 Brand 就算认出来了）。</summary>
    private static bool NeedsIdentify(AddressRecord r)
        => r.Kind == AddressKind.Unknown && string.IsNullOrEmpty(r.Brand);

    /// <summary>
    /// 同步补查一次地址身份，带超时。只对"内置表 + 缓存都认不出"的地址调用 ——
    /// 目的是让**第一笔大额事件就能标对归属**，而不是等下一笔才补上。
    /// 超时或查询失败时返回原记录，不阻塞过久。
    /// </summary>
    private AddressRecord IdentifyBlocking(string chainKey, string address, AddressRecord fallback)
    {
        try
        {
            var task = IdentifyAsync(chainKey, address);
            if (!task.Wait(TimeSpan.FromSeconds(3))) return fallback;
            var rec = task.Result;
            return NeedsIdentify(rec) ? fallback : rec;
        }
        catch { return fallback; }
    }

    private static TransferDirection DecideDirection(AddressRecord from, AddressRecord to)
    {
        bool fEx = from.IsExchange, tEx = to.IsExchange;
        if (fEx && tEx) return TransferDirection.ExchangeInternal;
        if (tEx) return TransferDirection.IntoExchange;
        if (fEx) return TransferDirection.OutOfExchange;
        if (to.Kind == AddressKind.Pool || from.Kind == AddressKind.Pool) return TransferDirection.PoolInteraction;
        return TransferDirection.Normal;
    }

    /// <summary>
    /// 资金流分类 —— 决定"这笔到底重不重要"。
    /// 核心区分：交易所给每个用户开的**充值地址**只会带来散户噪音，
    /// 而**热钱包/归集**才代表交易所自己的动作。
    /// </summary>
    private static TransferCategory ClassifyTransfer(AddressRecord from, AddressRecord to)
    {
        bool fEx = from.IsExchange, tEx = to.IsExchange;
        bool fMm = from.Kind == AddressKind.MarketMaker;
        bool tMm = to.Kind == AddressKind.MarketMaker;

        // 两端都是交易所：同一家 = 归集（内部调拨，最强信号）；不同家 = 跨所调拨
        if (fEx && tEx)
        {
            if (!string.IsNullOrEmpty(from.Brand) && from.Brand == to.Brand)
                return TransferCategory.Aggregation;
            return TransferCategory.CrossExchange;
        }

        // 做市商 ↔ 交易所：做市商的货搬进交易所（备货/准备卖）或交易所提给做市商（供货）。
        // 单列一类，不并进热钱包口径 —— 它不是交易所自己的动作，是第三方在调库存。
        if (fMm && tEx) return TransferCategory.MarketMakerAction;
        if (fEx && tMm) return TransferCategory.MarketMakerAction;

        if (tEx)
        {
            // 打进"每用户充值地址" = 有人往自己账户充币，散户噪音
            if (to.IsDeposit && !to.IsHot) return TransferCategory.Deposit;
            return TransferCategory.HotIn;
        }

        if (fEx)
        {
            // 从充值地址发出：是交易所把用户充的币扫进热钱包，属于内部归集转出，不是提币
            if (from.IsDeposit && !from.IsHot) return TransferCategory.Deposit;
            return TransferCategory.HotOut;
        }

        return TransferCategory.Unknown;
    }

    private static decimal Pow10(int n)
    {
        decimal v = 1m;
        for (int i = 0; i < n; i++) v *= 10m;
        return v;
    }

    // ==================== 地址身份识别 ====================

    private sealed class AddressRecord
    {
        public AddressKind Kind { get; init; } = AddressKind.Unknown;
        public long Nonce { get; init; }
        /// <summary>已知的交易所归属（如"币安"）；未知时为空串</summary>
        public string Brand { get; init; } = "";
        /// <summary>交易所热钱包：代表交易所自身动作，计入主指标</summary>
        public bool IsHot { get; init; }
        /// <summary>交易所的每用户充值地址：散户噪音，不计入主指标</summary>
        public bool IsDeposit { get; init; }
        public string Text => !string.IsNullOrEmpty(Brand) ? Brand : Kind switch
        {
            AddressKind.ExchangeChannel => "交易所",
            AddressKind.ExchangeWallet => "交易所",
            AddressKind.MarketMaker => "做市商",
            AddressKind.Contract => "合约",
            AddressKind.Pool => "池子",
            _ => "未知",
        };
        public bool IsExchange => Kind is AddressKind.ExchangeChannel or AddressKind.ExchangeWallet;
    }

    private static readonly Dictionary<string, AddressKind> _knownLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        // 内置标签库（可后续补充）。示例：BNB Chain 上已知的交易所热钱包。
        { "0x0d0707963952f2fba59dd06f2b425ace40b492fe", AddressKind.ExchangeChannel },
    };

    private readonly Dictionary<string, DateTime> _identifyCooldown = new();

    private async Task<AddressRecord> IdentifyAsync(string chainKey, string address)
    {
        lock (_lock)
        {
            if (_addrCache.TryGetValue(address, out var hit)) return hit;
        }

        // 免费公共节点有限流，同一地址短时间内不重复查
        lock (_lock)
        {
            if (_identifyCooldown.TryGetValue(address, out var t) && (DateTime.Now - t).TotalMinutes < 10)
                return _addrCache.TryGetValue(address, out var c) ? c : new AddressRecord();
        }

        AddressRecord rec;
        try
        {
            rec = await IdentifyCoreAsync(chainKey, address);
        }
        catch
        {
            // 查询失败（限流 / 超时）：**不写缓存、不记冷却**，下次还能重试。
            // 原来失败也缓存并锁 10 分钟 —— 一次限流就让这个地址 10 分钟内固定显示「未知」。
            return new AddressRecord();
        }

        lock (_lock)
        {
            // 上限保护：这两个字典是唯一会随地址数量无限增长的结构（按地址做 key）。
            // 满了淘汰最早的一批 —— 原来整体 Clear()，会让**所有已识别地址一起失忆**，
            // 之后每个地址的第一笔又都变回「未知」。
            if (_addrCache.Count >= 20000)
            {
                foreach (var k in _addrCache.Keys.Take(_addrCache.Count / 4).ToList())
                {
                    _addrCache.Remove(k);
                    _identifyCooldown.Remove(k);
                }
            }
            _addrCache[address] = rec;
            _identifyCooldown[address] = DateTime.Now;
        }
        return rec;
    }

    private async Task<AddressRecord> IdentifyCoreAsync(string chainKey, string address)
    {
        // 1) 内置交易所表优先：零请求、离线可用
        if (TryBrandOf(chainKey, address, out var brand, out var isHot, out var isDep))
            return new AddressRecord
            {
                Kind = AddressKind.ExchangeWallet,
                Brand = brand,
                IsHot = isHot,
                IsDeposit = isDep,
            };

        if (_knownLabels.TryGetValue(address, out var known))
            return new AddressRecord { Kind = known };

        var def = ChainCatalog.Get(chainKey);
        if (def == null) return new AddressRecord();

        // 注意：这里**不再吞异常**。拿不到响应（限流/超时）必须让调用方知道，
        // 否则会被误当成"这是个普通地址"缓存起来，10 分钟内都不会再查。
        var code = await RpcChainAsync(def, "eth_getCode", new object[] { address, "latest" });
        if (code == null) throw new TimeoutException("getCode 无响应");

        if (!string.IsNullOrEmpty(code) && code != "0x" && code != "0x0")
            return new AddressRecord { Kind = AddressKind.Contract };

        // 既然确认是非合约 EOA 了，再给跨链标签一次机会：本链桶没收录、
        // 但别的链（数据源把地址归到了那条链）已把它标成交易所的地址。
        // 放在 getCode **之后**，正是为了排除 CREATE2 造成的"跨链同址、不同主体"。
        // 币安在 BASE 的主力热钱包 0x3304…566a 就是这一类（AVAX 桶有「币安」、BASE 桶没有）。
        if (TryBrandCrossChain(chainKey, address, out var xBrand, out var xHot))
            return new AddressRecord { Kind = AddressKind.ExchangeWallet, Brand = xBrand, IsHot = xHot };

        var nonceHex = await RpcChainAsync(def, "eth_getTransactionCount", new object[] { address, "latest" });
        if (nonceHex == null) throw new TimeoutException("getTransactionCount 无响应");

        long nonce = 0;
        if (!string.IsNullOrEmpty(nonceHex) && nonceHex.StartsWith("0x"))
            long.TryParse(nonceHex.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out nonce);

        // 实测依据：交易所提币通道的 nonce 可达千万级，普通钱包在万级以下。
        // 品牌未知，但性质等同于热钱包 —— 计入主指标。
        if (nonce >= 500_000) return new AddressRecord { Kind = AddressKind.ExchangeChannel, Nonce = nonce, IsHot = true };
        if (nonce >= 5_000) return new AddressRecord { Kind = AddressKind.MarketMaker, Nonce = nonce };
        return new AddressRecord { Kind = AddressKind.Unknown, Nonce = nonce };
    }

    /// <summary>取 result 的原始 JSON 文本（字符串/数组都能拿）</summary>
    private async Task<string?> RpcRawAsync(string url, string method, object[] parameters)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var body = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method,
                    @params = parameters
                });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(url, content);
                if (!resp.IsSuccessStatusCode) { await Task.Delay(400); continue; }
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("result", out var r) && r.ValueKind != JsonValueKind.Null)
                    return r.GetRawText();
                await Task.Delay(400);
            }
            catch
            {
                await Task.Delay(600);
            }
        }
        return null;
    }

    private async Task<string?> RpcAsync(string url, string method, object[] parameters)
    {
        var raw = await RpcRawAsync(url, method, parameters);
        if (raw == null) return null;
        if (raw.Length >= 2 && raw[0] == '"') return JsonSerializer.Deserialize<string>(raw);
        return raw;
    }

    /// <summary>按链取字符串结果（eth_call / eth_getCode 这类），主端点失败自动切备用</summary>
    private async Task<string?> RpcChainAsync(ChainDef def, string method, object[] parameters)
    {
        var r = await RpcAsync(def.HttpUrl, method, parameters);
        if (r == null && !string.IsNullOrEmpty(def.HttpFallback))
            r = await RpcAsync(def.HttpFallback!, method, parameters);
        return r;
    }

    /// <summary>
    /// 按链发 HTTP RPC（拿原始 JSON 文本，getLogs 返回数组时必须用这个）：
    /// 主端点拿不到结果时自动改走备用端点。
    /// 需要它是因为"同一个节点对不同方法权限不同"—— 例如 ARB 的 publicnode
    /// eth_blockNumber 正常、eth_getLogs 却一律 403（不是限流）。
    /// </summary>
    private async Task<string?> RpcRawChainAsync(ChainDef def, string method, object[] parameters)
    {
        var r = await RpcRawAsync(def.HttpUrl, method, parameters);
        if (r == null && !string.IsNullOrEmpty(def.HttpFallback))
            r = await RpcRawAsync(def.HttpFallback!, method, parameters);
        return r;
    }

    private static ulong ParseHexULong(string? hex)
    {
        var s = (hex ?? "").Trim().Trim('"');
        if (s.StartsWith("0x")) s = s[2..];
        return ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;
    }

    private static BigInteger ParseBigIntegerHex(string hex)
    {
        var h = hex.StartsWith("0x") ? hex[2..] : hex;
        if (h.Length == 0) return BigInteger.Zero;
        var bytes = new byte[h.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(h.Substring((bytes.Length - 1 - i) * 2, 2), 16);
        return new BigInteger(bytes);
    }

    /// <summary>topic(32字节) → 地址（小写 0x + 40 位）</summary>
    private static string TopicToAddress(string? topic32)
    {
        var t = (topic32 ?? "").Trim();
        if (t.StartsWith("0x")) t = t[2..];
        if (t.Length > 40) t = t[^40..];
        return t.Length == 0 ? "" : "0x" + t.PadLeft(40, '0').ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        List<ChainWsConnection> conns;
        lock (_lock) conns = _conns.Values.ToList();
        foreach (var c in conns) c.Dispose();
        _cts?.Dispose();
        _http.Dispose();
    }

    // ==================== 单链 WebSocket 连接 ====================

    /// <summary>一条链一个连接；该链上所有币共享，各自一个 eth_subscribe。</summary>
    private sealed class ChainWsConnection : IDisposable
    {
        private readonly string _chainKey;
        private readonly string _url;
        private readonly IWebProxy? _proxy;
        private readonly HashSet<string> _contracts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _subToContract = new();   // subId -> 合约
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private ClientWebSocket? _ws;
        private int _reqId;
        private bool _disposed;
        private CancellationToken _ct = CancellationToken.None;

        public bool Started { get; private set; }
        public string State { get; private set; } = "未启动";

        public event Action<string, string, string, string, BigInteger, ulong>? OnTransferRaw;
        public event Action<string>? OnLog;
        public event Action<string>? OnStateChanged;

        public ChainWsConnection(string chainKey, string url, IWebProxy? proxy)
        {
            _chainKey = chainKey; _url = url; _proxy = proxy;
        }

        /// <summary>
        /// 登记一个订阅对象。
        /// **关键**：连接已经建立时必须立刻补发 eth_subscribe —— 否则后加入坑位的币
        /// 只会被记进列表、永远收不到数据（要等下一次重连才生效）。
        /// </summary>
        public void AddContract(string contract)
        {
            bool added;
            lock (_contracts) added = _contracts.Add(contract);
            if (!added) return;
            if (State == "正常") _ = Task.Run(() => SubscribeNewAsync(contract));
        }

        public void RemoveContract(string contract) { lock (_contracts) _contracts.Remove(contract); }

        private async Task SubscribeNewAsync(string contract)
        {
            try
            {
                if (_ws?.State != WebSocketState.Open) return;
                await SubscribeAsync(contract, _ct);
                OnLog?.Invoke($"{ChainCatalog.DisplayOf(_chainKey)} 已补订阅新合约 {contract}");
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"{ChainCatalog.DisplayOf(_chainKey)} 补订阅失败：{ex.GetType().Name}（下次重连时会重订）");
            }
        }

        /// <summary>
        /// 连接主循环。失败处理分两段：
        ///  前 5 次 → 指数退避（3/6/12/24/48 秒），状态"重连中"（界面算异常，值得知道）；
        ///  再往后 → 状态"不可用"，每 60 秒静默重试一次，**不再算异常、也不逐条刷日志**。
        /// 这样一条没有免费订阅端点的链（例如 HyperEVM）就不会把日志和状态栏刷成噪音。
        /// </summary>
        public async Task RunAsync(CancellationToken ct)
        {
            Started = true;
            _ct = ct;
            var display = ChainCatalog.DisplayOf(_chainKey);
            int fails = 0;

            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    _ws?.Dispose();
                    _ws = new ClientWebSocket();
                    _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                    // publicnode 前面是 Cloudflare，补一个 User-Agent 更稳
                    try { _ws.Options.SetRequestHeader("User-Agent", "FundingRateMonitor/1.0"); } catch { }
                    if (_proxy != null) _ws.Options.Proxy = _proxy;

                    State = "连接中"; OnStateChanged?.Invoke(State);
                    await _ws.ConnectAsync(new Uri(_url), ct);
                    State = "正常"; OnStateChanged?.Invoke(State);
                    OnLog?.Invoke(fails > 0
                        ? $"{display} 已恢复连接（此前失败 {fails} 次）"
                        : $"{display} 已连接");
                    fails = 0;

                    // 重连后需要把所有合约重新订阅一遍
                    lock (_subToContract) _subToContract.Clear();
                    List<string> cur;
                    lock (_contracts) cur = _contracts.ToList();
                    foreach (var c in cur) await SubscribeAsync(c, ct);

                    await ReceiveLoopAsync(ct);
                    fails++;                       // 服务端正常关闭也算一次失败，走退避
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    fails++;
                    var soft = fails <= 5 ? Math.Min(3 * (1 << (fails - 1)), 48) : 60;
                    State = fails <= 5 ? "重连中" : "不可用";
                    OnStateChanged?.Invoke(State);
                    if (fails <= 5 || fails % 20 == 0)
                    {
                        var inner = ex.InnerException != null ? " / " + ex.InnerException.Message : "";
                        OnLog?.Invoke($"{display} 断开：{ex.GetType().Name} {ex.Message}{inner}，{soft} 秒后重试（连续第 {fails} 次）");
                    }
                    try { await Task.Delay(TimeSpan.FromSeconds(soft), ct); } catch { return; }
                }
            }
        }

        private async Task SubscribeAsync(string contract, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _reqId);
            var msg = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method = "eth_subscribe",
                @params = new object[]
                {
                    "logs",
                    new { address = contract, topics = new[] { TransferTopic } }
                }
            });
            await SendAsync(msg, ct);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[32 * 1024];
            var sb = new StringBuilder();

            while (_ws?.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close) return;

                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;

                var msg = sb.ToString();
                sb.Clear();
                ProcessMessage(msg);
            }
        }

        private int _rawCount;

        private void ProcessMessage(string msg)
        {
            try
            {
                using var doc = JsonDocument.Parse(msg);
                var root = doc.RootElement;
                var display = ChainCatalog.DisplayOf(_chainKey);

                // 1) 订阅响应 {"id":1,"result":"0x..."}
                if (root.TryGetProperty("id", out _) && root.TryGetProperty("result", out var subRes))
                {
                    var subId = subRes.GetString();
                    int cnt;
                    lock (_contracts) cnt = _contracts.Count;
                    OnLog?.Invoke($"{display} 订阅已确认（subId={subId}，本链共 {cnt} 个合约）");
                    if (!string.IsNullOrEmpty(subId))
                    {
                        lock (_subToContract)
                        {
                            List<string> pend;
                            lock (_contracts) pend = _contracts.ToList();
                            foreach (var c in pend)
                                if (!_subToContract.ContainsValue(c)) { _subToContract[subId] = c; break; }
                        }
                    }
                    return;
                }

                // 2) 订阅失败 {"id":1,"error":{...}} —— 之前被静默丢弃
                if (root.TryGetProperty("error", out var err))
                {
                    OnLog?.Invoke($"{display} 订阅请求被拒：{err}");
                    return;
                }

                // 3) 事件推送
                if (!root.TryGetProperty("method", out var m) || m.GetString() != "eth_subscription") return;
                var prm = root.GetProperty("params");
                var log = prm.GetProperty("result");

                if (!log.TryGetProperty("address", out var addrEl)) return;
                var contract = (addrEl.GetString() ?? "").ToLowerInvariant();

                if (!log.TryGetProperty("topics", out var topics) || topics.GetArrayLength() < 3) return;
                // ERC-721 的 Transfer 带第 4 个 topic（tokenId），且 data 为空 —— 只取标准 ERC-20
                if (topics.GetArrayLength() > 3) return;

                var from = "0x" + Truncate(topics[1].GetString() ?? "");
                var to = "0x" + Truncate(topics[2].GetString() ?? "");
                var dataHex = log.TryGetProperty("data", out var d) ? d.GetString() : null;
                if (string.IsNullOrEmpty(dataHex) || dataHex == "0x") return;

                var raw = ParseBigInteger(dataHex);

                ulong block = 0;
                if (log.TryGetProperty("blockNumber", out var bn) && bn.GetString() is string bns && bns.StartsWith("0x"))
                    ulong.TryParse(bns.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out block);

                _rawCount++;
                if (_rawCount == 1 || _rawCount % 100 == 0)
                    OnLog?.Invoke($"{display} 已收到 {_rawCount} 条原始转账事件");

                OnTransferRaw?.Invoke(_chainKey, contract, from, to, raw, block);
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"{ChainCatalog.DisplayOf(_chainKey)} 消息处理异常：{ex.GetType().Name} {ex.Message}");
            }
        }

        private static string Truncate(string topic32)
        {
            var t = topic32.StartsWith("0x") ? topic32[2..] : topic32;
            return t.Length > 40 ? t[^40..] : t.PadLeft(40, '0');
        }

        private static BigInteger ParseBigInteger(string hex)
        {
            var h = hex.StartsWith("0x") ? hex[2..] : hex;
            if (h.Length == 0) return BigInteger.Zero;
            // 大端序 -> 小端字节
            var bytes = new byte[h.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(h.Substring((bytes.Length - 1 - i) * 2, 2), 16);
            return new BigInteger(bytes);
        }

        private async Task SendAsync(string message, CancellationToken ct)
        {
            if (_ws?.State != WebSocketState.Open) return;
            await _sendLock.WaitAsync(ct);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(message);
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            finally { _sendLock.Release(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            State = "未启动";
            try
            {
                if (_ws?.State == WebSocketState.Open)
                    _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(1500);
            }
            catch { }
            _ws?.Dispose();
            _sendLock.Dispose();
        }
    }
}
