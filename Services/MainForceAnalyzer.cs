using System.Globalization;
using System.Text;
using System.Text.Json;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 主力分析计算层：纯静态函数，无 IO、无 UI。
/// 规格来自「币安单币主力分析 · WPF 对接说明」第 4 节，落地时按实盘口径统一了 3 处：
///   ① 主动买均价 = Σ(主动买额) / Σ(主动买量)（日线第 10 列 ÷ 第 9 列）
///   ② 箱体与 POC 偏离 > 15% 时，只按箱体 VWAP ±10%，不把离谱的 POC 拉进区间
///   ③ 砸盘分档按「价格从高到低」排（不按固定 T1~T4 序号，避免 POC 在现价上方时误导）
/// </summary>
public static class MainForceAnalyzer
{
    // ==================== 内部：日线一根 ====================

    private sealed class Bar
    {
        public DateTime Date;
        public double Open, High, Low, Close, Volume, QuoteVol, TakerBuyBase, TakerBuyQuote;
    }

    private sealed class BoxResult
    {
        public DateTime Start, End;
        public int Days;
        public double Vwap, Top, Bottom, AfterMaxGain;
    }

    // ==================== 入口 ====================

    public static MainForceResult Analyze(MainForceRawData raw, string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        var res = new MainForceResult { Symbol = sym };

        var bars = ParseDaily(raw.SpotDaily);
        if (bars.Count < 120)
        {
            res.HasData = false;
            res.Error = bars.Count == 0
                ? "未取到现货日线数据（该币可能没有现货交易对）"
                : $"现货日线只有 {bars.Count} 根（<120），算不出成本";
            return res;
        }

        // 现价首选 24h 行情的 lastPrice（比日线收盘更新）
        double price = bars[^1].Close;
        if (raw.SpotTicker != null)
        {
            try
            {
                var t = raw.SpotTicker.Value;
                price = G(t.GetProperty("lastPrice"));
                res.Change24h = G(t.GetProperty("priceChangePercent"));
                res.High24h = G(t.GetProperty("highPrice"));
                res.Low24h = G(t.GetProperty("lowPrice"));
            }
            catch { }
        }
        if (price <= 0) price = bars[^1].Close;
        res.Price = price;
        res.DataNote = $"现货日线 {bars.Count} 根（约 {bars.Count / 365.0:F1} 年）";

        var box = DetectAmbushBox(bars);
        double poc90 = CalcPoc(bars, 90);
        double vwap60 = CalcVwap(bars, 60);

        res.Cost = BuildCost(box, poc90, price);
        res.Stage = JudgeStage(bars, price, res.Cost.Base);
        res.DumpLevels = BuildDumpLevels(res.Cost.Base, box, vwap60, poc90, price);
        res.Gates = BuildGates(raw, sym, price);
        res.HedgeComment = BuildHedgeComment(res, price, res.Cost.Base, res.Stage.Primary);

        res.HasData = true;
        return res;
    }

    // ==================== 4.1 埋伏箱体检测 ====================

    private static BoxResult? DetectAmbushBox(List<Bar> bars)
    {
        int n = bars.Count, W = 21;

        var volPrefix = new double[n + 1];
        for (int i = 0; i < n; i++) volPrefix[i + 1] = volPrefix[i] + bars[i].Volume;

        var obv = new double[n];
        for (int i = 1; i < n; i++)
        {
            double v = bars[i].Volume;
            obv[i] = obv[i - 1] + (bars[i].Close > bars[i - 1].Close ? v
                                 : bars[i].Close < bars[i - 1].Close ? -v : 0);
        }

        bool Hit(int i)
        {
            if (i + W > n) return false;
            double hi = double.MinValue, lo = double.MaxValue, vsum = 0;
            for (int j = i; j < i + W; j++)
            {
                if (bars[j].High > hi) hi = bars[j].High;
                if (bars[j].Low < lo) lo = bars[j].Low;
                vsum += bars[j].Volume;
            }
            if (lo <= 0) return false;
            if ((hi - lo) / lo > 0.40) return false;                  // 振幅 ≤ 40%

            int pStart = Math.Max(0, i - 60);
            int pCount = i - pStart;
            if (pCount < 20) return false;                            // 前面样本太少，不判
            double pavg = (volPrefix[i] - volPrefix[pStart]) / pCount;
            if (pavg <= 0 || vsum / W > pavg * 0.9) return false;     // 量能 ≤ 前60日均量 ×0.9

            if (obv[i + W - 1] < obv[i]) return false;                // OBV 不下降
            return true;
        }

        var hits = new List<int>();
        for (int i = 0; i <= n - W; i++) if (Hit(i)) hits.Add(i);
        if (hits.Count == 0) return null;

        // 合并重叠窗口（起点落在上一段覆盖范围内即视为同一箱体）
        var segs = new List<(int start, int end)>();
        int cs = hits[0], ce = hits[0] + W - 1;
        for (int k = 1; k < hits.Count; k++)
        {
            if (hits[k] <= ce) ce = hits[k] + W - 1;
            else { segs.Add((cs, ce)); cs = hits[k]; ce = hits[k] + W - 1; }
        }
        segs.Add((cs, ce));

        var valid = segs.Where(s => s.end - s.start + 1 >= 10).ToList();
        if (valid.Count == 0) return null;

        // 取最近的一段 —— 「庄家成本」说的是当前这轮周期的埋伏。
        // ⚠ 不能取最早的：2.7 年前的箱体价格可能是现价的十倍（币价长期下台阶），
        //   拿它当成本会算出 0.09 这种荒谬的"现价倍数"（2026-10-10 踩过）。
        var (start, end) = valid[^1];

        double pv = 0, vv = 0, hi2 = double.MinValue, lo2 = double.MaxValue;
        for (int i = start; i <= end; i++)
        {
            double typ = (bars[i].High + bars[i].Low + bars[i].Close) / 3.0;
            pv += typ * bars[i].Volume;
            vv += bars[i].Volume;
            if (bars[i].High > hi2) hi2 = bars[i].High;
            if (bars[i].Low < lo2) lo2 = bars[i].Low;
        }
        if (vv <= 0) return null;
        double vwap = pv / vv;

        double afterHigh = 0;
        for (int i = end + 1; i < n; i++) if (bars[i].High > afterHigh) afterHigh = bars[i].High;

        return new BoxResult
        {
            Start = bars[start].Date,
            End = bars[end].Date,
            Days = end - start + 1,
            Vwap = vwap,
            Top = hi2,
            Bottom = lo2,
            AfterMaxGain = vwap > 0 ? (afterHigh - vwap) / vwap * 100 : 0,
        };
    }

    // ==================== 4.2 多锚点成本 ====================

    private static MainForceCost BuildCost(BoxResult? box, double poc90, double price)
    {
        var c = new MainForceCost { POC90 = poc90 };

        double baseV;
        if (box != null && box.Vwap > 0)
        {
            baseV = box.Vwap;
            c.HasBox = true;
            c.BoxTop = box.Top;
            c.AmbushGain = box.AfterMaxGain;
            c.AmbushPeriod = $"{box.Start:yyyy-MM-dd} ~ {box.End:MM-dd}（{box.Days} 天）";
        }
        else
        {
            baseV = poc90 > 0 ? poc90 : 0;
            c.HasBox = false;
        }

        c.Base = baseV;
        if (baseV <= 0)
        {
            c.Display = "—";
            c.Source = "无可用成本锚点";
            c.Confidence = "低";
            return c;
        }

        c.Multiple = price / baseV;

        if (box != null && poc90 > 0)
        {
            double diff = Math.Abs(poc90 - baseV) / baseV;
            if (diff < 0.15)
            {
                double mid = (baseV + poc90) / 2.0;
                c.Low = mid * 0.9; c.High = mid * 1.1;
                c.Confidence = "高（箱体与 POC 一致）";
                c.Source = $"埋伏箱体 VWAP ${baseV:F4} · 90 日 POC ${poc90:F4} 一致（取均值 ±10%）";
            }
            else
            {
                c.Low = baseV * 0.9; c.High = baseV * 1.1;
                c.Confidence = $"中（POC ${poc90:F4} 偏离 {diff * 100:F0}%，只按箱体）";
                c.Source = $"埋伏箱体 VWAP ${baseV:F4} ±10%（POC 偏离过大已排除）";
            }
        }
        else
        {
            c.Low = baseV * 0.9; c.High = baseV * 1.1;
            c.Confidence = box == null ? "中（未检出埋伏箱体，用 90 日 POC 代替）" : "中";
            c.Source = box == null ? $"90 日 POC ${baseV:F4} ±10%" : $"埋伏箱体 VWAP ${baseV:F4} ±10%";
        }

        c.Display = $"${c.Low:F4} ~ ${c.High:F4}";
        return c;
    }

    // ==================== 4.3 五阶段判定 ====================

    private static MainForceStage JudgeStage(List<Bar> bars, double price, double cost)
    {
        int n = bars.Count;
        double r7  = CloseChange(bars, 7);
        double r30 = CloseChange(bars, 30);
        double high60  = MaxHigh(bars, 60);
        double drawdown = high60 > 0 ? (high60 - price) / high60 * 100 : 0;
        double v7  = AvgVol(bars, 7);
        double v60 = AvgVol(bars, 60);
        double volRatio = v60 > 0 ? v7 / v60 : 1;
        double amp30 = Amp(bars, 30);
        double multiple = cost > 0 ? price / cost : 0;

        int acc = 0, push = 0, dist = 0, dump = 0, exhaust = 0;

        // 拉升
        if (r7 >= 15) push += 3; else if (r7 >= 7) push += 2; else if (r7 >= 3) push += 1;
        if (r30 >= 20) push += 1;
        if (volRatio >= 1.5 && r7 > 0) push += 1;

        // 派发
        if (r30 >= 20 && r7 < 0) dist += 2;                        // 修正规则 2
        if (multiple >= 1.8 && Math.Abs(r7) < 8) dist += 1;
        if (volRatio >= 1.5 && Math.Abs(r7) < 3) dist += 1;

        // 出货下跌
        if (r7 <= -8) dump += 2; else if (r7 <= -3) dump += 1;
        if (drawdown >= 25) dump += 1;

        // 消耗
        if (amp30 <= 15 && drawdown >= 25) exhaust += 2;
        if (volRatio < 0.7) exhaust += 1;

        // 吸筹
        if (amp30 <= 20 && volRatio < 0.9 && drawdown < 20) acc += 2;
        if (multiple > 0 && multiple < 1.3) acc += 1;

        // 修正规则 1：从 60 日高点回落 >15% → 拉升 −2
        if (drawdown > 15) push -= 2;
        // 修正规则 3：现价/成本倍数 >1.8 → 吸筹 −3、派发 +1
        if (multiple > 1.8) { acc -= 3; dist += 1; }

        var names  = new[] { "吸筹", "拉升", "派发", "出货下跌", "消耗" };
        var scores = new[] { acc, push, dist, dump, exhaust };

        int best = 0;
        for (int i = 1; i < scores.Length; i++) if (scores[i] > scores[best]) best = i;

        int second = -1;
        for (int i = 0; i < scores.Length; i++)
        {
            if (i == best) continue;
            if (second < 0 || scores[i] > scores[second]) second = i;
        }
        if (second >= 0 && scores[second] <= 0) second = -1;

        var items = new List<MainForceStageItem>();
        for (int i = 0; i < names.Length; i++)
            items.Add(new MainForceStageItem
            {
                Name = names[i],
                Score = scores[i],
                IsPrimary = i == best && scores[best] > 0,
                IsSecondary = i == second,
            });

        var ev = new StringBuilder();
        ev.Append($"近 7 日 {r7:+0.0;-0.0}%");
        ev.Append($" · 近 30 日 {r30:+0.0;-0.0}%");
        ev.Append($" · 60 日高点回落 {drawdown:F1}%");
        ev.Append($" · 量比 {volRatio:F2}");
        if (multiple > 0) ev.Append($" · 现价/成本 {multiple:F2} 倍");
        if (drawdown > 15) ev.Append("（回落 >15% → 拉升 −2）");
        if (multiple > 1.8) ev.Append("（倍数 >1.8 → 吸筹 −3、派发 +1）");

        return new MainForceStage
        {
            Primary = scores[best] > 0 ? names[best] : "无明显阶段",
            Secondary = second >= 0 ? names[second] : "",
            Evidence = ev.ToString(),
            All = items,
        };
    }

    // ==================== 4.4 砸盘分档 ====================

    private static List<MainForceLevel> BuildDumpLevels(double cost, BoxResult? box, double vwap60, double poc90, double price)
    {
        var raw = new List<(string name, double p)>
        {
            ("90 日 POC", poc90),
            ("60 日 VWAP", vwap60),
            ("成本 × 1.5", cost * 1.5),
            ("箱体上沿", box?.Top ?? 0),
        };

        var list = new List<MainForceLevel>();
        foreach (var (name, p) in raw)
        {
            if (p <= 0 || price <= 0) continue;
            double diff = (p - price) / price * 100;
            list.Add(new MainForceLevel
            {
                Name = name,
                Price = p,
                PriceText = $"${p:F4}",
                DiffPct = diff,
                DiffText = diff >= 0 ? $"已在现价上方 +{diff:F1}%" : $"{diff:F1}%",
                DiffColor = diff >= 0 ? "#1A7F4B" : "#C0392B",
            });
        }
        return list.OrderByDescending(l => l.Price).ToList();
    }

    // ==================== 4.5 对冲命门四格 ====================

    private static MainForceGate BuildGates(MainForceRawData raw, string symbol, double price)
    {
        var g = new MainForceGate();

        // —— 资金费率年化 ——
        double rate = 0; bool hasRate = false;
        if (raw.FundingRate != null)
        {
            try
            {
                var arr = raw.FundingRate.Value;
                if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    rate = G(arr[arr.GetArrayLength() - 1].GetProperty("fundingRate"));
                    hasRate = true;
                }
            }
            catch { }
        }

        double intervalH = 8;
        if (raw.FundingInfo != null)
        {
            try
            {
                var want = symbol + "USDT";
                foreach (var f in raw.FundingInfo.Value.EnumerateArray())
                {
                    if (string.Equals(f.GetProperty("symbol").GetString(), want, StringComparison.OrdinalIgnoreCase))
                    {
                        intervalH = f.GetProperty("fundingIntervalHours").GetInt32();
                        break;
                    }
                }
            }
            catch { }
        }
        if (intervalH <= 0) intervalH = 8;

        double annual = hasRate ? rate * (24.0 / intervalH) * 365.0 * 100.0 : 0;   // %
        double perDay = annual / 365.0;
        g.Cells.Add(new MainForceGateCell
        {
            Title = "费率年化",
            Value = hasRate ? $"{annual:+0.0;-0.0}%" : "—",
            Note = !hasRate ? "未取到费率"
                 : annual < 0 ? $"空头每天倒贴 {Math.Abs(perDay):F2}%"
                 : annual > 0 ? $"空头每天收息 {perDay:F2}%"
                 : "费率接近 0",
            Warn = hasRate && annual < 0,
        });

        // —— 期现基差（= 永续标记价 / 现货价 − 1，文档 4.5 口径）——
        double basis = 0; bool hasBasis = false;
        if (raw.Premium != null && price > 0)
        {
            try
            {
                double mp = G(raw.Premium.Value.GetProperty("markPrice"));
                basis = (mp / price - 1) * 100;
                hasBasis = true;
            }
            catch { }
        }
        g.Cells.Add(new MainForceGateCell
        {
            Title = "期现基差",
            Value = hasBasis ? $"{basis:+0.00;-0.00}%" : "—",
            Note = !hasBasis ? "未取到基差"
                 : basis > 0.05 ? "永续升水"
                 : basis < -0.05 ? "永续贴水"
                 : "基本平水",
            Warn = false,
        });

        // —— OI 分位（当前 OI 在近 30 天区间里的位置）——
        double oiPct = 0; bool hasOi = false;
        double curOi = 0;
        if (raw.OpenInterest != null)
        {
            try { curOi = G(raw.OpenInterest.Value.GetProperty("openInterest")); } catch { }
        }
        if (raw.OiHist != null)
        {
            try
            {
                double minV = double.MaxValue, maxV = double.MinValue, lastV = 0;
                int cnt = 0;
                foreach (var o in raw.OiHist.Value.EnumerateArray())
                {
                    double v = G(o.GetProperty("sumOpenInterest"));
                    if (v <= 0) continue;
                    if (v < minV) minV = v;
                    if (v > maxV) maxV = v;
                    lastV = v; cnt++;
                }
                if (cnt > 0 && maxV > minV)
                {
                    double now = curOi > 0 ? curOi : lastV;   // 优先「当前 OI」，退化用序列末值
                    oiPct = (now - minV) / (maxV - minV) * 100;
                    hasOi = true;
                }
            }
            catch { }
        }
        g.Cells.Add(new MainForceGateCell
        {
            Title = "OI 分位",
            Value = hasOi ? $"{oiPct:F0}%" : "—",
            Note = !hasOi ? "未取到 OI 历史"
                 : oiPct >= 80 ? "近 30 天偏高，杠杆盘拥挤"
                 : oiPct <= 20 ? "近 30 天偏低，杠杆盘退潮"
                 : "近 30 天中位",
            Warn = hasOi && oiPct >= 80,
        });

        // —— 大户多头占比 ——
        double topLong = 0; bool hasTop = false;
        if (raw.PositionRatio != null)
        {
            try
            {
                var arr = raw.PositionRatio.Value;
                if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    var last = arr[arr.GetArrayLength() - 1];
                    topLong = G(last.GetProperty("longAccount")) * 100;
                    hasTop = true;
                }
            }
            catch { }
        }
        g.Cells.Add(new MainForceGateCell
        {
            Title = "大户多头",
            Value = hasTop ? $"{topLong:F1}%" : "—",
            Note = !hasTop ? "未取到大户持仓比"
                 : topLong > 55 ? "多头明显占优"
                 : topLong < 45 ? "空头明显占优"
                 : "多空大致均衡",
            Warn = false,
        });

        return g;
    }

    // ==================== ④ 对冲视角解读 ====================

    private static string BuildHedgeComment(MainForceResult r, double price, double cost, string stage)
    {
        var sb = new StringBuilder();

        if (cost > 0 && r.Cost.Multiple > 0)
        {
            double m = r.Cost.Multiple;
            if (m >= 1.8)
                sb.Append($"现价是庄家成本的 {m:F2} 倍，浮盈极大，砸盘动机强（第 ② 条把「吸筹」压到负分就是这原因）。");
            else if (m >= 1.2)
                sb.Append($"现价是庄家成本的 {m:F2} 倍，主力已有浮盈，但不算极端。");
            else
                sb.Append($"现价只有庄家成本的 {m:F2} 倍，主力浮盈有限，砸盘空间不大。");
        }
        else
        {
            sb.Append("没有算出可靠的成本锚点，下方分档请谨慎参考。");
        }

        var below = r.DumpLevels.Where(l => l.DiffPct < 0).OrderByDescending(l => l.Price).FirstOrDefault();
        if (below != null)
            sb.Append($" 下方第一道支撑在 {below.PriceText}（{below.DiffText}），真跌下来先看这里。");
        else
            sb.Append(" 四条参考位都落在现价上方，下方几乎没有结构性承接，跌起来会很快。");

        if (r.Gates.Cells.Count > 0)
        {
            var f = r.Gates.Cells[0];
            if (f.Warn)
                sb.Append($" 费率那头对空头不利（年化 {f.Value}），这块成本要算进套利收益。");
            else if (f.Value != "—")
                sb.Append($" 费率那头对空头有利（年化 {f.Value}），套利可额外吃息。");
        }

        if (!string.IsNullOrEmpty(stage) && stage != "无明显阶段")
            sb.Append($" 当前判为「{stage}」阶段。");

        return sb.ToString();
    }

    // ==================== 解析与指标工具 ====================

    private static List<Bar> ParseDaily(JsonElement? el)
    {
        var list = new List<Bar>();
        if (el == null || el.Value.ValueKind != JsonValueKind.Array) return list;
        foreach (var k in el.Value.EnumerateArray())
        {
            try
            {
                list.Add(new Bar
                {
                    Date = DateTimeOffset.FromUnixTimeMilliseconds(k[0].GetInt64()).LocalDateTime.Date,
                    Open = G(k[1]), High = G(k[2]), Low = G(k[3]), Close = G(k[4]),
                    Volume = G(k[5]), QuoteVol = G(k[7]),
                    TakerBuyBase = G(k[9]), TakerBuyQuote = G(k[10]),
                });
            }
            catch { }
        }
        return list;
    }

    private static double CalcPoc(List<Bar> bars, int lookback)
    {
        int n = bars.Count;
        int b = Math.Min(lookback, n);
        if (b < 10) return 0;

        int start = n - b;
        double minP = double.MaxValue, maxP = double.MinValue;
        for (int i = start; i < n; i++)
        {
            if (bars[i].Low < minP) minP = bars[i].Low;
            if (bars[i].High > maxP) maxP = bars[i].High;
        }
        if (maxP <= minP) return bars[n - 1].Close;

        const int N = 50;
        var acc = new double[N];
        for (int i = start; i < n; i++)
        {
            double typ = (bars[i].High + bars[i].Low + bars[i].Close) / 3.0;
            int idx = (int)((typ - minP) / (maxP - minP) * (N - 1));
            if (idx < 0) idx = 0; else if (idx >= N) idx = N - 1;
            acc[idx] += bars[i].Volume;
        }
        int peak = 0;
        for (int i = 1; i < N; i++) if (acc[i] > acc[peak]) peak = i;
        return minP + (peak + 0.5) * (maxP - minP) / N;
    }

    private static double CalcVwap(List<Bar> bars, int lookback)
    {
        int n = bars.Count;
        int b = Math.Min(lookback, n);
        if (b <= 0) return 0;
        double pv = 0, vv = 0;
        for (int i = n - b; i < n; i++)
        {
            double typ = (bars[i].High + bars[i].Low + bars[i].Close) / 3.0;
            pv += typ * bars[i].Volume;
            vv += bars[i].Volume;
        }
        return vv > 0 ? pv / vv : bars[n - 1].Close;
    }

    private static double CloseChange(List<Bar> bars, int k)
    {
        int n = bars.Count;
        if (n <= k) return 0;
        double prev = bars[n - 1 - k].Close;
        return prev > 0 ? (bars[n - 1].Close - prev) / prev * 100 : 0;
    }

    private static double MaxHigh(List<Bar> bars, int k)
    {
        int n = bars.Count, b = Math.Min(k, n);
        double hi = 0;
        for (int i = n - b; i < n; i++) if (bars[i].High > hi) hi = bars[i].High;
        return hi;
    }

    private static double AvgVol(List<Bar> bars, int k)
    {
        int n = bars.Count, b = Math.Min(k, n);
        if (b <= 0) return 0;
        double s = 0;
        for (int i = n - b; i < n; i++) s += bars[i].Volume;
        return s / b;
    }

    private static double Amp(List<Bar> bars, int k)
    {
        int n = bars.Count, b = Math.Min(k, n);
        double hi = 0, lo = double.MaxValue;
        for (int i = n - b; i < n; i++)
        {
            if (bars[i].High > hi) hi = bars[i].High;
            if (bars[i].Low < lo) lo = bars[i].Low;
        }
        return lo > 0 ? (hi - lo) / lo * 100 : 0;
    }

    private static double G(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Number:
                return e.GetDouble();
            case JsonValueKind.String:
                return double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
            default:
                return 0;
        }
    }
}
