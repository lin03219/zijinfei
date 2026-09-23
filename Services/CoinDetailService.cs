using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FundingRateMonitor.Models;
using System.Security.Cryptography;

namespace FundingRateMonitor.Services;

public class CoinDetailService
{
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 10,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    private readonly AppConfig _config;

    static CoinDetailService()
    {
        _http.DefaultRequestHeaders.Add("User-Agent", "FundingRateMonitor/1.0");
    }

    public CoinDetailService(AppConfig? config = null)
    {
        _config = config ?? new AppConfig();
    }

    public async Task<List<CoinDetailRow>> FetchAllAsync(string symbol)
    {
        var rows = new List<CoinDetailRow>();
        var sym = symbol.ToUpperInvariant();
        var tasks = new[] { FetchBinanceAsync(sym), FetchBybitAsync(sym), FetchOkxAsync(sym), FetchKucoinAsync(sym), FetchGateAsync(sym), FetchBitgetAsync(sym) };
        var results = await Task.WhenAll(tasks);
        foreach (var r in results) if (r != null) rows.Add(r);
        return rows;
    }

    // ==================== 币安 ====================
    private async Task<CoinDetailRow?> FetchBinanceAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "币安" };
        try
        {
            var pair = symbol + "USDT";
            var ftResp = await _http.GetStringAsync($"https://fapi.binance.com/fapi/v1/ticker/24hr?symbol={pair}");
            using var ft = JsonDocument.Parse(ftResp);
            var fd = ft.RootElement;
            if (fd.TryGetProperty("quoteVolume", out var qv)) row.ContractVolume = FormatVol(qv.GetString());
            if (fd.TryGetProperty("lastPrice", out var flp)) row.MarkPrice = flp.GetString() ?? "--";

            double oiVal = 0, mpVal = 0;
            try
            {
                var oiResp = await _http.GetStringAsync($"https://fapi.binance.com/fapi/v1/openInterest?symbol={pair}");
                using var oi = JsonDocument.Parse(oiResp);
                if (oi.RootElement.TryGetProperty("openInterest", out var oiv) &&
                    double.TryParse(oiv.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out oiVal) &&
                    double.TryParse(row.MarkPrice, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mpVal))
                    row.OpenInterest = FormatVol((oiVal * mpVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { row.OpenInterest = "--"; }
            // 官方账户多空比（多/空占比，非估算）
            try
            {
                var lsResp = await _http.GetStringAsync($"https://fapi.binance.com/futures/data/globalLongShortAccountRatio?symbol={pair}&period=5m&limit=1");
                using var lsDoc = JsonDocument.Parse(lsResp);
                if (lsDoc.RootElement.ValueKind == JsonValueKind.Array && lsDoc.RootElement.GetArrayLength() > 0)
                {
                    var lsItem = lsDoc.RootElement[0];
                    if (lsItem.TryGetProperty("longAccount", out var la) && lsItem.TryGetProperty("shortAccount", out var sa) &&
                        decimal.TryParse(la.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var longPct) &&
                        decimal.TryParse(sa.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var shortPct))
                    {
                        row.OiLongShort = (longPct * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%/" +
                                          (shortPct * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";
                    }
                }
            }
            catch { }

            try
            {
                var spResp = await _http.GetStringAsync($"https://api.binance.com/api/v3/ticker/24hr?symbol={pair}");
                using var sp = JsonDocument.Parse(spResp);
                var sd = sp.RootElement;
                if (sd.TryGetProperty("quoteVolume", out var sqv)) row.SpotVolume = FormatVol(sqv.GetString());
                if (sd.TryGetProperty("lastPrice", out var slp)) row.SpotPrice = slp.GetString() ?? "--";
            }
            catch { }

            await FetchBinancePrivateAsync(symbol, row);
        }
        catch { return null; }
        return row;
    }

    private async Task FetchBinancePrivateAsync(string symbol, CoinDetailRow row)
    {
        var hasKey = !string.IsNullOrEmpty(_config.BinanceApiKey) && !string.IsNullOrEmpty(_config.BinanceApiSecret);

        if (hasKey)
        {
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
                var q = "timestamp=" + ts;
                var sign = HmacSha256(q, _config.BinanceApiSecret);
                var req = new HttpRequestMessage(HttpMethod.Get, "https://api.binance.com/sapi/v1/margin/isolated/allPairs?" + q + "&signature=" + sign);
                req.Headers.Add("X-MBX-APIKEY", _config.BinanceApiKey);
                var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    bool found = false;
                    foreach (var el in doc.RootElement.EnumerateArray())
                        if (el.TryGetProperty("symbol", out var s) && s.GetString() == symbol + "USDT") { found = true; break; }
                    row.IsolatedMargin = found ? "\u221a" : "";
                }
            }
            catch { }

            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
                var q = "timestamp=" + ts;
                var sign = HmacSha256(q, _config.BinanceApiSecret);
                var req = new HttpRequestMessage(HttpMethod.Get, "https://api.binance.com/sapi/v1/margin/allPairs?" + q + "&signature=" + sign);
                req.Headers.Add("X-MBX-APIKEY", _config.BinanceApiKey);
                var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    bool found = false;
                    foreach (var el in doc.RootElement.EnumerateArray())
                        if (el.TryGetProperty("symbol", out var s) && s.GetString() == symbol + "USDT") { found = true; break; }
                    row.CrossMargin = found ? "\u221a" : "";
                }
            }
            catch { }

            // 充提状态 — 按 networkList 链分组
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
                var q = "timestamp=" + ts;
                var sign = HmacSha256(q, _config.BinanceApiSecret);
                var req = new HttpRequestMessage(HttpMethod.Get, "https://api.binance.com/sapi/v1/capital/config/getall?" + q + "&signature=" + sign);
                req.Headers.Add("X-MBX-APIKEY", _config.BinanceApiKey);
                var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("coin", out var c) && c.GetString()?.ToUpper() == symbol)
                        {
                            var depOn = new List<string>(); var depOff = new List<string>();
                            var wdOn = new List<string>(); var wdOff = new List<string>();
                            if (el.TryGetProperty("networkList", out var nl))
                            {
                                foreach (var net in nl.EnumerateArray())
                                {
                                    var name = net.TryGetProperty("network", out var n) ? n.GetString() ?? "?" : "?";
                                    bool de = net.TryGetProperty("depositEnable", out var dv) && dv.GetBoolean();
                                    bool we = net.TryGetProperty("withdrawEnable", out var wv) && wv.GetBoolean();
                                    if (de) depOn.Add(name); else depOff.Add(name);
                                    if (we) wdOn.Add(name); else wdOff.Add(name);
                                }
                            }
                            row.DepositOn = FormatChains(depOn);
                            row.DepositOff = FormatChains(depOff);
                            row.WithdrawOn = FormatChains(wdOn);
                            row.WithdrawOff = FormatChains(wdOff);
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        if (!hasKey) { row.CrossMargin = "需API"; row.IsolatedMargin = "需API"; row.DepositOn = "需API"; row.DepositOff = "需API"; row.WithdrawOn = "需API"; row.WithdrawOff = "需API"; }
    }

    // ==================== BIT (Bybit) ====================
    private async Task<CoinDetailRow?> FetchBybitAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "BIT" };
        try
        {
            var pair = symbol + "USDT";
            var resp = await _http.GetStringAsync("https://api.bybit.com/v5/market/tickers?category=linear&symbol=" + pair);
            using var doc = JsonDocument.Parse(resp);
            var list = doc.RootElement.GetProperty("result").GetProperty("list");
            if (list.GetArrayLength() == 0) return null;
            var d = list[0];
            if (d.TryGetProperty("turnover24h", out var t)) row.ContractVolume = FormatVol(t.GetString());
            else if (d.TryGetProperty("volume24h", out var v)) row.ContractVolume = FormatVol(v.GetString());
            if (d.TryGetProperty("openInterest", out var oi) &&
                double.TryParse(oi.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var oiVal) &&
                d.TryGetProperty("markPrice", out var mp) &&
                double.TryParse(mp.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mpVal))
                row.OpenInterest = FormatVol((oiVal * mpVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            else row.OpenInterest = "--";
            if (d.TryGetProperty("markPrice", out var mpElem)) row.MarkPrice = mpElem.GetString();

            // 官方账户多空比（多/空占比，非估算）
            try
            {
                var lsResp = await _http.GetStringAsync("https://api.bybit.com/v5/market/account-ratio?category=linear&symbol=" + pair + "&period=5min");
                using var lsDoc = JsonDocument.Parse(lsResp);
                if (lsDoc.RootElement.TryGetProperty("result", out var r) &&
                    r.TryGetProperty("list", out var lsList) && lsList.GetArrayLength() > 0)
                {
                    var lsItem = lsList[0];
                    if (lsItem.TryGetProperty("buyRatio", out var br) && lsItem.TryGetProperty("sellRatio", out var sr) &&
                        decimal.TryParse(br.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var longPct) &&
                        decimal.TryParse(sr.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var shortPct))
                    {
                        row.OiLongShort = (longPct * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%/" +
                                          (shortPct * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";
                    }
                }
            }
            catch { }

            // 全仓/逐仓: 查 spot 杠杆交易对
            try
            {
                var spotResp = await _http.GetStringAsync("https://api.bybit.com/v5/market/instruments-info?category=spot&symbol=" + pair);
                using var spotDoc = JsonDocument.Parse(spotResp);
                var spotList = spotDoc.RootElement.GetProperty("result").GetProperty("list");
                if (spotList.GetArrayLength() > 0)
                {
                    var si = spotList[0];
                    if (si.TryGetProperty("marginTrading", out var mt) && !string.IsNullOrEmpty(mt.GetString()))
                    {
                        row.CrossMargin = "\u221a";
                        row.IsolatedMargin = mt.GetString() == "both" ? "\u221a" : "";
                    }
                }
            }
            catch { }

            try
            {
                var spResp = await _http.GetStringAsync("https://api.bybit.com/v5/market/tickers?category=spot&symbol=" + pair);
                using var sp = JsonDocument.Parse(spResp);
                var spList = sp.RootElement.GetProperty("result").GetProperty("list");
                if (spList.GetArrayLength() > 0)
                {
                    var sd = spList[0];
                    if (sd.TryGetProperty("turnover24h", out var sv24)) row.SpotVolume = FormatVol(sv24.GetString());
                    if (sd.TryGetProperty("lastPrice", out var slp)) row.SpotPrice = slp.GetString();
                }
            }
            catch { }

            await FetchBybitPrivateAsync(symbol, row);
        }
        catch { return null; }
        return row;
    }

    private async Task FetchBybitPrivateAsync(string symbol, CoinDetailRow row)
    {
        var hasKey = !string.IsNullOrEmpty(_config.BybitApiKey) && !string.IsNullOrEmpty(_config.BybitApiSecret);
        if (!hasKey) { row.DepositOn = "需API"; row.DepositOff = "需API"; row.WithdrawOn = "需API"; row.WithdrawOff = "需API"; return; }
        {
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
                var signStr = ts + _config.BybitApiKey + "5000" + "coin=" + symbol;
                var sign = HmacSha256(signStr, _config.BybitApiSecret);
                var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bybit.com/v5/asset/coin/query-info?coin=" + symbol);
                req.Headers.Add("X-BAPI-API-KEY", _config.BybitApiKey);
                req.Headers.Add("X-BAPI-TIMESTAMP", ts);
                req.Headers.Add("X-BAPI-RECV-WINDOW", "5000");
                req.Headers.Add("X-BAPI-SIGN", sign);
                var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    var result = doc.RootElement.GetProperty("result");
                    if (result.TryGetProperty("rows", out var rowsElem) && rowsElem.GetArrayLength() > 0)
                    {
                        var chains = rowsElem[0].GetProperty("chains");
                        var depOn = new List<string>(); var depOff = new List<string>();
                        var wdOn = new List<string>(); var wdOff = new List<string>();
                        foreach (var ch in chains.EnumerateArray())
                        {
                            var name = ch.TryGetProperty("chain", out var cn) ? cn.GetString() ?? "?" : "?";
                            bool de = ch.TryGetProperty("chainDeposit", out var cd) && cd.GetString() == "1";
                            bool we = ch.TryGetProperty("chainWithdraw", out var cw) && cw.GetString() == "1";
                            if (de) depOn.Add(name); else depOff.Add(name);
                            if (we) wdOn.Add(name); else wdOff.Add(name);
                        }
                        row.DepositOn = FormatChains(depOn);
                        row.DepositOff = FormatChains(depOff);
                        row.WithdrawOn = FormatChains(wdOn);
                        row.WithdrawOff = FormatChains(wdOff);
                    }
                }
                else
                {
                    var errBody = await resp.Content.ReadAsStringAsync();
                    Console.WriteLine("[BIT充提] HTTP " + (int)resp.StatusCode + ": " + errBody.Substring(0, Math.Min(300, errBody.Length)));
                }
            }
            catch (Exception ex) { Console.WriteLine("[BIT充提] 异常: " + ex.Message); }
        }
    }

    // ==================== OKX ====================
    private async Task<CoinDetailRow?> FetchOkxAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "OK" };
        try
        {
            var swapId = symbol + "-USDT-SWAP";
            var spotId = symbol + "-USDT";
            var resp = await _http.GetStringAsync("https://www.okx.com/api/v5/market/ticker?instId=" + swapId);
            using var doc = JsonDocument.Parse(resp);
            var d = doc.RootElement.GetProperty("data")[0];
             if (d.TryGetProperty("volCcy24h", out var v24) && decimal.TryParse(v24.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var volVal)) { if (d.TryGetProperty("last", out var lp) && decimal.TryParse(lp.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lpVal)) row.ContractVolume = FormatVol((volVal * lpVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)); else row.ContractVolume = FormatVol(volVal.ToString()); }
            // 合约价需单独调 mark-price
             try { var mkResp = await _http.GetStringAsync("https://www.okx.com/api/v5/public/mark-price?instId=" + swapId); using var mkDoc = JsonDocument.Parse(mkResp); var mkData = mkDoc.RootElement.GetProperty("data")[0]; if (mkData.TryGetProperty("markPx", out var mp)) row.MarkPrice = mp.GetString(); } catch { }

            try
            {
                var oiResp = await _http.GetStringAsync("https://www.okx.com/api/v5/public/open-interest?instId=" + swapId);
                using var oi = JsonDocument.Parse(oiResp);
                var oid = oi.RootElement.GetProperty("data")[0];
                if (oid.TryGetProperty("oiUsd", out var oiv))
                {
                    row.OpenInterest = FormatVol(oiv.GetString());
                    // 官方账户多空比（多/空占比，非估算）
                    try
                    {
                        var lsResp = await _http.GetStringAsync("https://www.okx.com/api/v5/rubik/stat/contracts/long-short-account-ratio-contract?ccy=USDT&instId=" + swapId + "&period=5m&limit=1");
                        using var lsDoc = JsonDocument.Parse(lsResp);
                        if (lsDoc.RootElement.TryGetProperty("data", out var lsData) &&
                            lsData.ValueKind == JsonValueKind.Array && lsData.GetArrayLength() > 0)
                        {
                            var lsItem = lsData[0];
                            // OKX 兼容旧格式 [[ts, ratio]] 和新格式 {"value":[ts, ratio]}，ratio 是多/空比
                            string? lsRatioStr = null;
                            if (lsItem.ValueKind == JsonValueKind.Array && lsItem.GetArrayLength() >= 2)
                                lsRatioStr = lsItem[1].GetString();
                            else if (lsItem.ValueKind == JsonValueKind.Object && lsItem.TryGetProperty("value", out var v) &&
                                     v.ValueKind == JsonValueKind.Array && v.GetArrayLength() >= 2)
                                lsRatioStr = v[1].GetString();
                            if (lsRatioStr != null &&
                                decimal.TryParse(lsRatioStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lsRatio))
                            {
                                var longPct = lsRatio / (1 + lsRatio) * 100;
                                row.OiLongShort = longPct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%/" +
                                                  (100 - longPct).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";
                            }
                        }
                    }
                    catch { }
                }
                else row.OpenInterest = "--";
            }
            catch { row.OpenInterest = "--"; }

            try
            {
                var spResp = await _http.GetStringAsync("https://www.okx.com/api/v5/market/ticker?instId=" + spotId);
                using var sp = JsonDocument.Parse(spResp);
                var sd = sp.RootElement.GetProperty("data")[0];
                if (sd.TryGetProperty("volCcy24h", out var svc)) row.SpotVolume = FormatVol(svc.GetString());
                if (sd.TryGetProperty("last", out var slp)) row.SpotPrice = slp.GetString() ?? "--";
            }
            catch { }

            await FetchOkxPrivateAsync(symbol, row);
        }
        catch { return null; }
        return row;
    }

    private async Task FetchOkxPrivateAsync(string symbol, CoinDetailRow row)
    {
        var hasKey = !string.IsNullOrEmpty(_config.OkxApiKey) && !string.IsNullOrEmpty(_config.OkxApiSecret);
        if (!hasKey) { row.CrossMargin = "需API"; row.IsolatedMargin = "需API"; row.DepositOn = "需API"; row.DepositOff = "需API"; row.WithdrawOn = "需API"; row.WithdrawOff = "需API"; return; }

        // 全仓/逐仓: 查询杠杆交易对 (instType=MARGIN)
        try
        {
            var mResp = await _http.GetStringAsync("https://www.okx.com/api/v5/public/instruments?instType=MARGIN&instId=" + symbol + "-USDT");
            using var mDoc = JsonDocument.Parse(mResp);
            var mData = mDoc.RootElement.GetProperty("data");
            if (mData.GetArrayLength() > 0) { row.CrossMargin = "\u221a"; row.IsolatedMargin = "\u221a"; }
        }
        catch { }

        try
        {
            var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var path = "/api/v5/asset/currencies?ccy=" + symbol;
            var signStr = ts + "GET" + path;
            var sign = Convert.ToBase64String(new HMACSHA256(Encoding.UTF8.GetBytes(_config.OkxApiSecret)).ComputeHash(Encoding.UTF8.GetBytes(signStr)));
            var req = new HttpRequestMessage(HttpMethod.Get, "https://www.okx.com" + path);
            req.Headers.Add("OK-ACCESS-KEY", _config.OkxApiKey);
            req.Headers.Add("OK-ACCESS-SIGN", sign);
            req.Headers.Add("OK-ACCESS-TIMESTAMP", ts);
            req.Headers.Add("OK-ACCESS-PASSPHRASE", _config.OkxPassphrase);
            var resp = await _http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                var data = doc.RootElement.GetProperty("data");
                if (data.GetArrayLength() > 0)
                {
                    var d = data[0];
                    bool canDep = d.TryGetProperty("canDep", out var cd) && cd.GetBoolean();
                    bool canWd = d.TryGetProperty("canWd", out var cw) && cw.GetBoolean();
                    string chainList = d.TryGetProperty("chain", out var ch) ? ch.GetString() ?? "" : "";
                    row.DepositOn = canDep ? chainList : "";
                    row.DepositOff = canDep ? "" : chainList;
                    row.WithdrawOn = canWd ? chainList : "";
                    row.WithdrawOff = canWd ? "" : chainList;
                }
            }
        }
        catch { }
    }
    // ==================== KuCoin ====================
    private async Task<CoinDetailRow?> FetchKucoinAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "KU" };
        try
        {
            var pair = symbol + "USDTM";
            var resp = await _http.GetStringAsync("https://api-futures.kucoin.com/api/v1/contracts/" + pair);
            using var doc = JsonDocument.Parse(resp);
            var d = doc.RootElement.GetProperty("data");
            if (d.TryGetProperty("turnoverOf24h", out var t)) row.ContractVolume = FormatVol(t.GetRawText());
            if (d.TryGetProperty("openInterest", out var oi) &&
                double.TryParse((oi.ValueKind == JsonValueKind.String ? oi.GetString() : oi.GetRawText()), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var oiVal) &&
                d.TryGetProperty("markPrice", out var mp) &&
                double.TryParse(mp.GetRawText(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mpVal))
            {
                // KuCoin 未平仓量单位为"张"，需乘合约乘数才是币数（TUT=10、BTC=0.001、PEPE=520000）
                double multiplier = 1;
                if (d.TryGetProperty("multiplier", out var mult) &&
                    double.TryParse(mult.GetRawText(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var multVal))
                    multiplier = multVal;
                row.OpenInterest = FormatVol((oiVal * multiplier * mpVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
            else row.OpenInterest = "--";
             if (d.TryGetProperty("markPrice", out var mpElem) && decimal.TryParse(mpElem.GetRawText(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mpDec)) row.MarkPrice = mpDec.ToString("0.######");

            try
            {
                var spResp = await _http.GetStringAsync("https://api.kucoin.com/api/v1/market/stats?symbol=" + symbol + "-USDT");
                using var sp = JsonDocument.Parse(spResp);
                var sd = sp.RootElement.GetProperty("data");
                if (sd.TryGetProperty("volValue", out var sv)) row.SpotVolume = FormatVol(sv.GetString());
                if (sd.TryGetProperty("last", out var slp)) row.SpotPrice = slp.GetString();
            }
            catch { }

            await FetchKucoinPrivateAsync(symbol, row);
        }
        catch { return null; }
        return row;
    }

    private async Task FetchKucoinPrivateAsync(string symbol, CoinDetailRow row)
    {

        // 全仓: 查 margin/config 币种列表
        try
        {
            var mcResp = await _http.GetStringAsync("https://api.kucoin.com/api/v1/margin/config");
            using var mcDoc = JsonDocument.Parse(mcResp);
            if (mcDoc.RootElement.TryGetProperty("data", out var mcData) &&
                mcData.TryGetProperty("currencyList", out var cl) &&
                cl.EnumerateArray().Any(x => x.GetString() == symbol))
                row.CrossMargin = "\u221a";
        }
        catch { }

        // 逐仓: 查 isolated/symbols
        try
        {
            var isoResp = await _http.GetStringAsync("https://api.kucoin.com/api/v1/isolated/symbols");
            using var isoDoc = JsonDocument.Parse(isoResp);
            if (isoDoc.RootElement.TryGetProperty("data", out var isoData) &&
                isoData.EnumerateArray().Any(x => x.GetString() == symbol + "-USDT"))
                row.IsolatedMargin = "\u221a";
        }
        catch { }

        try
        {
            var resp = await _http.GetStringAsync("https://api.kucoin.com/api/v3/currencies/" + symbol);
            using var doc = JsonDocument.Parse(resp);
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                var depOn = new List<string>(); var depOff = new List<string>();
                var wdOn = new List<string>(); var wdOff = new List<string>();
                if (data.TryGetProperty("chains", out var chArr))
                {
                    foreach (var c in chArr.EnumerateArray())
                    {
                        var name = "";
                        if (c.TryGetProperty("chainName", out var cn)) name = cn.GetString() ?? "";
                        if (string.IsNullOrEmpty(name) && c.TryGetProperty("chain", out var cc)) name = cc.GetString() ?? "";
                        if (string.IsNullOrEmpty(name)) continue;
                        bool de = c.TryGetProperty("isDepositEnabled", out var dv) && dv.GetBoolean();
                        bool we = c.TryGetProperty("isWithdrawEnabled", out var wv) && wv.GetBoolean();
                        if (de) depOn.Add(name); else depOff.Add(name);
                        if (we) wdOn.Add(name); else wdOff.Add(name);
                    }
                }
                else
                {
                    bool canDep = data.TryGetProperty("isDepositEnabled", out var de) && de.GetBoolean();
                    bool canWd = data.TryGetProperty("isWithdrawEnabled", out var we) && we.GetBoolean();
                    if (canDep) depOn.Add("\u221a"); else depOff.Add("\u221a");
                    if (canWd) wdOn.Add("\u221a"); else wdOff.Add("\u221a");
                }
                row.DepositOn = FormatChains(depOn);
                row.DepositOff = FormatChains(depOff);
                row.WithdrawOn = FormatChains(wdOn);
                row.WithdrawOff = FormatChains(wdOff);
            }
        }
        catch { }
    }


    // ==================== GATE（Gate.io）====================
    private async Task<CoinDetailRow?> FetchGateAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "GATE" };
        try
        {
            var pair = symbol + "_USDT";
            // 合约行情：标记价/指数价/费率/成交量/未平仓张数
            var tResp = await _http.GetStringAsync("https://api.gateio.ws/api/v4/futures/usdt/tickers?contract=" + pair);
            using var tDoc = JsonDocument.Parse(tResp);
            var tArr = tDoc.RootElement;
            if (tArr.GetArrayLength() == 0) return null;
            var td = tArr[0];
            if (td.TryGetProperty("volume_24h_quote", out var qv)) row.ContractVolume = FormatVol(qv.GetString());
            if (td.TryGetProperty("mark_price", out var mp)) row.MarkPrice = mp.GetString();
            if (td.TryGetProperty("last", out var lp)) row.SpotPrice = lp.GetString();
            if (td.TryGetProperty("funding_rate", out var fr)) row.CurrentRate = ParseRateDisplay(fr.GetString());
            double totalSize = 0, mult = 0, markVal = 0;
            if (td.TryGetProperty("total_size", out var ts) && td.TryGetProperty("quanto_multiplier", out var qm) &&
                double.TryParse(ts.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out totalSize) &&
                double.TryParse(qm.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mult) &&
                double.TryParse(row.MarkPrice, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out markVal))
                row.OpenInterest = FormatVol((totalSize * mult * markVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));

            // 结算周期
            try
            {
                var cResp = await _http.GetStringAsync("https://api.gateio.ws/api/v4/futures/usdt/contracts/" + pair);
                using var cDoc = JsonDocument.Parse(cResp);
                if (cDoc.RootElement.TryGetProperty("funding_interval", out var fi) && fi.TryGetInt64(out var fiSec))
                    row.SettlementInterval = (fiSec / 3600) + "时";
            }
            catch { }

            // 账户多空比（lsr_account 为多/空比值，换算多空占比）
            try
            {
                var sResp = await _http.GetStringAsync("https://api.gateio.ws/api/v4/futures/usdt/contract_stats?contract=" + pair);
                using var sDoc = JsonDocument.Parse(sResp);
                if (sDoc.RootElement.GetArrayLength() > 0 && sDoc.RootElement[0].TryGetProperty("lsr_account", out var lsr) &&
                    double.TryParse(lsr.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lsrVal) && lsrVal > 0)
                {
                    var longPct = lsrVal / (1 + lsrVal) * 100;
                    row.OiLongShort = longPct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%/" +
                                      (100 - longPct).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";
                }
            }
            catch { }

            // 现货
            try
            {
                var spResp = await _http.GetStringAsync("https://api.gateio.ws/api/v4/spot/tickers?currency_pair=" + pair);
                using var spDoc = JsonDocument.Parse(spResp);
                if (spDoc.RootElement.GetArrayLength() > 0)
                {
                    var sd = spDoc.RootElement[0];
                    if (sd.TryGetProperty("quote_volume", out var sqv)) row.SpotVolume = FormatVol(sqv.GetString());
                    if (sd.TryGetProperty("last", out var slp)) row.SpotPrice = slp.GetString();
                }
            }
            catch { }

            // 充提链：Gate 公开接口免 Key（chains 含充值/提现状态）
            try
            {
                var crResp = await _http.GetStringAsync("https://api.gateio.ws/api/v4/spot/currencies/" + symbol);
                using var crDoc = JsonDocument.Parse(crResp);
                var depOn = new List<string>(); var depOff = new List<string>();
                var wdOn = new List<string>(); var wdOff = new List<string>();
                if (crDoc.RootElement.TryGetProperty("chains", out var chains))
                {
                    foreach (var ch in chains.EnumerateArray())
                    {
                        var chName = ch.TryGetProperty("name", out var cn) ? cn.GetString() : "";
                        if (string.IsNullOrEmpty(chName)) continue;
                        bool depDisabled = ch.TryGetProperty("deposit_disabled", out var dd) && dd.GetBoolean();
                        bool wdDisabled = ch.TryGetProperty("withdraw_disabled", out var wd) && wd.GetBoolean();
                        if (depDisabled) depOff.Add(chName); else depOn.Add(chName);
                        if (wdDisabled) wdOff.Add(chName); else wdOn.Add(chName);
                    }
                }
                row.DepositOn = FormatChains(depOn); row.DepositOff = FormatChains(depOff);
                row.WithdrawOn = FormatChains(wdOn); row.WithdrawOff = FormatChains(wdOff);
            }
            catch { }
        }
        catch { return null; }
        return row;
    }

    // ==================== BGET（Bitget）====================
    private async Task<CoinDetailRow?> FetchBitgetAsync(string symbol)
    {
        var row = new CoinDetailRow { Exchange = "BGET" };
        try
        {
            var pair = symbol + "USDT";
            // 合约行情：标记价/指数价/费率/成交量/未平仓币数
            var tResp = await _http.GetStringAsync("https://api.bitget.com/api/v2/mix/market/ticker?symbol=" + pair + "&productType=USDT-FUTURES");
            using var tDoc = JsonDocument.Parse(tResp);
            var tData = tDoc.RootElement.GetProperty("data");
            if (tData.GetArrayLength() == 0) return null;
            var td = tData[0];
            string? contractVol = null;
            if (td.TryGetProperty("usdtVolume", out var cq)) contractVol = cq.GetString();
            else if (td.TryGetProperty("quoteVolume", out var cq2)) contractVol = cq2.GetString();
            if (!string.IsNullOrEmpty(contractVol)) row.ContractVolume = FormatVol(contractVol);
            if (td.TryGetProperty("markPrice", out var mp)) row.MarkPrice = mp.GetString();
            if (td.TryGetProperty("lastPr", out var lp)) row.SpotPrice = lp.GetString();
            if (td.TryGetProperty("fundingRate", out var fr)) row.CurrentRate = ParseRateDisplay(fr.GetString());
            // 未平仓量：holdingAmount 为币数量 × 标记价
            if (td.TryGetProperty("holdingAmount", out var ha) &&
                double.TryParse(ha.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var haVal) &&
                double.TryParse(row.MarkPrice, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bmpVal))
                row.OpenInterest = FormatVol((haVal * bmpVal).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));

            // 结算周期（fundInterval 为小时字符串）
            try
            {
                var cResp = await _http.GetStringAsync("https://api.bitget.com/api/v2/mix/market/contracts?symbol=" + pair + "&productType=USDT-FUTURES");
                using var cDoc = JsonDocument.Parse(cResp);
                var cData = cDoc.RootElement.GetProperty("data");
                if (cData.GetArrayLength() > 0 && cData[0].TryGetProperty("fundInterval", out var fi))
                    row.SettlementInterval = fi.GetString() + "时";
            }
            catch { }

            // 现货
            try
            {
                var spResp = await _http.GetStringAsync("https://api.bitget.com/api/v2/spot/market/tickers?symbol=" + pair);
                using var spDoc = JsonDocument.Parse(spResp);
                var spData = spDoc.RootElement.GetProperty("data");
                if (spData.GetArrayLength() > 0)
                {
                    var sd = spData[0];
                    string? spotVol = null;
                    if (sd.TryGetProperty("usdtVolume", out var sqv)) spotVol = sqv.GetString();
                    else if (sd.TryGetProperty("quoteVolume", out var sqv2)) spotVol = sqv2.GetString();
                    if (!string.IsNullOrEmpty(spotVol)) row.SpotVolume = FormatVol(spotVol);
                    if (sd.TryGetProperty("lastPr", out var slp)) row.SpotPrice = slp.GetString();
                }
            }
            catch { }

            // 多空比：Bitget 公开接口无此数据，保持 "--"
            // 充提链：暂无 API Key 配置，显示需API
            row.WithdrawOn = "需API"; row.WithdrawOff = ""; row.DepositOn = "需API"; row.DepositOff = "";
        }
        catch { return null; }
        return row;
    }

    private static string ParseRateDisplay(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "—";
        if (decimal.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return (d * 100).ToString("+0.0000;-0.0000", System.Globalization.CultureInfo.InvariantCulture);
        return "—";
    }

    private static string HmacSha256(string message, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return BitConverter.ToString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message))).Replace("-", "").ToLower();
    }

    private static string FormatChains(List<string> chains)
    {
        if (chains.Count == 0) return "";
        if (chains.Count <= 5) return string.Join(", ", chains);
        return string.Join(", ", chains.Take(5)) + $" ...共{chains.Count}条";
    }

    private static string FormatVol(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "--";
        if (decimal.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
        {
            if (d >= 100_000_000) return (d / 100_000_000).ToString("0.00") + "亿";
            if (d >= 10_000) return (d / 10_000).ToString("0.00") + "万";
            return d.ToString("0.##");
        }
        return "--";
    }
}
