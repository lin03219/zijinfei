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
    private long _lastNextFundingTime;
    private int _lastIntervalHours;                            // 上次检测到的间隔小时
    private readonly SettlementPollConfig? _settleConfig;
    private bool _wasInSettleWindow;
    private int _settleCollectedHour = -1;

    /// <summary>当前币种已知的结算间隔（由 ExchangeManager 设置，用于智能窗口判断）</summary>
    public int CurrentIntervalHours { get; set; } = 8;

    public int RequestsPerMinute => _poller.RequestsPerMinute;
    public int CurrentIntervalMs => _poller.CurrentIntervalMs;
    public DateTime LastServerTime { get; private set; } = DateTime.Now;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;
    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

    public BinanceWs(IWebProxy? proxy = null, SettlementPollConfig? settleConfig = null)
    {
        _settleConfig = settleConfig;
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
        _lastNextFundingTime = 0;
        _lastIntervalHours = CurrentIntervalHours;             // 初始化：用当前已知间隔作为基准
        _poller.Start(_currentPair,
            "https://fapi.binance.com/fapi/v1/premiumIndex?symbol={0}",
            doc =>
            {
                var root = doc.RootElement;
                if (_settleConfig?.Enabled == true)
                {
                    var inWindow = IsInSettleWindow();
                    if (inWindow && !_wasInSettleWindow) OnLog?.Invoke("[币安] 结算周期采集开始");
                    else if (!inWindow && _wasInSettleWindow) OnLog?.Invoke("[币安] 结算周期采集结束");
                    _wasInSettleWindow = inWindow;
                    if (inWindow)
                        ExtractInstrumentInfo(root);
                }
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

    private void ExtractInstrumentInfo(System.Text.Json.JsonElement root)
    {
        if (root.TryGetProperty("nextFundingTime", out var nft) && nft.TryGetInt64(out var nextMs))
        {
            if (_lastNextFundingTime > 0 && nextMs != _lastNextFundingTime)
            {
                var intervalHours = (int)Math.Abs((nextMs - _lastNextFundingTime) / 3600000);
                // 只在新间隔与上次不同时触发（排除同间隔的常规结算变化）
                if (intervalHours > 0 && intervalHours <= 24 && intervalHours != _lastIntervalHours)
                {
                    _lastIntervalHours = intervalHours;
                    _settleCollectedHour = DateTime.Now.Hour;
                    OnLog?.Invoke("[币安] 结算周期已变更，本小时停止采集");
                    OnInstrumentInfoUpdated?.Invoke("币安", intervalHours, null);
                }
            }
            _lastNextFundingTime = nextMs;
        }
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

    private bool IsInSettleWindow()
    {
        if (_settleConfig == null) return false;
        // 1小时间隔：不采集
        if (CurrentIntervalHours == 1) return false;
        if (!_settleConfig.StartMinute.HasValue || !_settleConfig.EndMinute.HasValue) return true;
        var now = DateTime.Now;
        var startTotal = _settleConfig.StartMinute.Value * 60 + (_settleConfig.StartSecond ?? 0);
        var endTotal = _settleConfig.EndMinute.Value * 60 + (_settleConfig.EndSecond ?? 0);
        var nowTotal = now.Minute * 60 + now.Second;
        // 智能窗口：只在币种结算整点的窗口内检查（8h→0/8/16, 4h→0/4/8/12/16/20, 2h→偶数点）
        if (CurrentIntervalHours > 0 && now.Hour % CurrentIntervalHours != 0)
            return false;
        if (_settleCollectedHour == DateTime.Now.Hour) return false;
        return nowTotal >= startTotal && nowTotal <= endTotal;
    }

    public void Dispose() => _poller.Dispose();
}