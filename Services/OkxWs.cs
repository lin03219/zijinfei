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
    private bool _wasInSettleWindow;
    private int _settleCollectedHour = -1;
    private static readonly HttpClient _okxHttp = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 20,
        PooledConnectionLifetime = TimeSpan.Zero
    })
    { Timeout = TimeSpan.FromSeconds(10) };
    private CancellationTokenSource? _priceCts;
    private bool _premiumLogged;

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
        _priceCts?.Cancel();
        _priceCts = new CancellationTokenSource();
        _ = ConnectAsync(symbol);
        _ = PollPriceAsync(symbol, _priceCts.Token);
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

    private async Task PollPriceAsync(string symbol, CancellationToken ct)
    {
        var swapId = symbol.ToUpperInvariant() + "-USDT-SWAP";
        var spotId = symbol.ToUpperInvariant() + "-USDT";
        var markUrl = "https://www.okx.com/api/v5/public/mark-price?instId=" + swapId;
        var indexUrl = "https://www.okx.com/api/v5/market/index-tickers?instId=" + spotId;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                decimal? mark = null, index = null;

                var mkResp = await _okxHttp.GetStringAsync(markUrl, ct);
                using var mkDoc = JsonDocument.Parse(mkResp);
                var mkData = mkDoc.RootElement.GetProperty("data")[0];
                if (mkData.TryGetProperty("markPx", out var mp))
                {
                    var ms = mp.GetString();
                    if (ms != null && decimal.TryParse(ms, out var mv)) mark = mv;
                }

                var idxResp = await _okxHttp.GetStringAsync(indexUrl, ct);
                using var idxDoc = JsonDocument.Parse(idxResp);
                var idxData = idxDoc.RootElement.GetProperty("data")[0];
                if (idxData.TryGetProperty("idxPx", out var ip))
                {
                    var istr = ip.GetString();
                    if (istr != null && decimal.TryParse(istr, out var iv)) index = iv;
                }

                if (mark.HasValue && index.HasValue)
                {
                    if (!_premiumLogged) { RaiseLog("[OK溢价] 首次收到 mark=" + mark.Value + " index=" + index.Value); _premiumLogged = true; }
                    OnPriceUpdated?.Invoke("OK", mark.Value, index.Value);
                }

                // 按配置轮询资金费结算周期
                if (_settleConfig?.Enabled == true)
                {
                    var inWindow = IsInSettleWindow();
                    if (inWindow && !_wasInSettleWindow) RaiseLog("[OK] 结算周期采集开始");
                    else if (!inWindow && _wasInSettleWindow) RaiseLog("[OK] 结算周期采集结束");
                    _wasInSettleWindow = inWindow;
                    if (inWindow)
                    {
                        try
                        {
                            var frUrl = "https://www.okx.com/api/v5/public/funding-rate?instId=" + swapId;
                            var frResp = await _okxHttp.GetStringAsync(frUrl, ct);
                            using var frDoc = JsonDocument.Parse(frResp);
                            var frData = frDoc.RootElement.GetProperty("data");
                            if (frData.GetArrayLength() > 0)
                            {
                                ExtractInstrumentInfo(frData[0]);
                            }
                        }
                        catch { }
                    }
                }

                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { RaiseLog("[OK溢价] 异常: " + ex.GetType().Name + " — " + ex.Message); try { await Task.Delay(3000, ct); } catch { return; } }
        }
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
                    if (intervalHours > 0 && intervalHours <= 24 && intervalHours != _lastIntervalHours)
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
        // 智能窗口：只在币种结算整点的窗口内检查
        if (CurrentIntervalHours > 0 && now.Hour % CurrentIntervalHours != 0)
            return false;
        if (_settleCollectedHour == DateTime.Now.Hour) return false;
        return nowTotal >= startTotal && nowTotal <= endTotal;
    }
}