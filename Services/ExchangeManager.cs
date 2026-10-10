using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using FundingRateMonitor.Models;
using Timer = System.Timers.Timer;

namespace FundingRateMonitor.Services;

public class ExchangeManager : IDisposable
{
    private readonly AppConfig _config;
    private readonly AlertEngine _alertEngine;
    private readonly ExchangeInfoService _infoService;
    private readonly SharedExchangePoller _sharedPoller;
    private readonly IWebProxy? _proxy;
    private int _maxRows;
    private readonly Dictionary<string, SlotConnections> _connections = new();

    // VPN切换检测
    private readonly Dictionary<string, int> _networkErrorCounts = new();
    private readonly Dictionary<string, DateTime> _lastSuccessTimes = new();
    private readonly object _errorLock = new();
    private readonly Timer _healthTimer;
    private bool _reconnecting;

    // 高频 UI 更新节流：后台线程只记录最新数据，UI 线程每轮合并刷新一次，避免同步 Invoke 阻塞采集线程
    private readonly object _uiLock = new();
    private bool _uiFlushQueued;
    private readonly Dictionary<string, (decimal Rate, decimal? Next, DateTime Time)> _pendingRates = new();
    private readonly Dictionary<string, (decimal Mark, decimal Index)> _pendingPrices = new();
    private readonly Dictionary<string, (int IntervalHours, decimal? Cap)> _pendingInstruments = new();
    private DateTime _lastForceReconnectTime = DateTime.MinValue;

    private Views.RateLimitWindow? _rateLimitWindow;
    private readonly BinanceFundingInfoHub _fundingHub;
    private readonly ChainMonitorService? _chainMonitor;
    private readonly PremiumHistoryStore _premiumHistory = new();
    public ObservableCollection<CoinSlot> Slots { get; } = new();
    public event Action<string>? OnLog;

    /// <summary>溢价历史（纯内存，右键「溢价走势」窗口读它）。币移出坑位即清空，不落库。</summary>
    public PremiumHistoryStore PremiumHistory => _premiumHistory;

    /// <summary>链上监控服务；配置里关闭时为 null</summary>
    public ChainMonitorService? ChainMonitor => _chainMonitor;

    public int BinanceReqPerMin => _connections.Values
        .Select(c => c.Binance?.RequestsPerMinute ?? 0).DefaultIfEmpty(0).Max();
    public int KucoinReqPerMin => _sharedPoller?.KucoinRequestsPerMinute ?? 0;
    public int OkReqPerMin => _sharedPoller?.OkRequestsPerMinute ?? 0;

    public ExchangeManager(AppConfig config, AlertEngine alertEngine, int maxRows = 2000)
    {
        _config = config;
        _alertEngine = alertEngine;
        _infoService = new ExchangeInfoService();
        _maxRows = maxRows;
        if (config.ProxyEnabled && !string.IsNullOrWhiteSpace(config.ProxyAddress))
            _proxy = new WebProxy(config.ProxyAddress);

        // 每10秒检查一次网络健康状态
        _healthTimer = new Timer(10000) { AutoReset = true };
        _healthTimer.Elapsed += (_, _) => CheckHealth();
        _healthTimer.Start();

        // 币安结算周期共享查询：fundingInfo 是全量接口，多币共用一次请求；
        // 任一币的 nextFundingTime 跳变即触发核实，另有 5 分钟兜底
        _fundingHub = new BinanceFundingInfoHub(_proxy);
        _fundingHub.OnInstrumentInfoUpdated += (symbol, interval, cap) => UpdateSlotInstrumentInfo(symbol, "币安", interval, cap);
        _fundingHub.OnLog += m => OnLog?.Invoke(m);

        // OK/KU 共享轮询：多币合并低频请求 + 429 指数退避 + 限流弹窗
        _sharedPoller = new SharedExchangePoller(config, _proxy);
        _sharedPoller.OnRateUpdated += (ex, symbol, rate, next) => HandleRateWithHealth(symbol, ex, rate, next);
        _sharedPoller.OnPriceUpdated += (ex, symbol, mark, index) => UpdateSlotPrice(symbol, ex, mark, index);
        _sharedPoller.OnInstrumentInfoUpdated += (ex, symbol, interval, cap) => UpdateSlotInstrumentInfo(symbol, ex, interval, cap);
        _sharedPoller.OnRateLimited += ShowRateLimitNotice;
        _sharedPoller.OnLog += m => OnLog?.Invoke(m);

        // 链上大额转账监控：跟随坑位币种自动开始，不需要手工维护任何地址
        if (config.ChainMonitorEnabled)
        {
            _chainMonitor = new ChainMonitorService(config, _proxy);
            _chainMonitor.BigThresholdUsd = config.ChainBigThresholdUsd;
            _chainMonitor.OnLog += m => OnLog?.Invoke(m);
            _chainMonitor.OnTransfer += e =>
            {
                // 事件来自 WebSocket 后台线程，回到 UI 线程再写界面绑定属性
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var slot = Slots.FirstOrDefault(s => s.Symbol == e.Symbol);
                        slot?.ApplyChainEvent(e, config.ChainBigThresholdUsd);
                    }
                    catch { }
                }));
            };
            _chainMonitor.Start();
            _chainMonitor.EnsureLabelTableFresh();   // 地址表超 7 天没更新就后台自动拉一次
            _chainMonitor.OnSymbolReady += (sym, count) =>
            {
                // 解析完成：点亮信号栏并清掉"解析中"提示
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var slot = Slots.FirstOrDefault(s => s.Symbol == sym);
                        if (slot != null) { slot.ChainMonitoring = true; slot.ChainNote = ""; }
                    }
                    catch { }
                }));
            };
            // 无法监控（原生币 / CoinGecko 未收录）：信号栏显示原因，而不是整条留白
            _chainMonitor.OnSymbolSkipped += (sym, reason) =>
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var slot = Slots.FirstOrDefault(s => s.Symbol == sym);
                        if (slot != null) { slot.ChainMonitoring = true; slot.ChainNote = reason; }
                    }
                    catch { }
                }));
            };
            // 原始笔数（含未达阈值的）：让你能分辨"这币真的没动静"和"程序没抓到"
            _chainMonitor.OnRawCountChanged += (sym, total) =>
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var slot = Slots.FirstOrDefault(s => s.Symbol == sym);
                        if (slot != null) slot.ChainRawCount = total;
                    }
                    catch { }
                }));
            };
            // 每日 00:00 归零：坑位上的链上计数一起清掉，否则数字会一直累加成"历史累计"
            _chainMonitor.OnDailyReset += () =>
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        foreach (var slot in Slots)
                        {
                            slot.ChainNetFlow = 0;
                            slot.ChainDepositFlow = 0;
                            slot.ChainBigCount = 0;
                            slot.ChainRawCount = 0;
                            slot.ChainEventCount = 0;
                        }
                    }
                    catch { }
                }));
            };
        }
    }

    public void AddSymbol(string symbol)
    {
        symbol = symbol.ToUpperInvariant().Trim();
        if (Slots.Any(s => s.Symbol == symbol)) return;
        if (Slots.Count >= 3) return;

        var slot = new CoinSlot { Symbol = symbol, MaxRows = _maxRows };
        Slots.Add(slot);
        _sharedPoller.AddSymbol(symbol);

        OnLog?.Invoke("检查 " + symbol + " 支持交易所...");
        _ = InitSymbolAsync(symbol, slot);

        // 同步纳入链上监控：解析该币在各链的合约地址并订阅大额转账。
        // 立刻点亮信号栏并显示"解析中…"—— 解析要走 CoinGecko（限流时实测最慢一分多钟），
        // 这期间界面完全空白的话，用户只会以为"加了没反应"。
        if (_chainMonitor != null)
        {
            slot.ChainMonitoring = true;
            slot.ChainNote = "正在解析链上合约…";
            _ = _chainMonitor.AddSymbolAsync(symbol);
        }
    }

    /// <summary>实时更新记录上限：立即对所有坑位生效（含裁剪），后续新增坑位也按新上限</summary>
    public void SetMaxRows(int maxRows)
    {
        _maxRows = Math.Max(1, maxRows);
        foreach (var slot in Slots)
            slot.MaxRows = _maxRows;
    }

    private async Task InitSymbolAsync(string symbol, CoinSlot slot)
    {
        try
        {
            var enabled = new HashSet<string>();
            if (_config.BinanceEnabled) enabled.Add("币安");
            if (_config.BybitEnabled) enabled.Add("BIT");
            if (_config.OkxEnabled) enabled.Add("OK");
            if (_config.KucoinEnabled) enabled.Add("KU");

            var infos = await _infoService.FetchAllAsync(symbol, enabled);

            // 更新结算信息
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                foreach (var info in infos)
                {
                    switch (info.Exchange)
                    {
                        case "币安": slot.BinanceInterval = info.FundingIntervalHours; slot.BinanceCap = info.FundingRateCap ?? 0.75m; break;
                        case "BIT": slot.BybitInterval = info.FundingIntervalHours; slot.BybitCap = info.FundingRateCap ?? 0.75m; break;
                        case "OK": slot.OkxInterval = info.FundingIntervalHours; slot.OkxCap = info.FundingRateCap ?? 1.00m; break;
                        case "KU": slot.KucoinInterval = info.FundingIntervalHours; slot.KucoinCap = info.FundingRateCap ?? 0.75m; break;
                    }
                }
            });

            // 只连接存在的交易所
            var conn = new SlotConnections();
            _connections[symbol] = conn;
            var connected = new List<string>();

            foreach (var info in infos)
            {
                ConnectExchange(symbol, conn, info.Exchange, connected, slot);
            }

            var msg = "已添加 " + symbol;
            if (connected.Count < enabled.Count && connected.Count > 0)
                msg += "（仅 " + string.Join("、", connected) + "）";
            OnLog?.Invoke(msg);
        }
        catch (Exception ex)
        {
            OnLog?.Invoke(symbol + " 初始化失败: " + ex.Message);
        }
    }

    private void ConnectExchange(string symbol, SlotConnections conn, string exchange, List<string> connected, CoinSlot slot)
    {
        switch (exchange)
        {
            case "币安":
                conn.Binance = new BinanceWs(_fundingHub, _proxy);
                conn.Binance.OnLog += m => WrapLog(symbol, m);
                conn.Binance.OnFundingRateUpdated += (s, r, n) =>
                {
                    var t = conn.Binance?.LastServerTime;
                    HandleRateWithHealth(symbol, "币安", r, n, t);
                };
                conn.Binance.OnPriceUpdated += (ex, m, idx) => UpdateSlotPrice(symbol, ex, m, idx);
                // 跳变时本地推断出的周期：立即更新界面（cap 传 null = 不动已有费率上限，等 hub 核实）
                conn.Binance.OnIntervalInferred += (sym, hours) => UpdateSlotInstrumentInfo(sym, "币安", hours, null);
                conn.Binance.Connect(symbol);
                // 交给共享中枢统一查询周期（全量接口，多币共用一次请求）
                _fundingHub.AddSymbol(symbol);
                connected.Add("币安");
                break;
            case "BIT":
                conn.Bybit = new BybitWs(_proxy, _config.BybitSettlementPoll);
                conn.Bybit.CurrentIntervalHours = slot.BybitInterval;
                conn.Bybit.OnLog += m => WrapLog(symbol, m);
                conn.Bybit.OnFundingRateUpdated += (s, r, n) => HandleRateWithHealth(symbol, "BIT", r, n);
                conn.Bybit.OnInstrumentInfoUpdated += (ex, i, c) => UpdateSlotInstrumentInfo(symbol, ex, i, c);
                conn.Bybit.OnPriceUpdated += (ex, m, idx) => UpdateSlotPrice(symbol, ex, m, idx);
                conn.Bybit.Connect(symbol);
                connected.Add("BIT");
                break;
            case "OK":
                conn.Okx = new OkxWs(_proxy, _config.OkxSettlementPoll);
                conn.Okx.CurrentIntervalHours = slot.OkxInterval;
                conn.Okx.OnLog += m => WrapLog(symbol, m);
                conn.Okx.OnFundingRateUpdated += (s, r, n) => HandleRateWithHealth(symbol, "OK", r, n);
                conn.Okx.OnInstrumentInfoUpdated += (ex, i, c) => UpdateSlotInstrumentInfo(symbol, ex, i, c);
                conn.Okx.OnPriceUpdated += (ex, m, idx) => UpdateSlotPrice(symbol, ex, m, idx);
                conn.Okx.Connect(symbol);
                connected.Add("OK");
                break;
            case "KU":
                connected.Add("KU");
                break;
        }
    }

    private void HandleRateWithHealth(string symbol, string exchange, decimal rate, decimal? next, DateTime? dataTime = null)
    {
        // 收到有效数据 = 网络健康
        lock (_errorLock)
        {
            _networkErrorCounts[exchange] = 0;
            _lastSuccessTimes[exchange] = DateTime.Now;
        }
        HandleRate(symbol, exchange, rate, next, dataTime);
    }

    private void WrapLog(string symbol, string message)
    {
        // 检测网络错误日志
        if (message.Contains("✗") || message.Contains("超时") || message.Contains("网络异常") ||
            message.Contains("连接失败") || message.Contains("限流") || message.Contains("远程") ||
            message.Contains("The remote") || message.Contains("SSL") || message.Contains("溢价] 异常"))
        {
            TrackNetworkError(message);
        }
        OnLog?.Invoke(message);
    }

    private void TrackNetworkError(string message)
    {
        lock (_errorLock)
        {
            foreach (var ex in new[] { "币安", "BIT", "OK", "KU" })
            {
                if (message.Contains(ex) || message.Contains("币安") || message.Contains("BIT") ||
                    message.Contains("[OK") || message.Contains("[KU"))
                {
                    if (!_networkErrorCounts.ContainsKey(ex))
                        _networkErrorCounts[ex] = 0;
                    _networkErrorCounts[ex]++;
                    break;
                }
            }
        }
    }

    private void CheckHealth()
    {
        if (_reconnecting) return;
        lock (_errorLock)
        {
            foreach (var kv in _networkErrorCounts.ToList())
            {
                if (kv.Value >= 3)
                {
                    // 检查是否有任何连接成功过
                    if (_lastSuccessTimes.TryGetValue(kv.Key, out var lastOk) &&
                        (DateTime.Now - lastOk).TotalSeconds > 15)
                    {
                        // 60 秒内已触发过全量重连则先压计数，避免网络抖动导致重连风暴
                        if ((DateTime.Now - _lastForceReconnectTime).TotalSeconds < 60)
                        {
                            _networkErrorCounts[kv.Key] = 0;
                            return;
                        }
                        _lastForceReconnectTime = DateTime.Now;
                        OnLog?.Invoke($"[健康检查] {kv.Key} 连续{kv.Value}次失败，触发全量重连...");
                        _networkErrorCounts[kv.Key] = 0;
                        _ = ForceReconnectAllAsync();
                        return;
                    }
                }
            }
        }
    }

    private async Task ForceReconnectAllAsync()
    {
        _reconnecting = true;
        _alertEngine.MarkAllReconnected(); // 重连前标记，首次变动不触发告警
        try
        {
            var symbols = _connections.Keys.ToList();
            OnLog?.Invoke("[重连] 正在释放所有旧连接...");

            foreach (var (_, conn) in _connections)
                conn.Dispose();

            _connections.Clear();
            await Task.Delay(1000);

            OnLog?.Invoke("[重连] 正在重新建立连接（走交易所检查）...");

            // 并行重连每个币，走 ExchangeInfo 检查过滤
            var reconnectTasks = symbols.Select(async sym =>
            {
                var slot = Slots.FirstOrDefault(s => s.Symbol == sym);
                if (slot == null) return;
                await InitSymbolAsync(sym, slot);
            });
            await Task.WhenAll(reconnectTasks);

            OnLog?.Invoke("[重连] 全量重连完成");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke("[重连] 失败: " + ex.Message);
        }
        finally
        {
            _reconnecting = false;
        }
    }

    private void UpdateSlotInstrumentInfo(string symbol, string exchange, int intervalHours, decimal? cap)
    {
        lock (_uiLock)
            _pendingInstruments[$"{symbol}|{exchange}"] = (intervalHours, cap);
        ScheduleUiFlush();
    }

    private void ApplySlotInstrumentInfo(string symbol, string exchange, int intervalHours, decimal? cap)
    {
        // 只接受交易所真实存在的结算间隔（1/2/4/8 小时），其它值一律忽略，防止断线/异常推导污染显示
        if (intervalHours is not (1 or 2 or 4 or 8)) return;
        var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
        if (slot == null) return;

        switch (exchange)
        {
            case "币安":
                if (slot.BinanceInterval != intervalHours)
                {
                    if (slot.BinanceIntervalInit && slot.BinanceCycleChangeNotify) TryNotifySettlementCycleChange(symbol, exchange, slot.BinanceInterval, intervalHours);
                    slot.BinanceInterval = intervalHours;
                }
                slot.BinanceIntervalInit = true;
                if (cap.HasValue && slot.BinanceCap != cap) slot.BinanceCap = cap.Value;
                break;
            case "BIT":
                if (slot.BybitInterval != intervalHours)
                {
                    if (slot.BybitIntervalInit && slot.BybitCycleChangeNotify) TryNotifySettlementCycleChange(symbol, exchange, slot.BybitInterval, intervalHours);
                    slot.BybitInterval = intervalHours;
                }
                slot.BybitIntervalInit = true;
                if (cap.HasValue && slot.BybitCap != cap) slot.BybitCap = cap.Value;
                break;
            case "OK":
                if (slot.OkxInterval != intervalHours)
                {
                    if (slot.OkxIntervalInit && slot.OkxCycleChangeNotify) TryNotifySettlementCycleChange(symbol, exchange, slot.OkxInterval, intervalHours);
                    slot.OkxInterval = intervalHours;
                }
                slot.OkxIntervalInit = true;
                if (cap.HasValue && slot.OkxCap != cap) slot.OkxCap = cap.Value;
                break;
            case "KU":
                if (slot.KucoinInterval != intervalHours)
                {
                    if (slot.KucoinIntervalInit && slot.KucoinCycleChangeNotify) TryNotifySettlementCycleChange(symbol, exchange, slot.KucoinInterval, intervalHours);
                    slot.KucoinInterval = intervalHours;
                }
                slot.KucoinIntervalInit = true;
                if (cap.HasValue && slot.KucoinCap != cap) slot.KucoinCap = cap.Value;
                break;
        }
}

    // 结算周期变化飞书提醒：该币该所已勾选且飞书配置满足才推送（加入坑位确认后的周期为基准，之后变化才提醒）
    private void TryNotifySettlementCycleChange(string symbol, string exchange, int oldInterval, int newInterval)
    {
        if (!_config.FeishuReminderEnabled || string.IsNullOrWhiteSpace(_config.FeishuWebhook)) return;
        var text = $"【结算周期变动】{symbol} {exchange} {oldInterval}h → {newInterval}h";
        FeishuService.Push(_config.FeishuWebhook, _config.FeishuWebhookSecret, text, _config.FeishuReminderInterval);
    }

    private void UpdateSlotPrice(string symbol, string exchange, decimal mark, decimal index)
    {
        // 顺手留一份到共享价格簿：指数成分窗口等可以直接复用，不用各自再发一遍价格请求
        SharedPriceBook.Update(exchange, symbol, mark, index);

        lock (_uiLock)
            _pendingPrices[$"{symbol}|{exchange}"] = (mark, index);
        ScheduleUiFlush();
    }

    public void RemoveSymbol(string symbol)
    {
        symbol = symbol.ToUpperInvariant();
        var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
        if (slot == null) return;
        slot.Clear();
        Slots.Remove(slot);
        _sharedPoller.RemoveSymbol(symbol);
        _fundingHub.RemoveSymbol(symbol);
        _chainMonitor?.RemoveSymbol(symbol);
        _premiumHistory.Remove(symbol);   // 溢价历史跟着币走：移出坑位即清空（老板要求）
        if (_connections.TryGetValue(symbol, out var conn))
        {
            conn.Dispose();
            _connections.Remove(symbol);
        }
        // 清理该币尚未刷新的挂起数据，避免重新添加时被旧数据污染
        lock (_uiLock)
        {
            var prefix = symbol + "|";
            foreach (var k in _pendingRates.Keys.Where(k => k.StartsWith(prefix)).ToList()) _pendingRates.Remove(k);
            foreach (var k in _pendingPrices.Keys.Where(k => k.StartsWith(prefix)).ToList()) _pendingPrices.Remove(k);
            foreach (var k in _pendingInstruments.Keys.Where(k => k.StartsWith(prefix)).ToList()) _pendingInstruments.Remove(k);
        }
    }

    /// <summary>
    /// 数据源开关改了之后**立即重连**现有坑位（2026-10-09 加）。
    ///
    /// 为什么需要它：那四个开关只在 <see cref="InitSymbolAsync"/> 里被读一次（= 往坑位加币那一刻）。
    /// 改完设置如果不重连，已经在坑位里的币会一直连着旧的那几家 —— 看起来就像开关是摆设。
    /// 保存设置时由 SettingsViewModel.OnDataSourceChanged 触发。
    ///
    /// 刻意**不重建 CoinSlot**：币种级的告警声音/阈值存在 slot 上（CoinAlertWindow 能改），
    /// 重建 slot 会把它们弄丢。所以这里只拆连接、保留坑位对象。
    ///
    /// 也刻意**不重跑 InitSymbolAsync**：那一步会重新查结算信息（走网络、限流时能卡很久），
    /// 而开关只决定"连哪几家"，用不着再查一遍。
    ///
    /// 代价：这一两秒内费率暂停更新，随后按新开关重新拉 —— 比"改完必须重启"划算得多。
    /// </summary>
    public void ReapplyDataSources()
    {
        foreach (var slot in Slots.ToList())
        {
            var symbol = slot.Symbol;
            if (!_connections.TryGetValue(symbol, out var conn)) continue;

            // 1) 断掉现有连接（币安/BIT 的 WS、OK 的 WS）。
            //    OK / KU 的 REST 那一路归共享轮询器管，它每轮开始时自己看开关，这里不用动。
            try { conn.Dispose(); } catch { }
            // 币安还挂着一个共享中枢（按币登记），先摘掉，免得重连时重复登记
            try { _fundingHub.RemoveSymbol(symbol); } catch { }

            // 2) 按**新开关**重建
            var fresh = new SlotConnections();
            _connections[symbol] = fresh;

            var connected = new List<string>();
            if (_config.BinanceEnabled) ConnectExchange(symbol, fresh, "币安", connected, slot);
            if (_config.BybitEnabled) ConnectExchange(symbol, fresh, "BIT", connected, slot);
            if (_config.OkxEnabled) ConnectExchange(symbol, fresh, "OK", connected, slot);
            if (_config.KucoinEnabled) connected.Add("KU");

            // 3) 丢掉旧费率显示 —— 被关掉的那家不该继续挂着上一次的数值。
            //    Clear() 只清运行时数据，不碰币种级的告警设置，也不会清结算周期。
            slot.Clear();

            OnLog?.Invoke($"{symbol} 已按新的数据源开关重连（{(connected.Count > 0 ? string.Join("、", connected) : "全部关闭")}）");
        }
    }

    /// <summary>互换两个坑位的位置（数据跟随坑位对象走，连接不断）</summary>
    public void SwapSlots(string symbolA, string symbolB)
    {
        if (string.IsNullOrEmpty(symbolA) || string.IsNullOrEmpty(symbolB) || symbolA == symbolB) return;
        var i = -1;
        var j = -1;
        for (var k = 0; k < Slots.Count; k++)
        {
            if (Slots[k].Symbol == symbolA) i = k;
            if (Slots[k].Symbol == symbolB) j = k;
        }
        if (i < 0 || j < 0) return;
        (Slots[i], Slots[j]) = (Slots[j], Slots[i]);
    }

    public void UpdateMaxRows(int maxRows)
    {
        _maxRows = Math.Max(10, maxRows);
        foreach (var slot in Slots)
            slot.MaxRows = _maxRows;
    }

    private void HandleRate(string symbol, string exchange, decimal rate, decimal? next, DateTime? dataTime = null)
    {
        var capturedTime = dataTime ?? DateTime.Now;
        lock (_uiLock)
            _pendingRates[$"{symbol}|{exchange}"] = (rate, next, capturedTime);
        ScheduleUiFlush();
    }

    private void ScheduleUiFlush()
    {
        lock (_uiLock)
        {
            if (_uiFlushQueued) return;
            _uiFlushQueued = true;
        }
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            lock (_uiLock) _uiFlushQueued = false;
            return;
        }
        app.Dispatcher.BeginInvoke(FlushUi);
    }

    private void FlushUi()
    {
        Dictionary<string, (decimal Rate, decimal? Next, DateTime Time)>? rates;
        Dictionary<string, (decimal Mark, decimal Index)>? prices;
        Dictionary<string, (int IntervalHours, decimal? Cap)>? instruments;
        lock (_uiLock)
        {
            _uiFlushQueued = false;
            rates = _pendingRates.Count > 0 ? new Dictionary<string, (decimal Rate, decimal? Next, DateTime Time)>(_pendingRates) : null;
            prices = _pendingPrices.Count > 0 ? new Dictionary<string, (decimal Mark, decimal Index)>(_pendingPrices) : null;
            instruments = _pendingInstruments.Count > 0 ? new Dictionary<string, (int IntervalHours, decimal? Cap)>(_pendingInstruments) : null;
            _pendingRates.Clear();
            _pendingPrices.Clear();
            _pendingInstruments.Clear();
        }

        // 费率更新 + 告警检查
        if (rates != null)
        {
            foreach (var kv in rates)
            {
                var sep = kv.Key.IndexOf('|');
                var symbol = kv.Key.Substring(0, sep);
                var exchange = kv.Key.Substring(sep + 1);
                var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
                slot?.UpdateRate(exchange, kv.Value.Rate, kv.Value.Next, kv.Value.Time);
                _alertEngine.CheckAndAlert(symbol, exchange, kv.Value.Rate, slot);
            }
        }

        // 标记价/指数价 → 溢价显示 + 溢价阈值检查
        if (prices != null)
        {
            foreach (var kv in prices)
            {
                var sep = kv.Key.IndexOf('|');
                var symbol = kv.Key.Substring(0, sep);
                var exchange = kv.Key.Substring(sep + 1);
                var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
                if (slot == null) continue;
                slot.UpdateMarkIndex(exchange, kv.Value.Mark, kv.Value.Index);
                // 溢价（点差）阈值检查：按界面显示值比较（显示值 = -实际溢价，用户看到什么就按什么设阈值）
                var premium = exchange switch
                {
                    "币安" => slot.BinancePremium,
                    "BIT" => slot.BybitPremium,
                    "OK" => slot.OkxPremium,
                    "KU" => slot.KucoinPremium,
                    _ => (decimal?)null
                };
                if (premium.HasValue)
                {
                    var alertMsg = _alertEngine.CheckPremiumAndAlert(symbol, exchange, -premium.Value, slot, _config.FeishuReminderInterval);
                    if (alertMsg != null) OnLog?.Invoke(alertMsg);
                }
            }

            // 溢价历史采样（纯内存，给右键「溢价走势」窗口用）。
            // 这里是 UI 线程的合并刷新点，天然就是"随时最新"；store 内部自己按 1 秒节流。
            foreach (var sym in prices.Keys
                         .Select(k => k.Substring(0, k.IndexOf('|')))
                         .Distinct())
            {
                var slot = Slots.FirstOrDefault(s => s.Symbol == sym);
                if (slot != null) _premiumHistory.Record(slot);
            }
        }

        // 结算周期/上限更新
        if (instruments != null)
        {
            foreach (var kv in instruments)
            {
                var sep = kv.Key.IndexOf('|');
                var symbol = kv.Key.Substring(0, sep);
                var exchange = kv.Key.Substring(sep + 1);
                ApplySlotInstrumentInfo(symbol, exchange, kv.Value.IntervalHours, kv.Value.Cap);
            }
        }
    }

        
    private void ShowRateLimitNotice(string exchange, bool limited)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            var msg = limited
                ? $"[{exchange}] 限流提醒：HTTP 429 请求过频，已自动降速恢复中"
                : $"[{exchange}] 限流已解除，恢复正常轮询";
            OnLog?.Invoke(msg);
            // 顶替旧弹窗：先关闭上一个限流/恢复窗口，再弹新的，避免堆叠
            if (_rateLimitWindow != null)
            {
                try { _rateLimitWindow.Close(); } catch { }
                _rateLimitWindow = null;
            }
            var win = new Views.RateLimitWindow(exchange, limited);
            _rateLimitWindow = win;
            win.Owner = app.MainWindow;
            win.Closed += (_, _) => _rateLimitWindow = null;
            win.ShowDialog();
        });
    }

    public void Dispose()
    {
        _healthTimer.Stop();
        _healthTimer.Dispose();
        _sharedPoller.Dispose();
        _fundingHub.Dispose();
        _chainMonitor?.Dispose();
        foreach (var (_, conn) in _connections) conn.Dispose();
    }

    private class SlotConnections : IDisposable
    {
        public BinanceWs? Binance;
        public BybitWs? Bybit;
        public OkxWs? Okx;
            
        public void Dispose()
        {
            Binance?.Dispose(); Bybit?.Dispose();
            Okx?.Dispose();
        }
    }
}
