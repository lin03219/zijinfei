using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

public class RestPoller : IDisposable
{
    private readonly string _name;
    private readonly HttpClient _http;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private int _currentIntervalMs = 1000;
    private int _reqCount;
    private int _recoveryCount;
    private bool _lastStatusWasError;
    private DateTime _reqWindowStart = DateTime.Now;

    public int RequestsPerMinute { get; private set; }
    public int CurrentIntervalMs => _currentIntervalMs;

    public string Status { get; private set; } = "—";

    public event Action<string>? OnStatusChanged;
    public event Action<decimal, long>? OnRateReceived;

    public RestPoller(string name, IWebProxy? proxy = null)
    {
        _name = name;
        var handler = new HttpClientHandler { MaxConnectionsPerServer = 20 };
        if (proxy != null) handler.Proxy = proxy;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public void Start(string symbol, string url,
        Func<JsonDocument, decimal?> parseRate,
        Func<JsonDocument, long>? parseServerTime = null, int initialIntervalMs = 1000)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _currentIntervalMs = initialIntervalMs;
        _reqCount = 0;
        _recoveryCount = 0;
        _lastStatusWasError = false;
        _reqWindowStart = DateTime.Now;
        SetStatus($"✓ {_currentIntervalMs / 1000.0:F1}s");
        _ = PollLoopAsync(symbol, url, parseRate, parseServerTime, _cts.Token);
    }

    private async Task PollLoopAsync(string symbol, string url,
        Func<JsonDocument, decimal?> parseRate,
        Func<JsonDocument, long>? parseServerTime,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delayMs = _currentIntervalMs;
            try
            {
                _reqCount++;
                if ((DateTime.Now - _reqWindowStart).TotalSeconds >= 60)
                {
                    RequestsPerMinute = _reqCount;
                    _reqCount = 0;
                    _reqWindowStart = DateTime.Now;
                }

                using var resp = await _http.GetAsync(string.Format(url, symbol), ct);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    _currentIntervalMs = Math.Min(_currentIntervalMs * 2, 8000);
                    _recoveryCount = 0;
                    SetStatus($"⏸ 限流 {_currentIntervalMs / 1000.0:F0}s");
                }
                else if (resp.IsSuccessStatusCode)
                {
                    _recoveryCount++;
                    if (_currentIntervalMs > 1000 && _recoveryCount >= 1)
                    {
                        _currentIntervalMs = Math.Max(_currentIntervalMs / 2, 1000);
                        _recoveryCount = 0;
                        SetStatus($"✓ {_currentIntervalMs / 1000.0:F1}s");
                    }
                    else if (_lastStatusWasError)
                    {
                        _lastStatusWasError = false;
                        SetStatus($"✓ {_currentIntervalMs / 1000.0:F1}s");
                    }

                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var rate = parseRate(doc);
                    var serverMs = parseServerTime?.Invoke(doc) ?? 0;
                    if (rate.HasValue) OnRateReceived?.Invoke(rate.Value, serverMs);
                }
                else
                {
                    delayMs = _currentIntervalMs;
                    _lastStatusWasError = true; SetStatus($"✗ HTTP {(int)resp.StatusCode}");
                }
            }
            catch (TaskCanceledException)
            {
                _lastStatusWasError = true; SetStatus("✗ 超时");
                delayMs = 3000;
            }
            catch (HttpRequestException)
            {
                _lastStatusWasError = true; SetStatus("✗ 网络异常");
                delayMs = 3000;
            }
            catch (Exception)
            {
                _lastStatusWasError = true; SetStatus("✗ 连接失败");
                delayMs = 3000;
            }

            try { await Task.Delay(delayMs, ct); } catch { return; }
        }
    }

    private void SetStatus(string s) { Status = s; OnStatusChanged?.Invoke($"[{_name}] {s}"); }

    public void Stop() { _cts?.Cancel(); }
    public void Dispose() { if (!_disposed) { _disposed = true; _cts?.Cancel(); _http.Dispose(); } }
}
