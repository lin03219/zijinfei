using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

public class ExchangeInstrumentInfo
{
    public string Exchange { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public int FundingIntervalHours { get; set; } = 8;
    public decimal? FundingRateCap { get; set; }
    public bool Exists { get; set; }
}

public class ExchangeInfoService
{
    private static Dictionary<string, (int Interval, decimal? Cap)>? _binanceCache;
    private static DateTime _binanceCacheTime = DateTime.MinValue;
    private static readonly TimeSpan _binanceCacheTtl = TimeSpan.FromHours(2);
    private static readonly object _binanceCacheLock = new();

    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 10,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    static ExchangeInfoService()
    {
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    public async Task<List<ExchangeInstrumentInfo>> FetchAllAsync(string symbol, HashSet<string> enabledExchanges)
    {
        var results = new List<ExchangeInstrumentInfo>();
        symbol = symbol.ToUpperInvariant();

        var tasks = new List<Task<ExchangeInstrumentInfo?>>();
        if (enabledExchanges.Contains("币安")) tasks.Add(FetchBinanceAsync(symbol));
        if (enabledExchanges.Contains("BIT")) tasks.Add(FetchBybitAsync(symbol));
        if (enabledExchanges.Contains("OK")) tasks.Add(FetchOkxAsync(symbol));
        if (enabledExchanges.Contains("KU")) tasks.Add(FetchKucoinAsync(symbol));

        var fetched = await Task.WhenAll(tasks);
        foreach (var info in fetched)
            if (info != null) results.Add(info);

        return results;
    }

    private async Task<ExchangeInstrumentInfo?> FetchBinanceAsync(string symbol)
    {
        try
        {
            var pair = symbol + "USDT";

            // 先查缓存
            lock (_binanceCacheLock)
            {
                if (_binanceCache != null && (DateTime.Now - _binanceCacheTime) < _binanceCacheTtl)
                {
                    if (_binanceCache.TryGetValue(pair, out var cached))
                        return new ExchangeInstrumentInfo
                        {
                            Exchange = "币安",
                            Symbol = pair,
                            FundingIntervalHours = cached.Interval,
                            FundingRateCap = cached.Cap ?? 0.75m,
                            Exists = true
                        };
                    return null; // 缓存中有全部数据但无此币种
                }
            }

            // 缓存过期或不存在，拉取全量并缓存
            var resp = await _http.GetAsync("https://fapi.binance.com/fapi/v1/fundingInfo");
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var newCache = new Dictionary<string, (int Interval, decimal? Cap)>();
            ExchangeInstrumentInfo? result = null;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("symbol", out var symEl)) continue;
                var sym = symEl.GetString();
                if (string.IsNullOrEmpty(sym)) continue;

                var interval = 8;
                if (el.TryGetProperty("fundingIntervalHours", out var fi))
                    interval = fi.GetInt32();

                decimal? cap = null;
                if (el.TryGetProperty("adjustedFundingRateCap", out var c))
                {
                    var capStr = c.GetString();
                    if (decimal.TryParse(capStr, out var val))
                        cap = Math.Round(val * 100, 2);
                }

                newCache[sym] = (interval, cap);

                if (sym == pair)
                    result = new ExchangeInstrumentInfo
                    {
                        Exchange = "币安",
                        Symbol = pair,
                        FundingIntervalHours = interval,
                        FundingRateCap = cap ?? 0.75m,
                        Exists = true
                    };
            }

            lock (_binanceCacheLock)
            {
                _binanceCache = newCache;
                _binanceCacheTime = DateTime.Now;
            }

            return result;
        }
        catch { return null; }
    }

    private async Task<ExchangeInstrumentInfo?> FetchBybitAsync(string symbol)
    {
        try
        {
            var pair = symbol + "USDT";
            var resp = await _http.GetAsync(
                "https://api.bybit.com/v5/market/instruments-info?category=linear&symbol=" + pair);
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var list = doc.RootElement.GetProperty("result").GetProperty("list");
            if (list.GetArrayLength() == 0) return null;

            var item = list[0];

            // 过滤下架合约
            if (item.TryGetProperty("status", out var st) && st.GetString() != "Trading")
                return null;
            var interval = 8;
            if (item.TryGetProperty("fundingInterval", out var fi))
                interval = fi.GetInt32() / 60;

            decimal? cap = null;
            if (item.TryGetProperty("upperFundingRate", out var capEl))
            {
                var capStr = capEl.GetString();
                if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
            }

            return new ExchangeInstrumentInfo
            {
                Exchange = "BIT",
                Symbol = pair,
                FundingIntervalHours = interval,
                FundingRateCap = cap ?? 0.75m,
                Exists = true
            };
        }
        catch { return null; }
    }

    private async Task<ExchangeInstrumentInfo?> FetchOkxAsync(string symbol)
    {
        try
        {
            var instId = symbol + "-USDT-SWAP";
            var resp = await _http.GetAsync(
                "https://www.okx.com/api/v5/public/funding-rate?instId=" + instId);
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var dataArr = doc.RootElement.GetProperty("data");
            if (dataArr.GetArrayLength() == 0) return null;

            var data = dataArr[0];

            var interval = 8;
            if (data.TryGetProperty("fundingTime", out var ft) &&
                data.TryGetProperty("nextFundingTime", out var nft))
            {
                var diffMs = long.Parse(nft.GetString()!) - long.Parse(ft.GetString()!);
                if (diffMs > 0)
                    interval = (int)(diffMs / 3600000);
            }

            decimal? cap = 1.00m;
            if (data.TryGetProperty("maxFundingRate", out var mc))
            {
                var capStr = mc.GetString();
                if (decimal.TryParse(capStr, out var val))
                    cap = Math.Round(val * 100, 2);
            }

            return new ExchangeInstrumentInfo
            {
                Exchange = "OK",
                Symbol = instId,
                FundingIntervalHours = interval,
                FundingRateCap = cap,
                Exists = true
            };
        }
        catch { return null; }
    }

    private async Task<ExchangeInstrumentInfo?> FetchKucoinAsync(string symbol)
    {
        try
        {
            var pair = symbol + "USDTM";
            var resp = await _http.GetAsync(
                "https://api-futures.kucoin.com/api/v1/contracts/" + pair);
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");

            // 过滤非活跃合约
            if (data.TryGetProperty("status", out var kst) && kst.GetString() != "Open")
                return null;

            var interval = 8;
            if (data.TryGetProperty("fundingRateGranularity", out var fi))
                interval = fi.GetInt32() / 3600000;

            decimal? cap = null;
            if (data.TryGetProperty("fundingRateCap", out var c1))
            {
                cap = Math.Round(c1.GetDecimal() * 100, 2);
            }
            else if (data.TryGetProperty("fundingFeeRateCap", out var c2))
            {
                var capStr = c2.GetString();
                if (decimal.TryParse(capStr, out var val)) cap = Math.Round(val * 100, 2);
            }

            return new ExchangeInstrumentInfo
            {
                Exchange = "KU",
                Symbol = pair,
                FundingIntervalHours = interval,
                FundingRateCap = cap,
                Exists = true
            };
        }
        catch { return null; }
    }
}
