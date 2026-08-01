using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FundingRateMonitor.ViewModels;

public partial class HistoryViewModel : ObservableObject
{
    private readonly HttpClient _http;

    [ObservableProperty] private string _querySymbol = string.Empty;
    [ObservableProperty] private bool _searching;
    [ObservableProperty] private int _timeRangeHours = 72;

    [ObservableProperty] private bool _binanceChecked = true;
    [ObservableProperty] private bool _bybitChecked = true;
    [ObservableProperty] private bool _okxChecked = true;
    [ObservableProperty] private bool _kucoinChecked = true;

    [ObservableProperty] private ObservableCollection<HistoryRow> _rows = new();

    [ObservableProperty] private string _binanceAccumulated = "\u2014";
    [ObservableProperty] private string _bybitAccumulated = "\u2014";
    [ObservableProperty] private string _okxAccumulated = "\u2014";
    [ObservableProperty] private string _kucoinAccumulated = "\u2014";
    [ObservableProperty] private string _diffLabel = "";
    [ObservableProperty] private string _diffAccumulated = "\u2014";
    [ObservableProperty] private bool _diffVisible;

    public List<int> TimeRangeOptions { get; } = new() { 24, 72, 168 };

    [RelayCommand]
    private void SetTimeRange(object param)
    {
        if (param is int hours) TimeRangeHours = hours;
    }

    public HistoryViewModel(Models.AppConfig? config = null)
    {
        var handler = new HttpClientHandler();
        if (config?.ProxyEnabled == true && !string.IsNullOrWhiteSpace(config.ProxyAddress))
        {
            handler.Proxy = new WebProxy(config.ProxyAddress);
            handler.UseProxy = true;
        }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    [RelayCommand]
    private async Task QueryAsync()
    {
        var sym = QuerySymbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;
        Searching = true;

        var allRecords = new List<(DateTime Time, string Exchange, decimal Rate)>();
        var cutoffTime = DateTime.UtcNow.AddHours(-TimeRangeHours);

        if (BinanceChecked)
        {
            try
            {
                var pair = sym + "USDT";
                var resp = await _http.GetStringAsync(
                    $"https://fapi.binance.com/fapi/v1/fundingRate?symbol={pair}&limit=200");
                using var doc = JsonDocument.Parse(resp);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var ts = item.GetProperty("fundingTime").GetInt64();
                    var time = DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime;
                    var rateStr = item.GetProperty("fundingRate").GetString();
                    if (decimal.TryParse(rateStr, out var r))
                        allRecords.Add((time, "币安", Math.Round(r * 100, 4)));
                }
            }
            catch { }
        }

        if (BybitChecked)
        {
            try
            {
                var pair = sym + "USDT";
                var resp = await _http.GetStringAsync(
                    $"https://api.bybit.com/v5/market/funding/history?category=linear&symbol={pair}&limit=200");
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("list", out var list))
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        var tsStr = item.GetProperty("fundingRateTimestamp").GetString();
                        var time = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(tsStr!)).UtcDateTime;
                        var rateStr = item.GetProperty("fundingRate").GetString();
                        if (decimal.TryParse(rateStr, out var r))
                            allRecords.Add((time, "BIT", Math.Round(r * 100, 4)));
                    }
                }
            }
            catch { }
        }

        if (OkxChecked)
        {
            try
            {
                var instId = sym + "-USDT-SWAP";
                var resp = await _http.GetStringAsync(
                    $"https://www.okx.com/api/v5/public/funding-rate-history?instId={instId}&limit=200");
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        var tsStr = item.GetProperty("fundingTime").GetString();
                        var time = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(tsStr!)).UtcDateTime;
                        var rateStr = item.GetProperty("realizedRate").GetString();
                        if (decimal.TryParse(rateStr, out var r))
                            allRecords.Add((time, "OK", Math.Round(r * 100, 4)));
                    }
                }
            }
            catch { }
        }

        if (KucoinChecked)
        {
            try
            {
                var pair = (sym == "BTC" ? "XBT" : sym) + "USDTM";
                var from = new DateTimeOffset(cutoffTime).ToUnixTimeMilliseconds();
                var to = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var url = $"https://api-futures.kucoin.com/api/v1/contract/funding-rates?symbol={pair}&from={from}&to={to}";
                var resp = await _http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        var ts = item.GetProperty("timepoint").GetInt64();
                        var time = DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime;
                        var rateVal = item.GetProperty("fundingRate").GetDecimal();
                        allRecords.Add((time, "KU", Math.Round(rateVal * 100, 4)));
                    }
                }
            }
            catch { }
        }

        var grouped = allRecords
            .Where(r => r.Time >= cutoffTime)
            .GroupBy(r => RoundToMinute(r.Time))
            .OrderByDescending(g => g.Key)
            .Select(g => new HistoryRow
            {
                SettlementTime = g.Key.ToLocalTime().ToString("MM-dd HH:mm"),
                BinanceRate = g.FirstOrDefault(r => r.Exchange == "币安").Rate is var x && x != 0 ? x : (decimal?)null,
                BybitRate = g.FirstOrDefault(r => r.Exchange == "BIT").Rate is var y && y != 0 ? y : (decimal?)null,
                OkxRate = g.FirstOrDefault(r => r.Exchange == "OK").Rate is var z && z != 0 ? z : (decimal?)null,
                KucoinRate = g.FirstOrDefault(r => r.Exchange == "KU").Rate is var w && w != 0 ? w : (decimal?)null,
            });

        Rows = new ObservableCollection<HistoryRow>(grouped);

        var recent72h = allRecords.Where(r => r.Time >= cutoffTime);
        BinanceAccumulated = recent72h.Where(r => r.Exchange == "币安").Sum(r => r.Rate).ToString("0.00");
        BybitAccumulated = recent72h.Where(r => r.Exchange == "BIT").Sum(r => r.Rate).ToString("0.00");
        OkxAccumulated = recent72h.Where(r => r.Exchange == "OK").Sum(r => r.Rate).ToString("0.00");
        KucoinAccumulated = recent72h.Where(r => r.Exchange == "KU").Sum(r => r.Rate).ToString("0.00");

        Searching = false;
        // 计算差值列
        var checkedExchanges = new List<(string Name, bool Checked)>
        {
            ("币安", BinanceChecked), ("BIT", BybitChecked), ("OK", OkxChecked), ("KU", KucoinChecked)
        }.Where(x => x.Checked).ToList();

        if (checkedExchanges.Count == 2)
        {
            DiffVisible = true;
            DiffLabel = $"{checkedExchanges[0].Name}-{checkedExchanges[1].Name}";
            var ex1 = checkedExchanges[0].Name;
            var ex2 = checkedExchanges[1].Name;
            foreach (var row in Rows)
            {
                var r1 = GetRowRate(row, ex1);
                var r2 = GetRowRate(row, ex2);
                row.DiffRate = (r1.HasValue || r2.HasValue) ? (r1 ?? 0) - (r2 ?? 0) : (decimal?)null;
            }
            var acc1 = recent72h.Where(r => r.Exchange == ex1).Sum(r => r.Rate);
            var acc2 = recent72h.Where(r => r.Exchange == ex2).Sum(r => r.Rate);
            DiffAccumulated = (acc1 - acc2).ToString("0.00");
        }
        else
        {
            DiffVisible = false;
            DiffLabel = "";
        }

        // 高亮极值
        ClearHighlights();
        foreach (var ex in new[] { "币安", "BIT", "OK", "KU" })
        {
            var values = Rows.Select(r => GetRowRate(r, ex)).Where(v => v.HasValue).Select(v => v!.Value).ToList();
            if (values.Count > 1)
            {
                var mx = values.Max();
                var mn = values.Min();
                foreach (var row in Rows)
                {
                    var v = GetRowRate(row, ex);
                    if (v == mx) SetHighlight(row, ex, true);
                    if (v == mn && mx != mn) SetHighlight(row, ex, false);
                }
            }
        }
    }

    private static decimal? GetRowRate(HistoryRow row, string exchange) => exchange switch
    {
        "币安" => row.BinanceRate,
        "BIT" => row.BybitRate,
        "OK" => row.OkxRate,
        "KU" => row.KucoinRate,
        _ => null
    };

    private void ClearHighlights()
    {
        foreach (var row in Rows)
        {
            row.BinanceIsMax = row.BinanceIsMin = false;
            row.BybitIsMax = row.BybitIsMin = false;
            row.OkxIsMax = row.OkxIsMin = false;
            row.KucoinIsMax = row.KucoinIsMin = false;
        }
    }

    private void SetHighlight(HistoryRow row, string exchange, bool isMax)
    {
        switch (exchange)
        {
            case "币安": if (isMax) row.BinanceIsMax = true; else row.BinanceIsMin = true; break;
            case "BIT": if (isMax) row.BybitIsMax = true; else row.BybitIsMin = true; break;
            case "OK": if (isMax) row.OkxIsMax = true; else row.OkxIsMin = true; break;
            case "KU": if (isMax) row.KucoinIsMax = true; else row.KucoinIsMin = true; break;
        }
    }

    private static DateTime RoundToMinute(DateTime dt)
        => new(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0);
}

public class HistoryRow
{
    public string SettlementTime { get; set; } = string.Empty;
    public decimal? BinanceRate { get; set; }
    public decimal? BybitRate { get; set; }
    public decimal? OkxRate { get; set; }
    public decimal? KucoinRate { get; set; }
    public decimal? DiffRate { get; set; }
    public bool BinanceIsMax { get; set; }
    public bool BinanceIsMin { get; set; }
    public bool BybitIsMax { get; set; }
    public bool BybitIsMin { get; set; }
    public bool OkxIsMax { get; set; }
    public bool OkxIsMin { get; set; }
    public bool KucoinIsMax { get; set; }
    public bool KucoinIsMin { get; set; }
}