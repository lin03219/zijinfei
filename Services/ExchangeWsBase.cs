using System;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

public abstract class ExchangeWsBase : IDisposable
{
    protected ClientWebSocket? _ws;
    protected CancellationTokenSource? _cts;
    protected readonly string _exchangeName;
    protected string _url;
    protected bool _disposed;
    private readonly IWebProxy? _proxy;
    private int _msgCount = 0;
    private DateTime _lastStats = DateTime.MinValue;

    public event Action<string, decimal, decimal?>? OnFundingRateUpdated;
    public event Action<string>? OnLog;

    protected ExchangeWsBase(string exchangeName, string url, IWebProxy? proxy = null)
    {
        _exchangeName = exchangeName;
        _url = url;
        _proxy = proxy;
    }

    protected void RaiseLog(string msg) => OnLog?.Invoke(msg);
    protected void SetUrl(string url) => _url = url;

    public virtual async Task ConnectAsync(string symbol)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _msgCount = 0;
        _lastStats = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                _ws?.Dispose();
                _ws = new ClientWebSocket();
                _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                if (_proxy != null) _ws.Options.Proxy = _proxy;

                await _ws.ConnectAsync(new Uri(_url), ct);
                RaiseLog($"[{_exchangeName}] ✓ 已连接");

                await SubscribeAsync(symbol);
                await ReceiveLoopAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                RaiseLog($"[{_exchangeName}] ✗ 断开: {ex.Message}，3秒后重连");
                try { await Task.Delay(3000, ct); } catch { return; }
            }
        }
    }

    protected abstract Task SubscribeAsync(string symbol);
    protected abstract void ProcessMessage(string message);

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16384];
        var leftover = new StringBuilder();

        try
        {
            while (_ws?.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    RaiseLog($"[{_exchangeName}] 服务器关闭");
                    return;
                }

                leftover.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;

                var msg = leftover.ToString();
                leftover.Clear();

                foreach (var line in msg.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;

                    if (trimmed.Contains("\"ping\""))
                    {
                        await SendAsync(trimmed.Replace("\"ping\"", "\"pong\""));
                        continue;
                    }

                    ProcessMessage(trimmed);
                }

                // 每秒打一次统计
                _msgCount++;
                if ((DateTime.Now - _lastStats).TotalSeconds >= 1)
                {
                    // 不频繁打日志以避免刷屏，只在 rate 没更新时偶尔打
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            RaiseLog($"[{_exchangeName}] 异常: {ex.Message}");
        }
    }

    protected async Task SendAsync(string message)
    {
        if (_ws?.State == WebSocketState.Open)
        {
            var bytes = Encoding.UTF8.GetBytes(message);
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }

    protected static decimal ParseRate(decimal raw) => Math.Round(raw * 100, 4);
    protected void RaiseRate(string symbol, decimal rate, decimal? nextRate = null)
        => OnFundingRateUpdated?.Invoke(symbol, rate, nextRate);

    public void Disconnect()
    {
        _cts?.Cancel();
        try { _ws?.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(2000); } catch { }
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
        _ws?.Dispose();
        _cts?.Dispose();
    }
}

