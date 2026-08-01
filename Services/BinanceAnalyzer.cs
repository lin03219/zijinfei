using System.Text.Json;

namespace FundingRateMonitor.Services;

/// <summary>指标计算引擎 + 14 维综合研判</summary>
public static class BinanceAnalyzer
{
    // ==================== 工具 ====================

    private static double GDS(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number) return el.GetDouble();
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out var d)) return d;
        return 0;
    }

    private static double[] ToCloses(JsonElement? klines)
    {
        if (klines == null || klines.Value.ValueKind != JsonValueKind.Array) return [];
        var arr = klines.Value;
        var result = new double[arr.GetArrayLength()];
        for (int i = 0; i < result.Length; i++) result[i] = GDS(arr[i][4]);
        return result;
    }

    private static double[][] ToBidAsk(JsonElement? depth, bool bids)
    {
        if (depth == null) return [];
        var arr = depth.Value.GetProperty(bids ? "bids" : "asks");
        var result = new double[arr.GetArrayLength()][];
        for (int i = 0; i < result.Length; i++)
        {
            var item = arr[i];
            result[i] = [GDS(item[0]), GDS(item[1])];
        }
        return result;
    }

    private static double[] EMA(double[] vals, int period)
    {
        if (vals.Length < period) return [];
        double k = 2.0 / (period + 1);
        double ema = vals.Take(period).Sum() / period;
        var result = new List<double> { ema };
        for (int i = period; i < vals.Length; i++)
        {
            ema = vals[i] * k + ema * (1 - k);
            result.Add(ema);
        }
        return result.ToArray();
    }

    private static double StdDev(double[] vals)
    {
        double mean = vals.Sum() / vals.Length;
        return Math.Sqrt(vals.Sum(v => Math.Pow(v - mean, 2)) / vals.Length);
    }

    // ==================== 指标计算 ====================

    public static RsiResult CalcRsi(double[] closes)
    {
        int p = 14;
        if (closes.Length < p + 1) return new() { Value = null, Status = "数据不足" };

        double g = 0, l = 0;
        for (int i = 1; i <= p; i++)
        {
            double d = closes[closes.Length - p - 1 + i] - closes[closes.Length - p - 2 + i];
            if (d >= 0) g += d; else l -= d;
        }
        double ag = g / p, al = l / p;
        for (int i = p + 1; i < closes.Length; i++)
        {
            double d = closes[i] - closes[i - 1];
            ag = (ag * (p - 1) + (d >= 0 ? d : 0)) / p;
            al = (al * (p - 1) + (d < 0 ? -d : 0)) / p;
        }
        if (al == 0) return new() { Value = 100, Status = "超买", Level = "extreme_overbought" };

        double rsi = 100 - (100 / (1 + ag / al));
        return rsi switch
        {
            >= 80 => new() { Value = Math.Round(rsi, 2), Status = "严重超买", Level = "extreme_overbought" },
            >= 70 => new() { Value = Math.Round(rsi, 2), Status = "超买",     Level = "overbought" },
            <= 20 => new() { Value = Math.Round(rsi, 2), Status = "严重超卖", Level = "extreme_oversold" },
            <= 30 => new() { Value = Math.Round(rsi, 2), Status = "超卖",     Level = "oversold" },
            >= 50 => new() { Value = Math.Round(rsi, 2), Status = "偏强",     Level = "neutral_bullish" },
            _     => new() { Value = Math.Round(rsi, 2), Status = "偏弱",     Level = "neutral_bearish" },
        };
    }

    public static MacdResult CalcMacd(double[] closes)
    {
        if (closes.Length < 35) return new() { Signal = "数据不足" };

        var e12 = EMA(closes, 12);
        var e26 = EMA(closes, 26);
        var macd = new double[e26.Length];
        for (int i = 0; i < e26.Length; i++) macd[i] = e12[e12.Length - e26.Length + i] - e26[i];

        var sig = EMA(macd, 9);
        double dif  = Math.Round(macd[^1], 8);
        double dea  = Math.Round(sig[^1], 8);
        double hist = Math.Round(dif - dea, 8);
        double prev = Math.Round(macd[^2] - sig[^2], 8);

        string s = hist switch
        {
            > 0 when prev <= 0 => "金叉",
            < 0 when prev >= 0 => "死叉",
            _ => hist > prev ? (hist > 0 ? "多头增强" : "空头减弱")
                             : (hist < prev ? (hist > 0 ? "多头减弱" : "空头增强") : "持平")
        };

        return new() { Dif = dif, Dea = dea, Histogram = hist, Signal = s };
    }

    public static BollingerResult CalcBollinger(double[] closes)
    {
        int p = 20;
        if (closes.Length < p) return new() { Position = "数据不足" };

        var slice = closes[^p..];
        double mid = slice.Sum() / p;
        double std = StdDev(slice);
        double upper = mid + 2 * std;
        double lower = mid - 2 * std;
        double cur = closes[^1];

        if (cur > upper) return new() { Upper = upper, Mid = mid, Lower = lower, Position = "突破上轨", Desc = "超买/强势" };
        if (cur < lower) return new() { Upper = upper, Mid = mid, Lower = lower, Position = "跌破下轨", Desc = "超卖/弱势" };

        double bw = (upper - lower) / mid * 100;
        double pb = (cur - lower) / (upper - lower);
        if (pb > 0.67)      return new() { Upper = upper, Mid = mid, Lower = lower, Position = "偏上轨",    Desc = $"强势(带宽{bw:F1}%)" };
        else if (pb < 0.33) return new() { Upper = upper, Mid = mid, Lower = lower, Position = "偏下轨",    Desc = $"弱势(带宽{bw:F1}%)" };
        else                return new() { Upper = upper, Mid = mid, Lower = lower, Position = "中轨附近",   Desc = $"震荡(带宽{bw:F1}%)" };
    }

    public static ObvResult CalcObv(double[][] klines)
    {
        if (klines.Length < 20) return new() { Direction = "数据不足" };

        double obv = 0;
        var hist = new List<double>();
        for (int i = 0; i < klines.Length; i++)
        {
            double c = klines[i][4];
            double pc = i > 0 ? klines[i - 1][4] : c;
            double v = klines[i][5];
            if (c > pc) obv += v; else if (c < pc) obv -= v;
            hist.Add(obv);
        }

        double ra = hist.Skip(hist.Count - 10).Sum() / 10;
        double pa = hist.Skip(hist.Count - 20).Take(10).Sum() / 10;
        double chg = (ra - pa) / Math.Abs(pa) * 100;

        string d = chg switch { > 10 => "大幅上升", > 3 => "上升", < -10 => "大幅下降", < -3 => "下降", _ => "横盘" };

        var prices = klines.Select(k => k[4]).ToArray();
        double pc2 = (prices[^1] - prices[^20]) / prices[^20];
        string div = pc2 > 0.02 && chg < -5 ? "顶背离" : pc2 < -0.02 && chg > 5 ? "底背离" : "";

        return new() { Direction = d, Divergence = div, Change = Math.Round(chg, 2) };
    }

    public static MaResult CalcMa(double[] closes)
    {
        if (closes.Length < 60) return new() { Alignment = "数据不足" };

        double ma5  = closes[^5..].Sum() / 5;
        double ma10 = closes[^10..].Sum() / 10;
        double ma20 = closes[^20..].Sum() / 20;
        double ma60 = closes[^60..].Sum() / 60;
        double cur  = closes[^1];

        string al, st;
        if (ma5 > ma10 && ma10 > ma20 && ma20 > ma60)      { al = "多头排列"; st = cur > ma5 ? "强势多头" : "多头回调"; }
        else if (ma5 < ma10 && ma10 < ma20 && ma20 < ma60) { al = "空头排列"; st = cur < ma5 ? "强势空头" : "空头反弹"; }
        else if (cur > ma20 && ma20 > ma60)                { al = "偏多震荡"; st = "中期多头"; }
        else if (cur < ma20 && ma20 < ma60)                { al = "偏空震荡"; st = "中期空头"; }
        else                                               { al = "交织震荡"; st = "方向不明"; }

        return new() { Alignment = al, Status = st, Ma5 = Math.Round(ma5, 8), Ma10 = Math.Round(ma10, 8), Ma20 = Math.Round(ma20, 8), Ma60 = Math.Round(ma60, 8) };
    }

    public static TrendResult CalcTrend(double[] closes)
    {
        if (closes.Length < 2) return new() { Change = 0, Trend = "无数据" };

        double cur = closes[^1], first = closes[0];
        double chg = (cur - first) / first * 100;
        int n = Math.Min(6, closes.Length / 2);
        var rc = closes[^n..];
        int up = 0;
        for (int i = 1; i < rc.Length; i++) if (rc[i] > rc[i - 1]) up++;
        double ratio = up / (double)(rc.Length - 1);

        string t = chg switch
        {
            > 5 when ratio > 0.6  => "强势上涨",   > 2 when ratio > 0.5  => "温和上涨",
            < -5 when ratio < 0.4 => "强势下跌",   < -2 when ratio < 0.5 => "温和下跌",
            _ when Math.Abs(chg) < 1 => "横盘整理", > 0 => "小幅上涨",    _ => "小幅下跌"
        };

        return new() { Change = Math.Round(chg, 2), Trend = t };
    }

    public static OrderBookResult CalcOrderBook(double[][] bids, double[][] asks)
    {
        double bt = bids.Sum(b => b[1]), at = asks.Sum(a => a[1]);
        double r = bt / (bt + at) * 100;
        string s = r switch { > 65 => "买方主导", > 55 => "买方偏强", < 35 => "卖方主导", < 45 => "卖方偏强", _ => "多空均衡" };
        return new() { BidTotal = Math.Round(bt, 2), AskTotal = Math.Round(at, 2), Ratio = Math.Round(r, 2), Strength = s };
    }

    public static AmplitudeResult CalcAmplitude(double[][] klines)
    {
        if (klines.Length < 20) return new() { Status = "数据不足" };
        var amps = klines[^20..].Select(k => (k[2] - k[3]) / k[1] * 100).ToArray();
        double last = (klines[^1][2] - klines[^1][3]) / klines[^1][1] * 100;
        double avg  = amps.Sum() / amps.Length;
        double vol  = klines[^20..].Sum(k => k[5]);
        string st   = last > avg * 1.5 ? "高波动" : last > avg * 1.1 ? "波动偏大" : "正常";
        return new() { Amp24h = Math.Round(last, 2), AvgAmp = Math.Round(avg, 2), Status = st, Vol24h = (long)Math.Round(vol) };
    }

    public static OiResult CalcOiPrecision(JsonElement? oiHist, double priceChange)
    {
        if (oiHist == null) return null!;
        var arr = oiHist.Value;
        if (arr.GetArrayLength() < 2) return null!;
        double prev = GDS(arr[arr.GetArrayLength() - 2].GetProperty("sumOpenInterestValue"));
        double curr = GDS(arr[arr.GetArrayLength() - 1].GetProperty("sumOpenInterestValue"));
        double chg  = (curr - prev) / prev * 100;

        string dir = (chg, priceChange) switch
        {
            ( > 1, > 0)  => "多头加仓",     ( > 1, < 0)  => "空头加仓",
            ( < -1, > 0) => "多头减仓(弱反弹)", ( < -1, < 0) => "空头减仓(止跌)",
            ( > 0, _)    => "小幅加仓",     ( < 0, _)    => "小幅减仓",
            _            => "持仓不变"
        };
        double[] oiVals = new double[arr.GetArrayLength()]; for (int i = 0; i < oiVals.Length; i++) oiVals[i] = GDS(arr[i].GetProperty("sumOpenInterestValue")); return new() { PrevOI = (long)Math.Round(prev), CurrOI = (long)Math.Round(curr), OiChange = Math.Round(chg, 2), Direction = dir, Trend = CalcTrendArrow(oiVals) };
    }

    public static BtcIndependenceResult CalcBtcIndependence(double[] coinCloses, double[] btcCloses)
    {
        if (coinCloses.Length < 20 || btcCloses.Length < 20) return null!;
        var cr = new double[coinCloses.Length - 1];
        var br = new double[btcCloses.Length - 1];
        for (int i = 1; i < coinCloses.Length; i++)
        {
            cr[i - 1] = (coinCloses[i] - coinCloses[i - 1]) / coinCloses[i - 1];
            br[i - 1] = (btcCloses[i] - btcCloses[i - 1]) / btcCloses[i - 1];
        }
        double cm = cr.Sum() / cr.Length, bm = br.Sum() / br.Length;
        double cv = 0, bv = 0, bd = 0;
        for (int i = 0; i < cr.Length; i++)
        {
            double cd = cr[i] - cm, bd_ = br[i] - bm;
            cv += cd * cd; bv += bd_ * bd_; bd += cd * bd_;
        }
        double corr = bd / Math.Sqrt(cv * bv);
        double ctr  = (coinCloses[^1] - coinCloses[0]) / coinCloses[0];
        double btr  = (btcCloses[^1] - btcCloses[0]) / btcCloses[0];
        string ind = corr switch { < 0.3 => "高度独立", < 0.5 => "较独立", < 0.7 => "部分跟随BTC", _ => "紧密跟随BTC" };
        return new() { Correlation = Math.Round(corr, 3), Independence = ind, Excess = Math.Round((ctr - btr) * 100, 2), CoinReturn = Math.Round(ctr * 100, 2), BtcReturn = Math.Round(btr * 100, 2) };
    }
    public static SpreadAnalysisResult CalcSpreadAnalysis(JsonElement? spot, JsonElement? fut, double[] spotK, double[] futK, FundingInfoResult? funding)
    {
        if (spot == null || fut == null) return null!;
        if (!spot.Value.TryGetProperty("lastPrice", out var sp) || !fut.Value.TryGetProperty("lastPrice", out var fp)) return null!;
        double spotP = GDS(sp), futP = GDS(fp);
        double sprd = (futP - spotP) / spotP * 100;
        string st = sprd switch { > 0.5 => "期货大幅溢价", > 0.1 => "期货小幅溢价", < -0.5 => "期货大幅折价", < -0.1 => "期货小幅折价", _ => "点差正常" };
        double sc = spotK.Length >= 2 ? (spotK[^1] - spotK[0]) / spotK[0] * 100 : 0;
        double fc = futK.Length >= 2 ? (futK[^1] - futK[0]) / futK[0] * 100 : 0;
        double diff = Math.Abs(sc) - Math.Abs(fc);
        string ll = Math.Abs(diff) < 0.1 ? "同步运行" :
            sc > 0 && fc > 0 ? (diff > 0 ? "现货领涨" : "合约领涨") :
            sc < 0 && fc < 0 ? (diff < 0 ? "现货领跌" : "合约领跌") :
            sc > 0 && fc <= 0 ? "现货涨合约不跟" : "合约涨现货不跟";
        string adv = sprd > 0.3 && funding is { Latest: > 0 } ? "溢价+正费率→做空期货+做多现货" :
            sprd < -0.3 && funding is { Latest: < 0 } ? "折价+负费率→做多期货+做空现货" :
            Math.Abs(sprd) > 0.3 ? "点差较大，关注回归" :
            ll.Contains("不跟") ? "背离扩大中" : "暂无明确套利窗口";
        return new SpreadAnalysisResult {
            SpotPrice = spotP, FuturesPrice = futP, SpreadPct = Math.Round(sprd, 4), SpreadStatus = st,
            SpotChange = Math.Round(sc, 2), FuturesChange = Math.Round(fc, 2), LeadLag = ll, Advice = adv
        };
    }



    // ==================== 综合研判 ====================

    public static string CalcConclusion(
        RsiResult rsi, MacdResult macd, BollingerResult bb, ObvResult obv, MaResult ma,
        TrendGroup trends, OrderBookResult ob, FundingInfoResult? funding,
        OiResult? oiPrec, WhaleResult? whaleLong, WhaleResult? whalePos,
        TakerResult? taker, PremiumResult? premium, BtcIndependenceResult? btcInd)
    {
        var parts = new List<string>();
        var allRisks = new List<string>();
        if (whalePos != null)
        {
            if (whalePos.Ratio >= 1.5) parts.Add("大户极度偏多");
            else if (whalePos.Ratio >= 1.0) parts.Add("大户偏多");
            else if (whalePos.Ratio < 0.7) { parts.Add("大户偏空"); allRisks.Add("大户偏空"); }
            else if (whalePos.Ratio < 1.0) allRisks.Add("大户略偏空");
        }
        if (funding != null)
        {
            if (funding.Status.Contains("极端偏低")) allRisks.Add("费率极端偏低,多头拥挤");
            else if (funding.Status.Contains("偏低")) parts.Add("费率偏低偏多");
            else if (funding.Status.Contains("极端偏高")) { parts.Add("费率极高偏空"); allRisks.Add("费率极高偏空"); }
            else if (funding.Status.Contains("偏高")) allRisks.Add("费率偏高");
        }
        if (oiPrec != null)
        {
            if (oiPrec.Direction.Contains("多头加仓")) parts.Add("OI多头加仓");
            else if (oiPrec.Direction.Contains("空头加仓")) { parts.Add("OI空头加仓"); allRisks.Add("OI空头加仓"); }
            else if (oiPrec.Direction.Contains("缩仓")) allRisks.Add("OI持续缩仓");
        }
        if (taker != null)
        {
            if (taker.BuyRatio > 60) parts.Add("主动买强劲");
            else if (taker.BuyRatio < 40) { parts.Add("主动卖强劲"); allRisks.Add("主动卖强劲"); }
        }
        if (macd.Signal == "金叉") parts.Add("MACD金叉");
        else if (macd.Signal == "死叉") allRisks.Add("MACD死叉");
        if (rsi.Level == "extreme_oversold") parts.Add("RSI超卖反转信号");
        if (rsi.Level == "extreme_overbought") allRisks.Add("RSI严重超买");
        if (obv.Divergence == "底背离") parts.Add("OBV底背离看涨");
        if (obv.Divergence == "顶背离") allRisks.Add("OBV顶背离");
        if (ma.Alignment.Contains("多头")) parts.Add("均线多头排列");
        else if (ma.Alignment.Contains("空头")) allRisks.Add("均线空头排列");
        if (premium != null && premium.PremPct > 0.5) allRisks.Add("合约溢价偏高");
        else if (premium != null && premium.PremPct < -0.5) parts.Add("合约折价");
        if (parts.Count >= 3) return string.Join("，", parts.Take(3)) + "，短期偏多";
        if (parts.Count >= 1 && allRisks.Count == 0) return parts[0] + "，偏多";
        if (allRisks.Count >= 3) return string.Join("，", allRisks.Take(3)) + "，短期偏空";
        if (allRisks.Count >= 1 && parts.Count == 0) return allRisks[0] + "，谨慎偏空";
        if (parts.Count >= 1) return parts[0] + "但" + allRisks[0] + "，多空博弈中";
        if (allRisks.Count >= 1) return allRisks[0] + "，方向不明建议观望";
        return "多空信号矛盾，建议观望等待方向";
    }

    public static SummaryResult CalcSummary(
        RsiResult rsi, MacdResult macd, BollingerResult bb, ObvResult obv, MaResult ma,
        TrendGroup trends, OrderBookResult ob, FundingInfoResult? funding,
        OiResult? oiPrec, WhaleResult? whaleLong, WhaleResult? whalePos,
        TakerResult? taker, PremiumResult? premium, BtcIndependenceResult? btcInd, AmplitudeResult amp)
    {
        int score = 0;
        var reasons = new List<string>();
        var risks = new List<string>();

        void Add(int s, string reason, string? risk = null) { score += s; if (s > 0) reasons.Add(reason); if (risk != null) risks.Add(risk); }

        foreach (var (t, label, w) in new[] { (trends.H1, "1h", 2), (trends.H4, "4h", 3), (trends.H8, "8h", 3) })
        {
            if (t.Trend.Contains("上涨")) Add(w, $"{label}上涨");
            else if (t.Trend.Contains("下跌")) Add(-w, "", $"{label}下跌");
        }
        if (ma.Alignment.Contains("多头")) Add(3, "均线多头"); else if (ma.Alignment.Contains("空头")) Add(-3, "", "均线空头");
        if (rsi.Level == "extreme_oversold") Add(3, "RSI严重超卖"); else if (rsi.Level == "oversold") Add(2, "RSI超卖");
        else if (rsi.Level == "extreme_overbought") Add(-3, "", "RSI严重超买"); else if (rsi.Level == "overbought") Add(-2, "", "RSI超买");
        if (macd.Signal == "金叉") Add(2, "MACD金叉"); else if (macd.Signal == "死叉") Add(-2, "", "MACD死叉");
        else if (macd.Signal == "多头增强") Add(1, "MACD多头增强"); else if (macd.Signal == "空头增强") Add(-1, "", "MACD空头增强");
        if (bb.Position?.Contains("突破上轨") == true) { Add(1, "布林突破"); risks.Add("高位风险"); }
        else if (bb.Position?.Contains("跌破下轨") == true) Add(-1, "", "布林跌破");
        if (obv.Divergence == "底背离") Add(3, "OBV底背离"); else if (obv.Divergence == "顶背离") Add(-3, "", "OBV顶背离");
        if (obv.Direction?.Contains("上升") == true) Add(1, "OBV上升"); else if (obv.Direction?.Contains("下降") == true) Add(-1, "", "OBV下降");
        if (ob.Ratio > 65) Add(2, "买方主导"); else if (ob.Ratio > 55) Add(1, "买方偏强");
        else if (ob.Ratio < 35) Add(-2, "", "卖方主导"); else if (ob.Ratio < 45) Add(-1, "", "卖方偏强");
        if (funding != null)
        {
            if (funding.Status.Contains("极端偏低")) Add(1, "费率极低"); else if (funding.Status.Contains("偏低")) Add(1, "费率偏低");
            else if (funding.Status.Contains("极端偏高")) Add(-2, "", "费率极高"); else if (funding.Status.Contains("偏高")) Add(-1, "", "费率偏高");
        }
        if (oiPrec != null)
        {
            if (oiPrec.Direction.Contains("多头加仓")) Add(2, "OI多头加仓");
            else if (oiPrec.Direction.Contains("空头加仓")) Add(-2, "", "OI空头加仓");
        }
        if (whaleLong != null)
        {
            if (whaleLong.Ratio >= 1.5) Add(2, "大户极度偏多"); else if (whaleLong.Ratio >= 1) Add(1, "大户偏多");
            else if (whaleLong.Ratio < 0.7) Add(-2, "", "大户极度偏空"); else if (whaleLong.Ratio < 1) Add(-1, "", "大户偏空");
        }
        if (taker != null)
        {
            if (taker.BuyRatio > 65) Add(2, "主动买强劲"); else if (taker.BuyRatio > 55) Add(1, "主动买占优");
            else if (taker.BuyRatio < 35) Add(-2, "", "主动卖强劲"); else if (taker.BuyRatio < 45) Add(-1, "", "主动卖占优");
        }
        if (premium != null) { if (premium.PremPct > 0.5) Add(1, "溢价偏高"); else if (premium.PremPct < -0.5) Add(-1, "", "折价偏空"); }
        if (amp.Status == "高波动") risks.Add("高波动风险");

        var (summary, advice, color) = score switch
        {
            >= 10 => ("强烈看多", "多项指标共振看涨,可积极关注做多机会", "#0ecb81"),
            >= 6  => ("看多",     "整体偏向多头,趋势健康",             "#0ecb81"),
            >= 2  => ("偏多",     "中性偏多,部分指标支持上涨",         "#8ce6b0"),
            >= -1 => ("震荡中性", "多空力量均衡,方向不明,观望为主",    "#f0b90b"),
            >= -5 => ("偏空",     "中性偏空,部分指标转弱",             "#f08a5d"),
            >= -9 => ("看空",     "整体偏向空头,风险较大",             "#f6465d"),
            _     => ("强烈看空", "多项指标共振看跌,注意规避风险",      "#f6465d"),
        };
        return new() { Score = score, Summary = summary, Advice = advice, Color = color, Conclusion = CalcConclusion(rsi, macd, bb, obv, ma, trends, ob, funding, oiPrec, whaleLong, whalePos, taker, premium, btcInd), Reasons = reasons, Risks = risks };
    }

    // ==================== 主入口 ====================


    private static string CalcTrendArrow(double[] vals)
    {
        if (vals.Length < 4) return "";
        int half = vals.Length / 2;
        double first = vals.Take(half).Average();
        double second = vals.Skip(half).Average();
        double diff = second - first;
        if (Math.Abs(diff) < 0.01) return "→";
        return diff > 0 ? "↑" : "↓";
    }
    public static AnalysisResult Analyze(BinanceRawData raw)
    {
        var c1  = ToCloses(raw.K1);
        var c4  = ToCloses(raw.K4);
        var c8  = ToCloses(raw.K8);
        var c15 = ToCloses(raw.K15);
        var tk  = raw.Ticker;
        var bids = ToBidAsk(raw.Depth, true);
        var asks = ToBidAsk(raw.Depth, false);

        var k1Arr = raw.K1 != null && raw.K1.Value.ValueKind == JsonValueKind.Array
            ? Enumerable.Range(0, raw.K1.Value.GetArrayLength()).Select(i => Enumerable.Range(0, 6).Select(j => GDS(raw.K1.Value[i][j])).ToArray()).ToArray()
            : [];

        double price    = GDS(tk.Value.GetProperty("lastPrice"));
        double changePct = GDS(tk.Value.GetProperty("priceChangePercent"));

        if (raw.Ticker == null || !raw.Ticker.Value.TryGetProperty("lastPrice", out _))
            return new AnalysisResult { Symbol = "", Summary = new SummaryResult { Summary = "无数据", Advice = "该币种在币安平台暂无交易数据", Color = "#f0b90b" } };

        var result = new AnalysisResult
        {
            Symbol = tk?.GetProperty("symbol").GetString() ?? "",
            Price = price, Change24h = changePct,
            High24h = GDS(tk.Value.GetProperty("highPrice")),
            Low24h  = GDS(tk.Value.GetProperty("lowPrice")),
            Volume  = GDS(tk.Value.GetProperty("quoteVolume")),
            Rsi = CalcRsi(c15), Macd = CalcMacd(c15), Bollinger = CalcBollinger(c15),
            Obv = CalcObv(k1Arr), Ma = CalcMa(c1),
            Trends = new() { H1 = CalcTrend(c1), H4 = CalcTrend(c4), H8 = CalcTrend(c8) },
            OrderBook = CalcOrderBook(bids, asks), Amplitude = CalcAmplitude(k1Arr),
            OiPrecision = CalcOiPrecision(raw.OiHist, changePct),
        };

        if (raw.FundingRates != null)
        {
            var arr = raw.FundingRates.Value;
            var rates = new double[arr.GetArrayLength()];
            for (int i = 0; i < rates.Length; i++) rates[i] = GDS(arr[i].GetProperty("fundingRate")) * 100;
            double lt = rates[^1], avg = rates.Sum() / rates.Length;
            string s = lt > 0.1 ? "极端偏高" : lt > 0.05 ? "偏高" : lt < -0.1 ? "极端偏低" : lt < -0.05 ? "偏低" : "正常";
            result.Funding = new() { Latest = Math.Round(lt, 4), Avg = Math.Round(avg, 4), Status = s };
        }
        if (raw.AccountRatio != null)  { var arr = raw.AccountRatio.Value.EnumerateArray().ToArray(); if (arr.Length == 0) goto skipAccount; var latest = arr[^1]; var ratios = arr.Select(x => GDS(x.GetProperty("longShortRatio"))).ToArray(); result.WhaleLong = new() { LongPct = Math.Round(GDS(latest.GetProperty("longAccount")) * 100, 1), ShortPct = Math.Round(GDS(latest.GetProperty("shortAccount")) * 100, 1), Ratio = Math.Round(GDS(latest.GetProperty("longShortRatio")), 3), Trend = CalcTrendArrow(ratios) }; } skipAccount:;
        if (raw.PositionRatio != null) { var arr = raw.PositionRatio.Value.EnumerateArray().ToArray(); if (arr.Length == 0) goto skipPosition; var latest = arr[^1]; var ratios = arr.Select(x => GDS(x.GetProperty("longShortRatio"))).ToArray(); result.WhalePos  = new() { LongPct = Math.Round(GDS(latest.GetProperty("longAccount")) * 100, 1), ShortPct = Math.Round(GDS(latest.GetProperty("shortAccount")) * 100, 1), Ratio = Math.Round(GDS(latest.GetProperty("longShortRatio")), 3), Trend = CalcTrendArrow(ratios) }; } skipPosition:;
        if (raw.TakerVolume != null)   { var arr = raw.TakerVolume.Value.EnumerateArray().ToArray(); if (arr.Length == 0) goto skipTaker; var latest = arr[^1]; double bv = GDS(latest.GetProperty("buyVol")), sv = GDS(latest.GetProperty("sellVol")), br = bv / (bv + sv) * 100; var brs = arr.Select(x => { double b = GDS(x.GetProperty("buyVol")), s = GDS(x.GetProperty("sellVol")); return b / (b + s) * 100; }).ToArray(); result.Taker = new() { BuyVol = Math.Round(bv, 2), SellVol = Math.Round(sv, 2), BuyRatio = Math.Round(br, 1), Direction = br > 55 ? "买方主动" : br < 45 ? "卖方主动" : "多空均衡", Trend = CalcTrendArrow(brs) }; } skipTaker:;
        if (raw.Premium != null)       { double mp = GDS(raw.Premium.Value.GetProperty("markPrice")), ip = GDS(raw.Premium.Value.GetProperty("indexPrice")), pp = (mp - ip) / ip * 100; result.Premium = new() { MarkPrice = mp, IndexPrice = ip, PremPct = Math.Round(pp, 3), Direction = pp > 0.05 ? "合约偏多" : pp < -0.05 ? "合约偏空" : "平水" }; }
        if (raw.BtcKlines != null)     { var bc = ToCloses(raw.BtcKlines); if (bc.Length >= 20 && c1.Length >= 20) result.BtcIndependence = CalcBtcIndependence(c1, bc); }

        if (result.Funding != null || result.Premium != null)
        {
            var arb = new ArbitrageResult { Signals = new List<string>() };
            if (result.Funding is { Latest: > 0 }) { arb.AnnualYield = result.Funding.Latest * 3 * 365; arb.Signals.Add("费率>0,可吃资金费率"); }
            else if (result.Funding is { Latest: < 0 }) arb.Signals.Add("费率为负,多仓付钱");
            if (result.Premium is { PremPct: > 0.1 }) { arb.Premium = result.Premium.PremPct; arb.Signals.Add("合约溢价,套利窗口"); }
            result.Arbitrage = arb;
        // 点差
        var fc = ToCloses(raw.FuturesKlines);
        result.Spread = CalcSpreadAnalysis(raw.Ticker, raw.FuturesTicker, c1, fc, result.Funding);

        }

        result.Summary = CalcSummary(result.Rsi, result.Macd, result.Bollinger, result.Obv, result.Ma,
            result.Trends, result.OrderBook, result.Funding, result.OiPrecision, result.WhaleLong, result.WhalePos,
            result.Taker, result.Premium, result.BtcIndependence, result.Amplitude);

        return result;
    }
}

// ==================== 输出模型 ====================

public class AnalysisResult
{
    public string  Symbol      { get; set; } = "";
    public double  Price       { get; set; }
    public double  Change24h   { get; set; }
    public double  High24h     { get; set; }
    public double  Low24h      { get; set; }
    public double  Volume      { get; set; }
    public RsiResult        Rsi         { get; set; } = new();
    public MacdResult       Macd        { get; set; } = new();
    public BollingerResult  Bollinger   { get; set; } = new();
    public ObvResult        Obv         { get; set; } = new();
    public MaResult         Ma          { get; set; } = new();
    public TrendGroup       Trends      { get; set; } = new();
    public OrderBookResult  OrderBook   { get; set; } = new();
    public AmplitudeResult  Amplitude   { get; set; } = new();
    public FundingInfoResult? Funding   { get; set; }
    public OiResult?        OiPrecision { get; set; }
    public WhaleResult?     WhaleLong   { get; set; }
    public WhaleResult?     WhalePos    { get; set; }
    public TakerResult?     Taker       { get; set; }
    public PremiumResult?   Premium     { get; set; }
    public BtcIndependenceResult? BtcIndependence { get; set; }
    public ArbitrageResult? Arbitrage   { get; set; }
    public SpreadAnalysisResult? Spread { get; set; }
    public SummaryResult    Summary     { get; set; } = new();
}

public class RsiResult           { public double? Value { get; set; } public string Status { get; set; } = ""; public string Level { get; set; } = ""; }
public class MacdResult          { public double? Dif { get; set; } public double? Dea { get; set; } public double? Histogram { get; set; } public string Signal { get; set; } = ""; }
public class BollingerResult     { public double? Upper { get; set; } public double? Mid { get; set; } public double? Lower { get; set; } public string Position { get; set; } = ""; public string Desc { get; set; } = ""; }
public class ObvResult           { public string Direction { get; set; } = ""; public string Divergence { get; set; } = ""; public double Change { get; set; } }
public class MaResult            { public string Alignment { get; set; } = ""; public string Status { get; set; } = ""; public double Ma5 { get; set; } public double Ma10 { get; set; } public double Ma20 { get; set; } public double Ma60 { get; set; } }
public class TrendResult         { public double Change { get; set; } public string Trend { get; set; } = ""; }
public class TrendGroup          { public TrendResult H1 { get; set; } = new(); public TrendResult H4 { get; set; } = new(); public TrendResult H8 { get; set; } = new(); }
public class OrderBookResult     { public double BidTotal { get; set; } public double AskTotal { get; set; } public double Ratio { get; set; } public string Strength { get; set; } = ""; }
public class AmplitudeResult     { public double Amp24h { get; set; } public double AvgAmp { get; set; } public string Status { get; set; } = ""; public long Vol24h { get; set; } }
public class FundingInfoResult   { public double Latest { get; set; } public double Avg { get; set; } public string Status { get; set; } = ""; }
public class OiResult            { public long PrevOI { get; set; } public long CurrOI { get; set; } public double OiChange { get; set; } public string Direction { get; set; } = ""; public string Trend { get; set; } = ""; }
public class WhaleResult         { public double LongPct { get; set; } public double ShortPct { get; set; } public double Ratio { get; set; } public string Trend { get; set; } = ""; }
public class TakerResult         { public double BuyVol { get; set; } public double SellVol { get; set; } public double BuyRatio { get; set; } public string Direction { get; set; } = ""; public string Trend { get; set; } = ""; }
public class PremiumResult       { public double MarkPrice { get; set; } public double IndexPrice { get; set; } public double PremPct { get; set; } public string Direction { get; set; } = ""; }
public class BtcIndependenceResult { public double Correlation { get; set; } public string Independence { get; set; } = ""; public double Excess { get; set; } public double CoinReturn { get; set; } public double BtcReturn { get; set; } }
public class ArbitrageResult     { public List<string> Signals { get; set; } = new(); public double? AnnualYield { get; set; } public double? Premium { get; set; } }


public class SpreadAnalysisResult
{
    public double SpotPrice { get; set; }
    public double FuturesPrice { get; set; }
    public double SpreadPct { get; set; }
    public string SpreadStatus { get; set; } = "";
    public double SpotChange { get; set; }
    public double FuturesChange { get; set; }
    public string LeadLag { get; set; } = "";
    public string Advice { get; set; } = "";
}

public class SummaryResult       { public int Score { get; set; } public string Summary { get; set; } = ""; public string Advice { get; set; } = ""; public string Color { get; set; } = ""; public string Conclusion { get; set; } = ""; public List<string> Reasons { get; set; } = new(); public List<string> Risks { get; set; } = new(); }