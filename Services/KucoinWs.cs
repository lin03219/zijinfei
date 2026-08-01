using System;
using System.Net;
using System.Net.Http;
using FundingRateMonitor.Models;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

public class KucoinWs : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly RestPoller _restPoller;
    private string _currentPair = string.Empty;
    private readonly IWebProxy? _proxy;
    private bool _disposed;
    private decimal _lastRate = decimal.MinValue;
    private int _lastGranularityHours;
    private decimal? _lastCap;
    private CancellationTokenSource? _priceCts;
    private bool _premiumLogged;
    private readonly SettlementPollConfig? _settleConfig;
    private bool _wasInSettleWindow;
    private readonly int _premiumIntervalMs = 3000;
    private readonly int _fundingRateIntervalMs = 1000;
    private int _settleCollectedHour = -1;
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 20,
        PooledConnectionLifetime = TimeSpan.Zero
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    static KucoinWs()
    {
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    /// <summary>当前币种已知的结算间隔（由 ExchangeManager 设置，用于智能窗口判断）</summary>
    public int CurrentIntervalHours { get; set; } = 8;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;
    public event Action<string, int, decimal?>? OnInstrumentInfoUpdated;
    public event Action<string, decimal, decimal>? OnPriceUpdated;

    public KucoinWs(IWebProxy? proxy = null, SettlementPollConfig? settleConfig = null, double premiumIntervalSeconds = 3.0, double fundingRateIntervalSeconds = 1.0)
    {
        _proxy = proxy;
        _settleConfig = settleConfig;
        _premiumIntervalMs = Math.Max(1000, (int)(premiumIntervalSeconds * 1000));
        _fundingRateIntervalMs = Math.Max(500, (int)(fundingRateIntervalSeconds * 1000));
        _restPoller = new RestPoller("KU-REST", proxy);
        _restPoller.OnRateReceived += (rate, _) =>
        {
            TryPushRate(rate);
        };
    }

    public void Connect(string symbol)
    {
        _currentPair = symbol.ToUpperInvariant() + "USDTM";
        _lastRate = decimal.MinValue;
        _lastGranularityHours = CurrentIntervalHours;          // 初始化：用当前已知间隔作为基准
        _lastCap = null;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        StartRestPoller();
        _priceCts?.Cancel();
        _priceCts = new CancellationTokenSource();
        _ = LoopAsync(_cts.Token);
        _ = PollPriceAsync(symbol, _priceCts.Token);
    }

    private void StartRestPoller()
    {
        _restPoller.Start(_currentPair,
            "https://api-futures.kucoin.com/api/v1/funding-rate/{0}/current",
            doc =>
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("code", out var c) && c.GetString() == "200000" &&
                    root.TryGetProperty("data", out var data))
                {
                    // 提取结算周期和上限（仅在采集窗口内检查，智能匹配结算整点）
                    if (_settleConfig?.Enabled == true && IsInSettleWindow())
                        ExtractInstrumentInfo(data);

                    if (data.TryGetProperty("value", out var v))
                    {
                        var str = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                        if (!string.IsNullOrEmpty(str) && decimal.TryParse(str,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var raw))
                        {
                            return Math.Round(raw * 100, 4);
                        }
                    }
                }
                return null;
            }, initialIntervalMs: _fundingRateIntervalMs);
    }

    private void ExtractInstrumentInfo(JsonElement data)
    {
        int intervalHours = 0;
        if (data.TryGetProperty("granularity", out var g) && g.TryGetInt64(out var ms))
            intervalHours = (int)(ms / 3600000);

        decimal? cap = null;
        if (data.TryGetProperty("fundingRateCap", out var c1))
        {
            cap = Math.Round(c1.GetDecimal() * 100, 2);
        }

        if (intervalHours > 0 && intervalHours <= 24)
        {
            if (intervalHours != _lastGranularityHours || cap != _lastCap)
            {
                _lastGranularityHours = intervalHours;
                _lastCap = cap;
                _settleCollectedHour = DateTime.Now.Hour; RaiseLog("[KU] 结算周期已变更，本小时停止采集");
                OnInstrumentInfoUpdated?.Invoke("KU", intervalHours, cap);
            }
        }
    }

    private void TryPushRate(decimal rate)
    {
        if (rate != _lastRate)
        {
            _lastRate = rate;
            OnFundingRateUpdated?.Invoke(_currentPair, rate, null);
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        _wasInSettleWindow = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tokenResp = await _http.PostAsync(
                    "https://api-futures.kucoin.com/api/v1/bullet-public",
                    new StringContent("{}", Encoding.UTF8, "application/json"),
                    ct);
                var tokenJson = await tokenResp.Content.ReadAsStringAsync(ct);
                using var tokenDoc = JsonDocument.Parse(tokenJson);
                var tokenData = tokenDoc.RootElement.GetProperty("data");

                var token = tokenData.GetProperty("token").GetString();
                var endpoint = tokenData.GetProperty("instanceServers")[0]
                    .GetProperty("endpoint").GetString();
                var pingInterval = tokenData.GetProperty("instanceServers")[0]
                    .GetProperty("pingInterval").GetInt32();

                var wsUrl = endpoint + "?token=" + token;

                _ws?.Dispose();
                _ws = new ClientWebSocket();
                _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                if (_proxy != null) _ws.Options.Proxy = _proxy;

                await _ws.ConnectAsync(new Uri(wsUrl), ct);
                RaiseLog("[KU] ✓ WebSocket 已连接");

                // 订阅合约资金费率快照
                await SendAsync("{\"id\":1,\"type\":\"subscribe\",\"topic\":\"/contractMarket/level2Depths:" + _currentPair + "\"}", ct);

                var buffer = new byte[16384];
                var leftover = new StringBuilder();

                while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        RaiseLog("[KU] 服务器关闭");
                        break;
                    }

                    leftover.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (!result.EndOfMessage) continue;

                    var msg = leftover.ToString();
                    leftover.Clear();
                    ProcessSnapshot(msg);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                RaiseLog($"[KU] WebSocket 断开: {ex.Message}，3秒后重连");
                try { await Task.Delay(3000, ct); } catch { return; }
            }
        }
    }

    private void ProcessSnapshot(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var t) && t.GetString() == "message" &&
                root.TryGetProperty("data", out var data))
            {
                // Parse level2 depth for mark/index price
                // Not needed for interval detection but kept for existing functionality
            }
        }
        catch (Exception ex) { RaiseLog($"[KU] 快照解析异常: {ex.Message} | 原始: {message.Substring(0, Math.Min(200, message.Length))}"); }
    }

    private async Task SendAsync(string message, CancellationToken ct)
    {
        if (_ws?.State == WebSocketState.Open)
        {
            var bytes = Encoding.UTF8.GetBytes(message);
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
    }

    private void RaiseLog(string msg) => OnLog?.Invoke(msg);

    private async Task PollPriceAsync(string symbol, CancellationToken ct)
    {
        var pair = symbol.ToUpperInvariant() + "USDTM";
        var url = "https://api-futures.kucoin.com/api/v1/contracts/" + pair;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var resp = await _http.GetStringAsync(url, ct);
                using var doc = JsonDocument.Parse(resp);
                var root = doc.RootElement;
                if (root.TryGetProperty("code", out var c) && c.GetString() == "200000" &&
                    root.TryGetProperty("data", out var data))
                {
                    decimal? mark = null, index = null;
                    if (data.TryGetProperty("markPrice", out var mp))
                    {
                        if (mp.ValueKind == JsonValueKind.Number)
                            mark = mp.GetDecimal();
                        else if (decimal.TryParse(mp.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mv))
                            mark = mv;
                    }
                    if (data.TryGetProperty("indexPrice", out var ip))
                    {
                        if (ip.ValueKind == JsonValueKind.Number)
                            index = ip.GetDecimal();
                        else if (decimal.TryParse(ip.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var iv))
                            index = iv;
                    }
                    if (mark.HasValue && index.HasValue)
                    {
                        if (!_premiumLogged) { RaiseLog("[KU溢价] 首次收到 mark=" + mark.Value + " index=" + index.Value); _premiumLogged = true; }
                        OnPriceUpdated?.Invoke("KU", mark.Value, index.Value);
                    }

                    // 按配置提取结算周期（受时间窗口限制）
                    if (_settleConfig?.Enabled == true)
                    {
                        var inWindow = IsInSettleWindow();
                        if (inWindow && !_wasInSettleWindow) RaiseLog("[KU] 结算周期采集开始");
                        else if (!inWindow && _wasInSettleWindow) RaiseLog("[KU] 结算周期采集结束");
                        _wasInSettleWindow = inWindow;
                        if (inWindow)
                        {
                            if (data.TryGetProperty("fundingRateGranularity", out var frg) && frg.TryGetInt64(out var gMs))
                            {
                                var ih = (int)(gMs / 3600000);
                                if (ih > 0 && ih <= 24 && ih != _lastGranularityHours)
                                {
                                    _lastGranularityHours = ih;
                                    _settleCollectedHour = DateTime.Now.Hour; RaiseLog("[KU] 结算周期已变更，本小时停止采集");
                                    OnInstrumentInfoUpdated?.Invoke("KU", ih, _lastCap);
                                }
                            }
                        }
                    }
                }
                await Task.Delay(_premiumIntervalMs, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { RaiseLog($"[KU溢价] 异常: {ex.Message}"); await Task.Delay(3000, ct); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _restPoller.Dispose();
        try { _ws?.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(2000); } catch { }
        _ws?.Dispose();
        _cts?.Dispose();
    }

    private bool IsInSettleWindow()
    {
        if (_settleConfig == null) return false;
        // 1小时间隔：不采集
        if (CurrentIntervalHours == 1) return false;
        if (_settleCollectedHour == DateTime.Now.Hour) return false;
        if (!_settleConfig.StartMinute.HasValue || !_settleConfig.EndMinute.HasValue) return true;
        var now = DateTime.Now;
        var startTotal = _settleConfig.StartMinute.Value * 60 + (_settleConfig.StartSecond ?? 0);
        var endTotal = _settleConfig.EndMinute.Value * 60 + (_settleConfig.EndSecond ?? 0);
        var nowTotal = now.Minute * 60 + now.Second;
        // 智能窗口：只在币种结算整点的窗口内检查
        if (CurrentIntervalHours > 0 && now.Hour % CurrentIntervalHours != 0)
            return false;
        return nowTotal >= startTotal && nowTotal <= endTotal;
    }
}