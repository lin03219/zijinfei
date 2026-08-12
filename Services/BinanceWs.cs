using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

public class BinanceWs : IDisposable
{
    private readonly RestPoller _poller;
    private string _currentPair = string.Empty;
    private decimal _lastRate = decimal.MinValue;

    /// <summary>当前币种已知的结算间隔（由 ExchangeManager 设置，用于智能窗口判断）</summary>
    public int CurrentIntervalHours { get; set; } = 8;

    public int RequestsPerMinute => _poller.RequestsPerMinute;
    public int CurrentIntervalMs => _poller.CurrentIntervalMs;
    public DateTime LastServerTime { get; private set; } = DateTime.Now;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;
    public event Action<string, decimal, decimal>? OnPriceUpdated;
    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;

    private long _nextFundingMs;
    private long _lastCheckedNextFundingMs;
    private DateTime _lastIntervalCheckTime = DateTime.MinValue;
    private decimal? _lastCap;
    private static readonly HttpClient _infoHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    public BinanceWs(IWebProxy? proxy = null, SettlementPollConfig? settleConfig = null)
    {
        _poller = new RestPoller("币安", proxy);
        _poller.OnStatusChanged += s => OnLog?.Invoke(s);
        _poller.OnRateReceived += (rate, serverMs) =>
        {
            if (serverMs > 0)
                LastServerTime = DateTimeOffset.FromUnixTimeMilliseconds(serverMs).LocalDateTime;
            if (rate != _lastRate)
            {
                _lastRate = rate;
                OnFundingRateUpdated?.Invoke(_currentPair, rate, null);
            }
            TryCheckSettlementCycle();
        };
    }

    public void Connect(string symbol)
    {
        _currentPair = (symbol.ToUpperInvariant() + "USDT").ToUpperInvariant();
        _lastRate = decimal.MinValue;
        _poller.Start(_currentPair,
            "https://fapi.binance.com/fapi/v1/premiumIndex?symbol={0}",
            doc =>
            {
                var root = doc.RootElement;
                ExtractPrice(root);
                if (root.TryGetProperty("nextFundingTime", out var nft) && nft.TryGetInt64(out var nms))
                    _nextFundingMs = nms;
                var rStr = root.GetProperty("lastFundingRate").GetString();
                return decimal.TryParse(rStr, out var raw) ? Math.Round(raw * 100, 4) : null;
            },
            doc =>
            {
                if (doc.RootElement.TryGetProperty("time", out var t) && t.TryGetInt64(out var ms))
                    return ms;
                return 0;
            });
        _ = CheckSettlementCycleAsync(true); // 连接后立即确认初始周期，之后变化才推送提醒
    }

    private void ExtractPrice(JsonElement root)
    {
        if (root.TryGetProperty("markPrice", out var mp) &&
            root.TryGetProperty("indexPrice", out var ip))
        {
            var mpStr = mp.GetString();
            var ipStr = ip.GetString();
            if (mpStr != null && ipStr != null &&
                decimal.TryParse(mpStr, out var mark) &&
                decimal.TryParse(ipStr, out var index))
            {
                OnPriceUpdated?.Invoke("币安", mark, index);
            }
        }
    }

    /// <summary>结算时刻触发或每小时兜底：读取官方周期，变了就通知更新表头</summary>
    private void TryCheckSettlementCycle()
    {
        var now = LastServerTime;
        var dueBySettlement = _nextFundingMs > 0 &&
            now >= DateTimeOffset.FromUnixTimeMilliseconds(_nextFundingMs).LocalDateTime;
        var dueByTimer = (now - _lastIntervalCheckTime).TotalMinutes >= 60;
        if (!dueBySettlement && !dueByTimer) return;
        if (dueBySettlement && _lastCheckedNextFundingMs == _nextFundingMs) return; // 该结算点已查过
        if (dueBySettlement) _lastCheckedNextFundingMs = _nextFundingMs;
        _lastIntervalCheckTime = now;
        _ = CheckSettlementCycleAsync();
    }

    private async Task CheckSettlementCycleAsync(bool force = false)
    {
        try
        {
            if (string.IsNullOrEmpty(_currentPair)) return;
            var resp = await _infoHttp.GetStringAsync("https://fapi.binance.com/fapi/v1/fundingInfo");
            using var doc = JsonDocument.Parse(resp);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("symbol", out var symEl) || symEl.GetString() != _currentPair) continue;
                var interval = 8;
                if (el.TryGetProperty("fundingIntervalHours", out var fi)) interval = fi.GetInt32();
                if (interval is not (1 or 2 or 4 or 8)) break;
                decimal? cap = null;
                if (el.TryGetProperty("adjustedFundingRateCap", out var c))
                {
                    var capStr = c.GetString();
                    if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
                }
                if (force || interval != CurrentIntervalHours || cap != _lastCap)
                {
                    CurrentIntervalHours = interval;
                    _lastCap = cap;
                    OnInstrumentInfoUpdated?.Invoke("币安", interval, cap);
                }
                break;
            }
        }
        catch { }
    }

    public void Dispose() => _poller.Dispose();
}