using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>OK/KU 共享 REST 轮询器：多币合并低频请求，429 指数退避 + 限流/恢复事件</summary>
public class SharedExchangePoller : IDisposable
{
    private readonly AppConfig _config;
    private readonly object _lock = new();
    private readonly HashSet<string> _symbols = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private readonly HttpClient _http;

    private const int MinIntervalMs = 3000;
    private const int MaxIntervalMs = 60000;
    private const int LimitedNotifyCount = 3;
    private const int RecoverNotifyCount = 5;

    private int _okIntervalMs = MinIntervalMs;
    private int _ok429Count;
    private int _okSuccessCount;
    private bool _okLimitedNotified;

    private int _kuIntervalMs = MinIntervalMs;
    private int _ku429Count;
    private int _kuSuccessCount;
    private bool _kuLimitedNotified;

    private int _okReqCount;
    private int _kuReqCount;
    private DateTime _reqWindowStart = DateTime.Now;
    private int _okRequestsPerMinute;
    private int _kuRequestsPerMinute;

    // OK 标记价/指数价缓存（mark 与 index 来自两个请求，合并后发送）
    private readonly Dictionary<string, decimal> _okMark = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal> _okIndex = new(StringComparer.OrdinalIgnoreCase);

    // KU 结算周期变动检测状态（每币独立，首轮为初始确认）
    private readonly Dictionary<string, int> _kuLastInterval = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal?> _kuLastCap = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, string, decimal, decimal>? OnPriceUpdated;       // (交易所, 币, 标记价, 指数价)
    public event Action<string, string, decimal, decimal?>? OnRateUpdated;       // (交易所, 币, 费率%, 预测)
    public event Action<string, string, int, decimal?>? OnInstrumentInfoUpdated; // (交易所, 币, 结算周期h, 上限%)
    public event Action<string, bool>? OnRateLimited;                            // (交易所, 是否限流中)
    public event Action<string>? OnLog;

    public int OkRequestsPerMinute => _okRequestsPerMinute;
    public int KucoinRequestsPerMinute => _kuRequestsPerMinute;

    public SharedExchangePoller(AppConfig config, IWebProxy? proxy)
    {
        _config = config;
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 12,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (proxy != null) handler.Proxy = proxy;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => OkLoopAsync(_cts.Token));
        _ = Task.Run(() => KucoinLoopAsync(_cts.Token));
    }

    public void AddSymbol(string symbol) { lock (_lock) _symbols.Add(symbol.ToUpperInvariant()); }

    public void RemoveSymbol(string symbol)
    {
        lock (_lock)
        {
            _symbols.Remove(symbol.ToUpperInvariant());
            _kuLastInterval.Remove(symbol.ToUpperInvariant());
            _kuLastCap.Remove(symbol.ToUpperInvariant());
        }
    }

    private string[] SnapshotSymbols()
    {
        lock (_lock) return _symbols.ToArray();
    }

    private void CountOkRequest()
    {
        lock (_lock)
        {
            if ((DateTime.Now - _reqWindowStart).TotalSeconds >= 60)
            {
                _okRequestsPerMinute = _okReqCount;
                _okReqCount = 0;
                _reqWindowStart = DateTime.Now;
            }
            _okReqCount++;
        }
    }

    private void CountKuRequest()
    {
        lock (_lock)
        {
            if ((DateTime.Now - _reqWindowStart).TotalSeconds >= 60)
            {
                _kuRequestsPerMinute = _kuReqCount;
                _kuReqCount = 0;
                _reqWindowStart = DateTime.Now;
            }
            _kuReqCount++;
        }
    }

    // ==================== OK 轮询：index 批量 + mark 逐币 ====================
    private async Task OkLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // 数据源开关关掉了 OK → 整轮一个请求都不发（2026-10-09）。
            // 必须在**这里**判：OK 的费率本来就主要由这个 REST 轮询取，
            // 上层不连 WS 停不掉这一路 —— 以前关掉 OK 其实还在偷偷请求。
            if (_config.OkxEnabled)
            {
                var symbols = SnapshotSymbols();
                if (symbols.Length > 0)
                {
                    var failed = await FetchOkIndexTickersAsync(symbols, ct);
                    if (!failed) failed = await FetchOkMarkPricesAsync(symbols, ct);
                    if (failed) OnOkLimited(); else OnOkSuccess();
                }
            }
            try { await Task.Delay(_okIntervalMs, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> FetchOkIndexTickersAsync(string[] symbols, CancellationToken ct)
    {
        // OKX index-tickers 不支持逗号批量（多币返回 51001），改为逐币请求
        foreach (var symbol in symbols)
        {
            try
            {
                var url = "https://www.okx.com/api/v5/market/index-tickers?instId=" + symbol + "-USDT";
                CountOkRequest();
                var resp = await _http.GetAsync(url, ct);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests) return true;
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0) continue;
                var item = data[0];
                if (!item.TryGetProperty("instId", out var idEl) || !item.TryGetProperty("idxPx", out var pxEl)) continue;
                var spotId = idEl.GetString();
                if (spotId == null || !spotId.EndsWith("-USDT")) continue;
                if (!TryParseDecimal(pxEl, out var index)) continue;
                var sym = spotId.Substring(0, spotId.Length - 5);
                _okIndex[sym] = index;
                // 标记价尚未取到时不要推送：用 0 顶替会让溢价算成 -100%（界面显示 +100%）。
                // 等 mark 请求回来时会带着本次缓存的指数价一起推送。
                if (_okMark.TryGetValue(sym, out var cachedMark))
                    OnPriceUpdated?.Invoke("OK", sym, cachedMark, index);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { return true; }
            catch (Exception) { }
        }
        return false;
    }

    private async Task<bool> FetchOkMarkPricesAsync(string[] symbols, CancellationToken ct)
    {
        foreach (var symbol in symbols)
        {
            try
            {
                var url = "https://www.okx.com/api/v5/public/mark-price?instType=SWAP&instId=" + symbol + "-USDT-SWAP";
                CountOkRequest();
                var resp = await _http.GetAsync(url, ct);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests) return true;
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0) continue;
                var item = data[0];
                if (!item.TryGetProperty("markPx", out var pxEl) || !TryParseDecimal(pxEl, out var mark)) continue;
                _okMark[symbol] = mark;
                var cachedIndex = _okIndex.TryGetValue(symbol, out var ci) ? ci : 0m;
                OnPriceUpdated?.Invoke("OK", symbol, mark, cachedIndex);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { return true; }
            catch (Exception) { }
        }
        return false;
    }

    private void OnOkLimited()
    {
        lock (_lock)
        {
            _ok429Count++;
            _okSuccessCount = 0;
            _okIntervalMs = Math.Min(_okIntervalMs * 2, MaxIntervalMs);
            if (_ok429Count == LimitedNotifyCount && !_okLimitedNotified)
            {
                _okLimitedNotified = true;
                OnRateLimited?.Invoke("OK", true);
                OnLog?.Invoke("[OK] 触发限流：连续3次HTTP 429，已自动降速（" + _okIntervalMs / 1000 + "s/轮）");
            }
        }
    }

    private void OnOkSuccess()
    {
        lock (_lock)
        {
            _ok429Count = 0;
            _okSuccessCount++;
            if (_okLimitedNotified && _okSuccessCount >= RecoverNotifyCount)
            {
                _okLimitedNotified = false;
                _okIntervalMs = MinIntervalMs;
                OnRateLimited?.Invoke("OK", false);
                OnLog?.Invoke("[OK] 限流已解除，恢复 3s/轮");
            }
        }
    }

    // ==================== KU 轮询：按坑位币逐个拉取（BTC→XBT 特殊映射） ====================
    private async Task KucoinLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // 数据源开关关掉了 KU → 整轮一个请求都不发（2026-10-09）。
            // 必须在这里判：KuCoin 的费率全靠这一路 REST 轮询，
            // 而上层 ConnectExchange 的 "KU" 分支本来就不做事 ——
            // 也就是说以前把 KU 关掉，其实完全没生效。
            if (_config.KucoinEnabled)
            {
                var symbols = SnapshotSymbols();
                if (symbols.Length > 0)
                {
                    var limited = false;
                    foreach (var symbol in symbols)
                    {
                        try
                        {
                            CountKuRequest();
                            var url = "https://api-futures.kucoin.com/api/v1/contracts/" + KucoinPair(symbol);
                            var resp = await _http.GetAsync(url, ct);
                            if (resp.StatusCode == HttpStatusCode.TooManyRequests) { limited = true; break; }
                            if (!resp.IsSuccessStatusCode) continue;
                            await ParseKucoinContractAsync(symbol, await resp.Content.ReadAsStringAsync(ct));
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { limited = true; break; }
                        catch (Exception) { }
                    }
                    if (limited) OnKuLimited(); else OnKuSuccess();
                }
            }
            try { await Task.Delay(_kuIntervalMs, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>KuCoin 期货特殊符号映射：BTC 主合约名为 XBTUSDTM，其余为 币种+USDTM</summary>
    private static string KucoinPair(string symbol)
    {
        var s = symbol.ToUpperInvariant();
        if (s == "BTC") return "XBTUSDTM";
        return s + "USDTM";
    }

    private async Task ParseKucoinContractAsync(string symbol, string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var item) || item.ValueKind != JsonValueKind.Object) return;

        // 资金费率：小数 → 百分比
        if (item.TryGetProperty("fundingFeeRate", out var ff) && TryParseDecimal(ff, out var rate))
            OnRateUpdated?.Invoke("KU", symbol, Math.Round(rate * 100, 4), null);

        // 标记价/指数价
        if (item.TryGetProperty("markPrice", out var mp) && TryParseDecimal(mp, out var mark) &&
            item.TryGetProperty("indexPrice", out var ip) && TryParseDecimal(ip, out var index))
            OnPriceUpdated?.Invoke("KU", symbol, mark, index);

        // 结算周期 + 上限（变动才通知，首轮为初始确认）
        int intervalHours = 0;
        if (item.TryGetProperty("fundingRateGranularity", out var g) && g.TryGetInt64(out var gMs))
            intervalHours = (int)(gMs / 3600000);
        decimal? cap = null;
        if (item.TryGetProperty("fundingRateCap", out var fc) && TryParseDecimal(fc, out var capVal))
            cap = Math.Round(capVal * 100, 2);
        if (intervalHours is 1 or 2 or 4 or 8)
        {
            lock (_lock)
            {
                var prev = _kuLastInterval.TryGetValue(symbol, out var pv) ? pv : -1;
                var prevCap = _kuLastCap.TryGetValue(symbol, out var pc) ? pc : null;
                if (intervalHours != prev || cap != prevCap)
                {
                    _kuLastInterval[symbol] = intervalHours;
                    _kuLastCap[symbol] = cap;
                    OnInstrumentInfoUpdated?.Invoke("KU", symbol, intervalHours, cap);
                    OnLog?.Invoke($"[KU] {symbol} 结算周期确认 {intervalHours}h");
                }
            }
        }
    }

    private void OnKuLimited()
    {
        lock (_lock)
        {
            _ku429Count++;
            _kuSuccessCount = 0;
            _kuIntervalMs = Math.Min(_kuIntervalMs * 2, MaxIntervalMs);
            if (_ku429Count == LimitedNotifyCount && !_kuLimitedNotified)
            {
                _kuLimitedNotified = true;
                OnRateLimited?.Invoke("KU", true);
                OnLog?.Invoke("[KU] 触发限流：连续3次HTTP 429，已自动降速（" + _kuIntervalMs / 1000 + "s/轮）");
            }
        }
    }

    private void OnKuSuccess()
    {
        lock (_lock)
        {
            _ku429Count = 0;
            _kuSuccessCount++;
            if (_kuLimitedNotified && _kuSuccessCount >= RecoverNotifyCount)
            {
                _kuLimitedNotified = false;
                _kuIntervalMs = MinIntervalMs;
                OnRateLimited?.Invoke("KU", false);
                OnLog?.Invoke("[KU] 限流已解除，恢复 3s/轮");
            }
        }
    }

    private static bool TryParseDecimal(JsonElement el, out decimal value)
    {
        value = 0m;
        try
        {
            var str = el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
            return decimal.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _http.Dispose();
    }
}
