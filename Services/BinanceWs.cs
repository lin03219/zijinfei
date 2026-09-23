using System;
using System.Net;
using System.Text.Json;

namespace FundingRateMonitor.Services;

public class BinanceWs : IDisposable
{
    private readonly RestPoller _poller;
    private readonly BinanceFundingInfoHub _hub;
    private string _currentPair = string.Empty;
    private decimal _lastRate = decimal.MinValue;
    private long _observedNextFundingMs;
    private bool _nextFundingJumped;

    public int RequestsPerMinute => _poller.RequestsPerMinute;
    public int CurrentIntervalMs => _poller.CurrentIntervalMs;
    public DateTime LastServerTime { get; private set; } = DateTime.Now;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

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

            // nextFundingTime 一跳变，说明刚跨过结算点、或币安调整了结算频率，
            // 此时让共享中枢去核实一次权威周期（多个币的请求会被合并成一次）
            if (_nextFundingJumped)
            {
                _nextFundingJumped = false;
                _hub.RequestCheck();
            }
        };
    }

    public void Connect(string symbol)
    {
        _currentPair = (symbol.ToUpperInvariant() + "USDT").ToUpperInvariant();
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
