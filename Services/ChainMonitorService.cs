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
                var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_labels.json");
                if (System.IO.File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path, Encoding.UTF8));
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
            var p = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_labels.json");
            if (!System.IO.File.Exists(p)) return "地址表缺失";
            var fi = new System.IO.FileInfo(p);
            LabelTableOf(1);   // 触发加载
            int n = 0;
            if (_labelTable != null)
                foreach (var kv in _labelTable)
                    foreach (var bk in kv.Value.Values) n += bk.Count;
            return $"上次 {fi.LastWriteTime:MM-dd HH:mm} · {n:N0} 个地址";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 联网重抓内置地址表（eth-labels 公开源，免密钥），成功则覆写程序目录的 chain_labels.json。
    /// 返回抓到的地址数，0 表示失败。地址表是**快照**，新开的每用户充值地址抓不到，
    /// 但交易所热钱包/归集地址长期固定，所以定期重抓足够。
    /// </summary>
    public async Task<int> RefreshLabelTableAsync()
    {
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
        int total = 0;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FundingRateMonitor/1.0");

        foreach (var def in ChainCatalog.All.Values)
        {
            if (def.ChainId <= 0) continue;
            try
            {
                var json = await http.GetStringAsync($"https://eth-labels.com/accounts?chainId={def.ChainId}");
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                var buckets = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["hot"] = new(StringComparer.OrdinalIgnoreCase),
                    ["dep"] = new(StringComparer.OrdinalIgnoreCase),
                    ["ex"]  = new(StringComparer.OrdinalIgnoreCase),
                };

                foreach (var it in doc.RootElement.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    var addr = (it.TryGetProperty("address", out var a) ? a.GetString() : null)?.ToLowerInvariant();
                    if (addr == null || addr.Length != 42 || !addr.StartsWith("0x")) continue;

                    var tag = it.TryGetProperty("nameTag", out var t) ? (t.GetString() ?? "") : "";
                    var lab = it.TryGetProperty("label", out var l) ? (l.GetString() ?? "") : "";
                    var b = MatchBrand(lab + " " + tag);
                    if (b == null) continue;

                    var bucket = System.Text.RegularExpressions.Regex.IsMatch(tag,
                                     @"\b(hot\s*wallet|hot)\b",
                                     System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "hot"
                               : System.Text.RegularExpressions.Regex.IsMatch(tag,
                                     @"\b(dep|deposit)\b",
                                     System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "dep" : "ex";

                    if (!buckets[bucket].ContainsKey(addr)) buckets[bucket][addr] = b;
                }

                result[def.ChainId.ToString()] = buckets;
                total += buckets["hot"].Count + buckets["dep"].Count + buckets["ex"].Count;
                Log($"地址表 {def.Display}：热钱包 {buckets["hot"].Count} / 充值 {buckets["dep"].Count} / 其他 {buckets["ex"].Count}");
            }
            catch (Exception ex)
            {
                Log($"地址表 {def.Display} 抓取失败：{ex.GetType().Name}");
            }
            try { await Task.Delay(1200); } catch { }
        }

        if (total == 0) return 0;

        try
        {
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_labels.json");
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(result), new UTF8Encoding(false));
            _labelTable = null;              // 下次查表重新加载
            lock (_lock) _addrCache.Clear(); // 旧的身份判定按新表重来
            Log($"地址表已更新，共 {total} 个地址");
        }
        catch { return 0; }
        return total;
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
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chain_overrides.json");
            if (!System.IO.File.Exists(path)) return map;
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path, Encoding.UTF8));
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

        // 关键：地址身份只查内置表/缓存，绝不在展示路径上做网络请求。
        // 否则节点限流时一次 getCode+nonce 要几秒，事件会被卡在打标环节迟迟不显示。
        var fromRec = PeekAddress(chainKey, from);
        var toRec = PeekAddress(chainKey, to);
        var dir = DecideDirection(fromRec, toRec);
        var category = ClassifyTransfer(fromRec, toRec);

        // 价格未知时无法判定金额，一并丢弃（否则也会以 $0 混进流水）。
        // 散户充值用更低的门槛：充值地址是每用户一对（ETH 上两万多个），单笔金额远小于
        // 热钱包/归集的动作 —— 用同一个门槛，这一列会永远是空的。
        var threshold = category == TransferCategory.Deposit
            ? Math.Max(1_000m, BigThresholdUsd / 10m)
            : BigThresholdUsd;
        if (price <= 0 || usd <= 0 || usd < threshold) return null;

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
            lock (_lock)
            {
                foreach (var e in old) _history.Add(e);
                _history.Sort((a, b) => b.Time.CompareTo(a.Time));   // 新的在前，与实时插入一致
                if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            }
            Log($"{symbol} 从本地库恢复 {old.Count} 条大额明细");
        }
        catch { }
    }

    /// <summary>回溯串行闸：一次只补一个币，同时加 3 个币也不会打爆免费节点</summary>
    private readonly SemaphoreSlim _backfillGate = new(1, 1);

    /// <summary>
    /// 加入坑位时回溯最近一段（默认 24 小时，可配）：从最近往回分片拉 eth_getLogs，
    /// **攒够保留条数上限或到时间上限就停** —— 自动适配币的活跃度：
    /// UNI 要拉完十几个小时才攒够 200 条，而 USDC 可能十几分钟就够了（不能按固定时长硬拉）。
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
                if (latest == 0) { Log($"{symbol} {def.Display} 回溯跳过：取不到最新块"); continue; }

                double blkSec = def.BlockSeconds > 0 ? def.BlockSeconds : 12;
                ulong span = (ulong)Math.Max(1, hours * 3600 / blkSec);
                ulong oldest = latest > span ? latest - span : 1;

                const int chunk = 800;   // 单次请求的块跨度；公共节点实测这个量很稳
                int shards = 0;
                ulong to = latest;
                while (to >= oldest && to > 0 && kept < maxKeep && shards < 90)
                {
                    ulong from = to > chunk ? to - chunk : 1;
                    if (from < oldest) from = oldest;
                    shards++;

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

                    if (!string.IsNullOrEmpty(raw))
                    {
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
                    }

                    if (from <= oldest) break;
                    to = from - 1;
                    await Task.Delay(250);   // 免费节点有限流，片间留间隔
                }
                Log($"{symbol} {def.Display} 回溯：请求 {shards} 片，累计保留 {kept} 条");
            }

            if (pending.Count > 0) { try { Db?.SaveChainEvents(pending); } catch { } }
            Log($"{symbol} 回溯完成：扫描 {scanned} 条、保留 {kept} 条、耗时 {(DateTime.Now - t0).TotalSeconds:0} 秒");
        }
        catch (Exception ex)
        {
            Log($"{symbol} 回溯失败：{ex.GetType().Name} {ex.Message}");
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
            if (_addrCache.TryGetValue(address, out var hit)) return hit;
        }
        return new AddressRecord();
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

        var rec = await IdentifyCoreAsync(chainKey, address);
        lock (_lock)
        {
            // 上限保护：这两个字典是唯一会随地址数量无限增长的结构（按地址做 key）。
            // 满了整体清掉重来 —— 身份可以重查，代价只是几次 RPC，好过长期运行内存膨胀。
            if (_addrCache.Count >= 5000)
            {
                _addrCache.Clear();
                _identifyCooldown.Clear();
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

        try
        {
            var code = await RpcChainAsync(def, "eth_getCode", new object[] { address, "latest" });
            if (!string.IsNullOrEmpty(code) && code != "0x" && code != "0x0")
                return new AddressRecord { Kind = AddressKind.Contract };

            var nonceHex = await RpcChainAsync(def, "eth_getTransactionCount", new object[] { address, "latest" });
            long nonce = 0;
            if (!string.IsNullOrEmpty(nonceHex) && nonceHex.StartsWith("0x"))
                long.TryParse(nonceHex.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out nonce);

            // 实测依据：交易所提币通道的 nonce 可达千万级，普通钱包在万级以下。
            // 品牌未知，但性质等同于热钱包 —— 计入主指标。
            if (nonce >= 500_000) return new AddressRecord { Kind = AddressKind.ExchangeChannel, Nonce = nonce, IsHot = true };
            if (nonce >= 5_000) return new AddressRecord { Kind = AddressKind.MarketMaker, Nonce = nonce };
            return new AddressRecord { Kind = AddressKind.Unknown, Nonce = nonce };
        }
        catch
        {
            return new AddressRecord();
        }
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
