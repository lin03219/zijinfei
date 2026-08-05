using System;
using System.Net;
using System.Text.Json;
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