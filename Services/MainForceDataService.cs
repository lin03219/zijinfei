using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 主力分析数据层：只拉币安公开 REST（无需 Key），8 个端点。
/// 与现有 BinanceApiService 同一套做法 —— 不显式设代理，走 Windows 系统代理。
/// 权重账：现货 4（日线）+ 2（24h）= 6；合约 2（基差）+ 1（OI）+ 0 + 0 + 0 + 0 = 3；合计约 9。
/// </summary>
public class MainForceDataService
{
    private static readonly HttpClient _spot = new()
    {
        BaseAddress = new Uri("https://api.binance.com"),
        Timeout = TimeSpan.FromSeconds(20)
    };
    private static readonly HttpClient _fapi = new()
    {
        BaseAddress = new Uri("https://fapi.binance.com"),
        Timeout = TimeSpan.FromSeconds(20)
    };

    public async Task<MainForceRawData> FetchAsync(string symbol, CancellationToken ct = default)
    {
        var sym = symbol.ToUpperInvariant().Trim();
        var data = new MainForceRawData();

        var tasks = new List<Task>
        {
            Get(_spot, $"/api/v3/klines?symbol={sym}USDT&interval=1d&limit=1000",                    j => data.SpotDaily     = j, ct),
            Get(_spot, $"/api/v3/ticker/24hr?symbol={sym}USDT",                                     j => data.SpotTicker    = j, ct),
            Get(_fapi, $"/fapi/v1/premiumIndex?symbol={sym}USDT",                                   j => data.Premium       = j, ct),
            Get(_fapi, $"/fapi/v1/openInterest?symbol={sym}USDT",                                   j => data.OpenInterest  = j, ct),
            Get(_fapi, $"/futures/data/openInterestHist?symbol={sym}USDT&period=4h&limit=180",      j => data.OiHist        = j, ct),
            Get(_fapi, $"/futures/data/topLongShortPositionRatio?symbol={sym}USDT&period=4h&limit=180", j => data.PositionRatio = j, ct),
            Get(_fapi, $"/fapi/v1/fundingRate?symbol={sym}USDT&limit=1",                            j => data.FundingRate   = j, ct),
            Get(_fapi, "/fapi/v1/fundingInfo",                                                      j => data.FundingInfo   = j, ct),
        };

        await Task.WhenAll(tasks);
        return data;
    }

    private async Task Get(HttpClient client, string url, Action<JsonElement> set, CancellationToken ct)
    {
        try
        {
            var resp = await client.GetAsync(url, ct);
            var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(ct);
            if (doc != null) set(doc.RootElement);
        }
        catch { /* 单接口失败不影响整体，算法里各自判空 */ }
    }
}
