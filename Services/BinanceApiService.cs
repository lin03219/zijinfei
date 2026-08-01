using System.Net.Http;
using System.Text.Json;

using System.Net.Http.Json;

namespace FundingRateMonitor.Services;

/// <summary>币安 16 路数据并行获取</summary>
public class BinanceApiService
{
    private static readonly HttpClient _spot = new()
    {
        BaseAddress = new Uri("https://api.binance.com"),
        Timeout = TimeSpan.FromSeconds(12)
    };
    private static readonly HttpClient _fapi = new()
    {
        BaseAddress = new Uri("https://fapi.binance.com"),
        Timeout = TimeSpan.FromSeconds(12)
    };

    /// <summary>并行获取一个币种的全部原始数据</summary>
    public async Task<BinanceRawData> FetchAsync(string symbol, CancellationToken ct = default)
    {
        var sym = symbol.ToUpperInvariant();
        var data = new BinanceRawData();

        var tasks = new List<Task>
        {
            Get(_spot, $"/api/v3/ticker/24hr?symbol={sym}USDT",                             j => data.Ticker        = j, ct),
            Get(_spot, $"/api/v3/klines?symbol={sym}USDT&interval=1h&limit=100",            j => data.K1            = j, ct),
            Get(_spot, $"/api/v3/klines?symbol={sym}USDT&interval=4h&limit=100",            j => data.K4            = j, ct),
            Get(_spot, $"/api/v3/klines?symbol={sym}USDT&interval=15m&limit=100",           j => data.K15           = j, ct),
            Get(_spot, $"/api/v3/klines?symbol={sym}USDT&interval=8h&limit=60",             j => data.K8            = j, ct),
            Get(_spot, $"/api/v3/depth?symbol={sym}USDT&limit=20",                          j => data.Depth         = j, ct),
            Get(_fapi, $"/fapi/v1/fundingRate?symbol={sym}USDT&limit=10",                   j => data.FundingRates  = j, ct),
            Get(_fapi, $"/fapi/v1/openInterest?symbol={sym}USDT",                           j => data.OpenInterest  = j, ct),
            Get(_fapi, $"/fapi/v1/ticker/24hr?symbol={sym}USDT",                            j => data.FuturesTicker = j, ct),
            Get(_fapi, $"/futures/data/openInterestHist?symbol={sym}USDT&period=30m&limit=4",        j => data.OiHist        = j, ct),
            Get(_fapi, $"/futures/data/topLongShortAccountRatio?symbol={sym}USDT&period=15m&limit=12", j => data.AccountRatio  = j, ct),
            Get(_fapi, $"/futures/data/topLongShortPositionRatio?symbol={sym}USDT&period=15m&limit=12", j => data.PositionRatio = j, ct),
            Get(_fapi, $"/futures/data/takerlongshortRatio?symbol={sym}USDT&period=15m&limit=12",      j => data.TakerVolume   = j, ct),
            Get(_fapi, $"/fapi/v1/premiumIndex?symbol={sym}USDT",                           j => data.Premium       = j, ct),
            Get(_fapi, $"/fapi/v1/klines?symbol={sym}USDT&interval=1h&limit=24",              j => data.FuturesKlines  = j, ct),
        };

        
            var btcTask  = Get(_spot, "/api/v3/klines?symbol=BTCUSDT&interval=1h&limit=100", j => data.BtcKlines  = j, ct);
        var fundTask = Get(_fapi, "/fapi/v1/fundingInfo",                                 j => data.FundingInfo = j, ct);

        await Task.WhenAll(tasks);
        await Task.WhenAll(btcTask, fundTask);

        return data;
    }

    private async Task Get(HttpClient client, string url, Action<JsonElement> set, CancellationToken ct)
    {
        try
        {
            var resp = await client.GetAsync(url, ct);
            var doc  = await resp.Content.ReadFromJsonAsync<JsonDocument>(ct);
            set(doc!.RootElement);
        }
        catch { /* 单接口失败不影响整体 */ }
    }
}

/// <summary>API 原始数据容器</summary>
public class BinanceRawData
{
    public JsonElement? Ticker        { get; set; }
    public JsonElement? K1            { get; set; }
    public JsonElement? K4            { get; set; }
    public JsonElement? K8            { get; set; }
    public JsonElement? K15           { get; set; }
    public JsonElement? Depth         { get; set; }
    public JsonElement? FundingRates  { get; set; }
    public JsonElement? OpenInterest  { get; set; }
    public JsonElement? FuturesTicker { get; set; }
    public JsonElement? OiHist        { get; set; }
    public JsonElement? AccountRatio  { get; set; }
    public JsonElement? PositionRatio { get; set; }
    public JsonElement? TakerVolume   { get; set; }
    public JsonElement? Premium       { get; set; }
    public JsonElement? BtcKlines     { get; set; }
    public JsonElement? FundingInfo   { get; set; }
    public JsonElement? FuturesKlines  { get; set; }
}