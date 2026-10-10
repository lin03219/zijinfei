using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

/// <summary>
/// 币安结算周期查询中枢（多币共享）。
///
/// fundingInfo 是**全量接口**（一次返回全部合约的周期与费率上限），所以不论坑位里放了几个币，
/// 都只发一次请求、解析一次，再把结果按币名广播出去 —— 3 个币不会变成 3 倍请求。
///
/// 触发方式：
///   ① 任一币的 nextFundingTime 跳变。币安调整结算频率（触顶 → 8h/4h 改 1h，恢复 → 1h 改 4h）
///      只发生在结算点上，而 nextFundingTime 必然随之跳变，所以这是最灵敏的检测，
///      且不产生任何额外请求（复用 premiumIndex 每秒已在拉的数据）。
///   ② 兜底计时器到期（5 分钟），防止 ① 因字段缺失、采样跨过变化值等原因漏检。
///
/// 两者共用"上次成功时间"，任何一次成功都会重置计时器；失败不重置并 15 秒后重试。
/// 另有 30 秒最小请求间隔，防止异常情况下打出密集请求。
/// </summary>
public class BinanceFundingInfoHub : IDisposable
{
    private const string Url = "https://fapi.binance.com/fapi/v1/fundingInfo";

    private static readonly TimeSpan FallbackPeriod = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinRequestGap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly HashSet<string> _symbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Timers.Timer _timer;

    private bool _pending;
    private bool _needRetry;
    private bool _disposed;

    /// <summary>在途请求期间又收到「立刻查」的信号 → 让它完成后再补一次（否则拿到的是变化前的旧值）。</summary>
    private bool _recheckQueued;

    /// <summary>下一次检查跳过 30 秒最小间隔（只用于「明确看到变化信号」这一条路径）。</summary>
    private bool _forceNext;
    private DateTime _lastSuccessTime = DateTime.MinValue;
    private DateTime _lastAttemptTime = DateTime.MinValue;

    /// <summary>广播参数：(币名, 结算周期小时, 费率上限百分比)</summary>
    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;
    public event Action<string>? OnLog;

    public BinanceFundingInfoHub(IWebProxy? proxy = null)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 4,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (proxy != null) handler.Proxy = proxy;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");

        _timer = new System.Timers.Timer(1000) { AutoReset = true };
        _timer.Elapsed += (_, _) => PollDue();
        _timer.Start();
    }

    public void AddSymbol(string symbol)
    {
        lock (_lock)
        {
            _symbols.Add(symbol.ToUpperInvariant());
            // 让兜底逻辑立刻认为"该查了"，新币最多 30 秒内必定拿到初始周期
            // （仍受最小请求间隔约束，不会因为连续加币而连发请求）
            _lastSuccessTime = DateTime.MinValue;
        }
        RequestCheck();
    }

    public void RemoveSymbol(string symbol)
    {
        lock (_lock) _symbols.Remove(symbol.ToUpperInvariant());
    }

    /// <summary>检测到 nextFundingTime 跳变时调用。请求在途、或距上次尝试不足 30 秒时会并入下一次。</summary>
    public void RequestCheck() => TryStartCheck();

    /// <summary>
    /// 明确看到「周期可能变了」的信号时调用 —— **跳过 30 秒最小间隔**。
    /// 与 <see cref="RequestCheck"/> 的区别：那个是顺便核实；这个是"我刚看到可疑信号，立刻查一次"。
    /// 若已有请求在途，会排队让它完成后再补一次（避免拿到的还是变化前的旧值）。
    /// </summary>
    public void RequestCheckNow()
    {
        lock (_lock)
        {
            if (_pending) { _recheckQueued = true; return; }
            _forceNext = true;
        }
        TryStartCheck();
    }

    private void PollDue()
    {
        bool due;
        lock (_lock)
        {
            due = _forceNext
                || (_needRetry
                    ? (DateTime.Now - _lastAttemptTime) >= RetryDelay
                    : (DateTime.Now - _lastSuccessTime) >= FallbackPeriod);
        }
        if (due) TryStartCheck();
    }

    private void TryStartCheck()
    {
        lock (_lock)
        {
            if (_disposed || _pending || _symbols.Count == 0) return;
            if (!_forceNext && (DateTime.Now - _lastAttemptTime) < MinRequestGap) return;
            _forceNext = false;
            _pending = true;
            _lastAttemptTime = DateTime.Now;
        }
        _ = Task.Run(RunCheckAsync);
    }

    private async Task RunCheckAsync()
    {
        string[] targets;
        bool reforced;
        lock (_lock) targets = _symbols.ToArray();

        try
        {
            var json = await _http.GetStringAsync(Url);

            var map = new Dictionary<string, (int Interval, decimal? Cap)>(StringComparer.OrdinalIgnoreCase);
            using (var doc = JsonDocument.Parse(json))
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (!el.TryGetProperty("symbol", out var symEl)) continue;
                    var sym = symEl.GetString();
                    if (string.IsNullOrEmpty(sym)) continue;

                    var interval = 8;
                    if (el.TryGetProperty("fundingIntervalHours", out var fi)) interval = fi.GetInt32();
                    // 只接受交易所真实存在的结算间隔，异常值一律忽略
                    if (interval is not (1 or 2 or 4 or 8)) continue;

                    decimal? cap = null;
                    if (el.TryGetProperty("adjustedFundingRateCap", out var c))
                    {
                        var capStr = c.GetString();
                        if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
                    }
                    map[sym] = (interval, cap);
                }
            }

            lock (_lock)
            {
                _pending = false;
                _needRetry = false;
                if (_recheckQueued)
                {
                    // 在途期间又来了「立刻查」的信号 → 不刷新成功时间，改成立刻再查一次
                    _recheckQueued = false;
                    _forceNext = true;
                }
                else
                {
                    _lastSuccessTime = DateTime.Now;
                }
                reforced = _forceNext;
            }

            foreach (var sym in targets)
            {
                if (map.TryGetValue(sym + "USDT", out var info))
                    OnInstrumentInfoUpdated?.Invoke(sym, info.Interval, info.Cap);
            }
            if (reforced)
                OnLog?.Invoke($"[币安] 结算周期已核实（{targets.Length} 个币 / 全量 {map.Count} 条）");
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _pending = false;
                _needRetry = true;
            }
            OnLog?.Invoke($"[币安] 结算周期查询失败({ex.GetType().Name})，15 秒后重试");
        }
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        _http.Dispose();
    }
}
