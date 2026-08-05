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
    private readonly IWebProxy? _proxy;
    private int _maxRows;
    private readonly Dictionary<string, SlotConnections> _connections = new();

    // VPN切换检测
    private readonly Dictionary<string, int> _networkErrorCounts = new();
    private readonly Dictionary<string, DateTime> _lastSuccessTimes = new();
    private readonly object _errorLock = new();
    private readonly Timer _healthTimer;
    private bool _reconnecting;

    public ObservableCollection<CoinSlot> Slots { get; } = new();
    public event Action<string>? OnLog;

    public int BinanceReqPerMin => _connections.Values
        .Select(c => c.Binance?.RequestsPerMinute ?? 0).DefaultIfEmpty(0).Max();
    public int KucoinReqPerMin => 0;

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
    }

    public void AddSymbol(string symbol)
    {
        symbol = symbol.ToUpperInvariant().Trim();
        if (Slots.Any(s => s.Symbol == symbol)) return;
        if (Slots.Count >= 5) return;

        var slot = new CoinSlot { Symbol = symbol, MaxRows = _maxRows };
        Slots.Add(slot);

        OnLog?.Invoke("检查 " + symbol + " 支持交易所...");
        _ = InitSymbolAsync(symbol, slot);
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
                conn.Binance = new BinanceWs(_proxy, _config.BinanceSettlementPoll);
                conn.Binance.CurrentIntervalHours = slot.BinanceInterval;
                conn.Binance.OnLog += m => WrapLog(symbol, m);
                conn.Binance.OnFundingRateUpdated += (s, r, n) =>
                {
                    var t = conn.Binance?.LastServerTime;
                    HandleRateWithHealth(symbol, "币安", r, n, t);
                };
                conn.Binance.OnPriceUpdated += (ex, m, idx) => UpdateSlotPrice(symbol, ex, m, idx);
                conn.Binance.Connect(symbol);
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
                conn.Kucoin = new KucoinWs(_proxy, _config.KucoinSettlementPoll, _config.KucoinPremiumPollingInterval, _config.KucoinPollingInterval);
                conn.Kucoin.CurrentIntervalHours = slot.KucoinInterval;
                conn.Kucoin.OnLog += m => WrapLog(symbol, m);
                conn.Kucoin.OnFundingRateUpdated += (s, r, n) => HandleRateWithHealth(symbol, "KU", r, n);
                conn.Kucoin.OnInstrumentInfoUpdated += (ex, i, c) => UpdateSlotInstrumentInfo(symbol, ex, i, c);
                conn.Kucoin.OnPriceUpdated += (ex, m, idx) => UpdateSlotPrice(symbol, ex, m, idx);
                conn.Kucoin.Connect(symbol);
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
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            // 只接受交易所真实存在的结算间隔（1/2/4/8 小时），其它值一律忽略，防止断线/异常推导污染显示
            if (intervalHours is not (1 or 2 or 4 or 8)) return;
            var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
            if (slot == null) return;

            switch (exchange)
            {
                case "币安":
                    if (slot.BinanceInterval != intervalHours) slot.BinanceInterval = intervalHours;
                    if (cap.HasValue && slot.BinanceCap != cap) slot.BinanceCap = cap.Value;
                    break;
                case "BIT":
                    if (slot.BybitInterval != intervalHours) slot.BybitInterval = intervalHours;
                    if (cap.HasValue && slot.BybitCap != cap) slot.BybitCap = cap.Value;
                    break;
                case "OK":
                    if (slot.OkxInterval != intervalHours) slot.OkxInterval = intervalHours;
                    if (cap.HasValue && slot.OkxCap != cap) slot.OkxCap = cap.Value;
                    break;
                case "KU":
                    if (slot.KucoinInterval != intervalHours) slot.KucoinInterval = intervalHours;
                    if (cap.HasValue && slot.KucoinCap != cap) slot.KucoinCap = cap.Value;
                    break;
            }
        });
    }

    private void UpdateSlotPrice(string symbol, string exchange, decimal mark, decimal index)
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
            if (slot == null) return;
            slot.UpdateMarkIndex(exchange, mark, index);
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
        });
    }

    public void RemoveSymbol(string symbol)
    {
        symbol = symbol.ToUpperInvariant();
        var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
        if (slot == null) return;
        slot.Clear();
        Slots.Remove(slot);
        if (_connections.TryGetValue(symbol, out var conn))
        {
            conn.Dispose();
            _connections.Remove(symbol);
        }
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
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            var slot = Slots.FirstOrDefault(s => s.Symbol == symbol);
            slot?.UpdateRate(exchange, rate, next, capturedTime);
            _alertEngine.CheckAndAlert(symbol, exchange, rate, slot);
        });
    }

    public void Dispose()
    {
        _healthTimer.Stop();
        _healthTimer.Dispose();
        foreach (var (_, conn) in _connections) conn.Dispose();
    }

    private class SlotConnections : IDisposable
    {
        public BinanceWs? Binance;
        public BybitWs? Bybit;
        public OkxWs? Okx;
        public KucoinWs? Kucoin;
        public void Dispose()
        {
            Binance?.Dispose(); Bybit?.Dispose();
            Okx?.Dispose(); Kucoin?.Dispose();
        }
    }
}
