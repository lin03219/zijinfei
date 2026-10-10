using System;
using System.Net;
using System.Text.Json;

namespace FundingRateMonitor.Services;

public class BinanceWs : IDisposable
{
    private readonly RestPoller _poller;
    private readonly BinanceFundingInfoHub _hub;
    private string _symbol = string.Empty;          // 币名（ARK），广播给上层用
    private string _currentPair = string.Empty;     // 合约符号（ARKUSDT）
    private decimal _lastRate = decimal.MinValue;
    private long _observedNextFundingMs;
    private long _latestNextFundingMs;              // 最近一次拿到的 nextFundingTime，供推断用
    private bool _nextFundingJumped;

    public int RequestsPerMinute => _poller.RequestsPerMinute;
    public int CurrentIntervalMs => _poller.CurrentIntervalMs;
    public DateTime LastServerTime { get; private set; } = DateTime.Now;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

    /// <summary>
    /// 本地推断出的结算周期（币名, 小时）。**零请求** —— 刚跨过结算点时
    /// nextFundingTime − 服务器时间 就是一个完整周期，可以立即更新界面，
    /// 不用等 fundingInfo（它要等币安内部结算跑完才写，实测慢约 24 秒）。
    /// </summary>
    public event Action<string, int>? OnIntervalInferred;

    public BinanceWs(BinanceFundingInfoHub hub, IWebProxy? proxy = null)
    {
        _hub = hub;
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

            // nextFundingTime 一跳变，说明刚跨过结算点、或币安调整了结算频率。分两路走：
            //   ① 立刻用 (nextFundingTime − 服务器时间) 推断周期 —— 纯本地计算、零请求，秒级更新界面
            //   ② 同时让共享中枢**强制立刻**核实一次权威值（含费率上限）；推断只是"抢时间"，
            //      权威值随后覆盖（多币的请求仍会被合并成一次）
            if (_nextFundingJumped)
            {
                _nextFundingJumped = false;
                TryInferInterval(_latestNextFundingMs, serverMs);
                _hub.RequestCheckNow();
            }
        };
    }

    public void Connect(string symbol)
    {
        _symbol = symbol.ToUpperInvariant();
        _currentPair = (_symbol + "USDT").ToUpperInvariant();
        _lastRate = decimal.MinValue;
        _observedNextFundingMs = 0;
        _nextFundingJumped = false;
        _poller.Start(_currentPair,
            "https://fapi.binance.com/fapi/v1/premiumIndex?symbol={0}",
            doc =>
            {
                var root = doc.RootElement;
                ExtractPrice(root);
                if (root.TryGetProperty("nextFundingTime", out var nft) && nft.TryGetInt64(out var nms))
                {
                    // 首次只作为基准；之后只要变化就标记（结算点推进，或结算频率被调整）
                    if (_observedNextFundingMs != 0 && nms != _observedNextFundingMs)
                        _nextFundingJumped = true;
                    _observedNextFundingMs = nms;
                    _latestNextFundingMs = nms;
                }
                var rStr = root.GetProperty("lastFundingRate").GetString();
                return decimal.TryParse(rStr, out var raw) ? Math.Round(raw * 100, 4) : null;
            },
            doc =>
            {
                if (doc.RootElement.TryGetProperty("time", out var t) && t.TryGetInt64(out var ms))
                    return ms;
                return 0;
            });
    }

    /// <summary>
    /// 用「下一次结算时间 − 服务器时间」推断结算周期（**零请求**）。
    ///
    /// 原理：刚跨过结算点那一刻，下一个结算点距离现在就等于一个完整周期。
    /// 只在 nextFundingTime 跳变时调用，所以这个前提天然成立。
    ///
    /// 双重校验，避免轮询延迟/异常时推错：
    ///   · 结果必须是交易所真实存在的周期（1 / 2 / 4 / 8 小时）
    ///   · 差值与该周期的偏差不得超过 ±15%
    /// 校验不过就什么都不做，交给 hub 的权威值（宁可慢一点，也不显示错的周期）。
    /// </summary>
    private void TryInferInterval(long nextFundingMs, long serverMs)
    {
        if (nextFundingMs <= 0 || serverMs <= 0) return;

        var diffHours = (nextFundingMs - serverMs) / 3600000.0;
        if (diffHours <= 0) return;

        var hours = (int)Math.Round(diffHours);
        if (hours is not (1 or 2 or 4 or 8)) return;

        var ratio = diffHours / hours;
        if (ratio < 0.85 || ratio > 1.15) return;

        OnLog?.Invoke($"[币安] {_currentPair} 结算点跳变 → 推断周期 {hours}h（距下次 {diffHours:F2}h），正在核实");
        OnIntervalInferred?.Invoke(_symbol, hours);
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

    public void Dispose() => _poller.Dispose();
}
