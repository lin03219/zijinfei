using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Net.Http;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

public class BybitWs : ExchangeWsBase
{
    private string _currentSymbol = string.Empty;
    private long _lastNextFundingTime;
    private int _lastInstrumentIntervalHours;
    private readonly SettlementPollConfig? _settleConfig;
    private bool _wasInSettleWindow;
    private int _settleCollectedHour = -1;
    private static readonly HttpClient _bybitHttp = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 20,
        PooledConnectionLifetime = TimeSpan.Zero
    })
    { Timeout = TimeSpan.FromSeconds(10) };
    private CancellationTokenSource? _priceCts;
    private bool _premiumLogged;
    private decimal _lastPushedRate = decimal.MinValue;

    /// <summary>当前币种已知的结算间隔（由 ExchangeManager 设置，用于智能窗口判断）</summary>
    public int CurrentIntervalHours { get; set; } = 8;

    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

    public BybitWs(IWebProxy? proxy = null, SettlementPollConfig? settleConfig = null)
        : base("BIT", "wss://stream.bybit.com/v5/public/linear", proxy)
    {
        _settleConfig = settleConfig;
        _bybitHttp.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    public void Connect(string symbol)
    {
        _currentSymbol = symbol;
        _lastNextFundingTime = 0;
        _lastInstrumentIntervalHours = CurrentIntervalHours;
        _priceCts?.Cancel();
        _priceCts = new CancellationTokenSource();
        _ = ConnectAsync(symbol);
        _ = PollPriceAsync(symbol, _priceCts.Token);
    }

    protected override async Task SubscribeAsync(string symbol)
    {
        var pair = symbol.ToUpperInvariant() + "USDT";
        await SendAsync($"{{\"op\":\"subscribe\",\"args\":[\"tickers.{pair}\"]}}");
    }

    protected override void ProcessMessage(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.TryGetProperty("topic", out var t) &&
                t.GetString()!.StartsWith("tickers."))
            {
                var data = doc.RootElement.GetProperty("data");

                if (!data.TryGetProperty("fundingRate", out var frEl)) return;
                var r = frEl.ValueKind == JsonValueKind.Number
                    ? frEl.GetRawText()
                    : frEl.GetString();
                if (decimal.TryParse(r, out var raw))
                {
                    var parsed = ParseRate(raw);
                    if (parsed != _lastPushedRate)
                    {
                        _lastPushedRate = parsed;
                        RaiseRate(_currentSymbol, parsed);
                    }
                }

                ExtractInstrumentInfo(data);
            }
        }
        catch (Exception ex) { RaiseLog($"[BIT] 解析异常: {ex.Message} | 原始: {message.Substring(0, Math.Min(200, message.Length))}"); }
    }

    private void ExtractInstrumentInfo(JsonElement data)
    {
        if (!data.TryGetProperty("nextFundingTime", out var nft)) return;
        var nftStr = nft.ValueKind == JsonValueKind.String
            ? nft.GetString()
            : nft.GetRawText();
        if (string.IsNullOrEmpty(nftStr) || !long.TryParse(nftStr, out var nextMs)) return;
        if (_lastNextFundingTime > 0 && nextMs != _lastNextFundingTime)
        {
            var intervalHours = (int)Math.Abs((nextMs - _lastNextFundingTime) / 3600000);
            // 只在新间隔与上次不同时触发
            if (intervalHours > 0 && intervalHours <= 24 && intervalHours != _lastInstrumentIntervalHours)
            {
                _lastInstrumentIntervalHours = intervalHours;
                decimal? cap = null;
                if (data.TryGetProperty("upperFundingRate", out var ufr))
                {
                    var capStr = ufr.ValueKind == JsonValueKind.Number
                        ? ufr.GetRawText()
                        : ufr.GetString();
                    if (decimal.TryParse(capStr, out var val))
                        cap = Math.Round(val * 100, 2);
                }
                _settleCollectedHour = DateTime.Now.Hour; RaiseLog("[BIT] 结算周期已变更，本小时停止采集");
                OnInstrumentInfoUpdated?.Invoke("BIT", intervalHours, cap);
            }
        }
        _lastNextFundingTime = nextMs;
    }

    private async Task PollPriceAsync(string symbol, CancellationToken ct)
    {
        var pair = symbol.ToUpperInvariant() + "USDT";
        var url = "https://api.bybit.com/v5/market/tickers?category=linear&symbol=" + pair;
        RaiseLog("[BIT溢价] 开始轮询 " + url);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var httpResp = await _bybitHttp.GetAsync(url, ct);
                var resp = await httpResp.Content.ReadAsStringAsync(ct);
                if (!httpResp.IsSuccessStatusCode) { RaiseLog("[BIT溢价] HTTP " + (int)httpResp.StatusCode + ": " + resp.Substring(0, Math.Min(200, resp.Length))); await Task.Delay(3000, ct); continue; }
                using var doc = JsonDocument.Parse(resp);
                var root = doc.RootElement;
                if (root.TryGetProperty("retCode", out var rc) && rc.GetInt32() == 0 &&
                    root.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("list", out var list) && list.GetArrayLength() > 0)
                {
                    var item = list[0];
                    if (item.TryGetProperty("markPrice", out var mp) &&
                        item.TryGetProperty("indexPrice", out var ip))
                    {
                        var mpStr = mp.GetString();
                        var ipStr = ip.GetString();
                        if (mpStr != null && ipStr != null &&
                            decimal.TryParse(mpStr, out var mark) &&
                            decimal.TryParse(ipStr, out var index))
                        {
                            if (!_premiumLogged) { RaiseLog("[BIT溢价] 首次收到 mark=" + mark + " index=" + index); _premiumLogged = true; }
                            OnPriceUpdated?.Invoke("BIT", mark, index);
                        }
                    }
                } else { RaiseLog("[BIT溢价] 无数据 " + resp.Substring(0, Math.Min(200, resp.Length))); }

                // 按配置轮询资金费结算周期
                if (_settleConfig?.Enabled == true)
                {
                    var inWindow = IsInSettleWindow();
                    if (inWindow && !_wasInSettleWindow) RaiseLog("[BIT] 结算周期采集开始");
                    else if (!inWindow && _wasInSettleWindow) RaiseLog("[BIT] 结算周期采集结束");
                    _wasInSettleWindow = inWindow;
                    if (inWindow)
                    {
                        try
                        {
                            var infoUrl = "https://api.bybit.com/v5/market/instruments-info?category=linear&symbol=" + pair;
                            var infoResp = await _bybitHttp.GetStringAsync(infoUrl, ct);
                            using var infoDoc = JsonDocument.Parse(infoResp);
                            if (infoDoc.RootElement.TryGetProperty("result", out var infoResult) &&
                                infoResult.TryGetProperty("list", out var infoList) && infoList.GetArrayLength() > 0)
                            {
                                var info = infoList[0];
                                if (info.TryGetProperty("fundingInterval", out var fi))
                                {
                                    var intervalHours = fi.GetInt32() / 60;
                                    if (intervalHours > 0 && intervalHours <= 24 && intervalHours != _lastInstrumentIntervalHours)
                                    {
                                        _lastInstrumentIntervalHours = intervalHours;
                                        decimal? cap = null;
                                        if (info.TryGetProperty("upperFundingRate", out var ufr))
                                        {
                                            var capStr = ufr.ValueKind == JsonValueKind.Number ? ufr.GetRawText() : ufr.GetString();
                                            if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
                                        }
                                        _settleCollectedHour = DateTime.Now.Hour; RaiseLog("[BIT] 结算周期已变更，本小时停止采集");
                                        OnInstrumentInfoUpdated?.Invoke("BIT", intervalHours, cap);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }

                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { RaiseLog("[BIT溢价] 异常: " + ex.GetType().Name + " — " + ex.Message); try { await Task.Delay(3000, ct); } catch { return; } }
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