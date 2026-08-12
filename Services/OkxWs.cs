using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

public class OkxWs : ExchangeWsBase
{
    private string _currentSymbol = string.Empty;
    private long _lastFundingTime;
    private int _lastIntervalHours;
    private readonly SettlementPollConfig? _settleConfig;
    private int _settleCollectedHour = -1;
    // 连接复用：避免高频请求导致本地临时端口耗尽；溢价数据改由 SharedExchangePoller 合并轮询
    private static readonly HttpClient _okxHttp = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 20,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>当前币种已知的结算间隔（由 ExchangeManager 设置，用于智能窗口判断）</summary>
    public int CurrentIntervalHours { get; set; } = 8;

    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

    static OkxWs()
    {
        _okxHttp.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    public OkxWs(IWebProxy? proxy = null, SettlementPollConfig? settleConfig = null)
        : base("OK", "wss://ws.okx.com:8443/ws/v5/public", proxy)
    {
        _settleConfig = settleConfig;
    }

    public void Connect(string symbol)
    {
        _currentSymbol = symbol;
        _lastFundingTime = 0;
        _lastIntervalHours = CurrentIntervalHours;
        _ = ConnectAsync(symbol);
        _ = ConfirmIntervalAsync(symbol); // 连接后立即确认初始周期，之后变化才推送提醒
    }

    /// <summary>连接后立即查询一次官方结算周期并确认（加入坑位的初始值不算变动）</summary>
    private async Task ConfirmIntervalAsync(string symbol)
    {
        try
        {
            var swapId = symbol.ToUpperInvariant() + "-USDT-SWAP";
            var url = "https://www.okx.com/api/v5/public/funding-rate?instId=" + swapId;
            var resp = await _okxHttp.GetStringAsync(url);
            using var doc = JsonDocument.Parse(resp);
            var data = doc.RootElement.GetProperty("data");
            if (data.GetArrayLength() == 0) return;
            var d = data[0];
            if (!d.TryGetProperty("fundingTime", out var ft) ||
                !d.TryGetProperty("nextFundingTime", out var nft)) return;
            var ftStr = ft.GetString();
            var nftStr = nft.GetString();
            if (ftStr == null || nftStr == null ||
                !long.TryParse(ftStr, out var ftMs) || !long.TryParse(nftStr, out var nftMs)) return;
            var intervalHours = (int)Math.Abs((nftMs - ftMs) / 3600000);
            if (intervalHours is not (1 or 2 or 4 or 8)) return;
            decimal? cap = null;
            if (d.TryGetProperty("maxFundingRate", out var mc))
            {
                var capStr = mc.GetString();
                if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
            }
            _lastFundingTime = ftMs;
            _lastIntervalHours = intervalHours;
            CurrentIntervalHours = intervalHours;
            OnInstrumentInfoUpdated?.Invoke("OK", intervalHours, cap);
        }
        catch { }
    }

    protected override async Task SubscribeAsync(string symbol)
    {
        var swapId = symbol.ToUpperInvariant() + "-USDT-SWAP";
        await SendAsync("{\"op\":\"subscribe\",\"args\":[{\"channel\":\"funding-rate\",\"instId\":\"" + swapId + "\"}]}");
    }

    protected override void ProcessMessage(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.TryGetProperty("event", out _)) return;
            if (!doc.RootElement.TryGetProperty("arg", out var a)) return;
            var channel = a.GetProperty("channel").GetString();

            if (channel == "funding-rate")
            {
                if (!doc.RootElement.TryGetProperty("data", out var dataEl)) return;
                if (dataEl.GetArrayLength() == 0) return;
                var d = dataEl[0];
                var r = d.GetProperty("fundingRate").GetString();
                if (decimal.TryParse(r, out var raw))
                {
                    var nr = d.GetProperty("nextFundingRate").GetString();
                    decimal? next = decimal.TryParse(nr, out var n) ? ParseRate(n) : null;
                    RaiseRate(_currentSymbol, ParseRate(raw), next);
                }
                ExtractInstrumentInfo(d);
            }
        }
        catch (Exception ex) { RaiseLog($"[OK] 解析异常: {ex.Message} | 原始: {message.Substring(0, Math.Min(200, message.Length))}"); }
    }

    private void ExtractInstrumentInfo(JsonElement d)
    {
        if (d.TryGetProperty("fundingTime", out var ft) &&
            d.TryGetProperty("nextFundingTime", out var nft))
        {
            var ftStr = ft.GetString();
            var nftStr = nft.GetString();
            if (ftStr != null && nftStr != null &&
                long.TryParse(ftStr, out var ftMs) && long.TryParse(nftStr, out var nftMs))
            {
                if (_lastFundingTime > 0 && ftMs != _lastFundingTime)
                {
                    var intervalHours = (int)Math.Abs((nftMs - ftMs) / 3600000);
                    // 只在新间隔与上次不同时触发
                    if (intervalHours is 1 or 2 or 4 or 8 && intervalHours != _lastIntervalHours)
                    {
                        _lastIntervalHours = intervalHours;
                        decimal? cap = null;
                        if (d.TryGetProperty("maxFundingRate", out var mc))
                        {
                            var capStr = mc.GetString();
                            if (decimal.TryParse(capStr, out var val))
                                cap = Math.Round(val * 100, 2);
                        }
                        _settleCollectedHour = DateTime.Now.Hour; RaiseLog("[OK] 结算周期已变更，本小时停止采集");
                        OnInstrumentInfoUpdated?.Invoke("OK", intervalHours, cap);
                    }
                }
                _lastFundingTime = ftMs;
            }
        }
    }
}