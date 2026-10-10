using System;
using System.Collections.Generic;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>一个采样点：时刻 + 四家的溢价（界面显示口径 = 负的实际溢价）。NaN 表示该家这一刻没数据。</summary>
public struct PremiumSample
{
    public long Ticks;
    public float B, Bi, O, K;

    public DateTime At => new(Ticks);

    public float Value(int ex) => ex switch
    {
        0 => B,
        1 => Bi,
        2 => O,
        _ => K
    };

    public void Set(int ex, float v)
    {
        if (ex == 0) B = v;
        else if (ex == 1) Bi = v;
        else if (ex == 2) O = v;
        else K = v;
    }
}

/// <summary>一次资金费结算的标记（时刻 + 哪家 + 当时的费率）。</summary>
public struct PremiumMark
{
    public long Ticks;
    public int Ex;
    public float Rate;

    public DateTime At => new(Ticks);
}

/// <summary>给窗口用的只读快照（拷出来再画，避免长时间持锁）。</summary>
public sealed class PremiumSnapshot
{
    public string Symbol { get; set; } = "";
    public DateTime FirstAt { get; set; }
    public DateTime LastAt { get; set; }
    public List<PremiumSample> Points { get; set; } = new();
    public List<PremiumMark> Marks { get; set; } = new();
    public float[] Max { get; } = new float[4];
    public bool[] Has { get; } = new bool[4];
    public int[] IntervalHours { get; } = { 8, 8, 8, 8 };
}

/// <summary>
/// 溢价历史（**纯内存**）。
///
/// 老板定的规矩：币一从坑位移除、或软件一关，数据就没了 —— 不落库、磁盘占用恒为 0。
/// 采样跟随主循环的 1 秒节拍；两级降采样：最近 3 小时保持 1 秒粒度，
/// 更早的每 10 秒合并成 1 点（**取绝对值最大的那个**，别把插针平均抹平），滚动保留约 14 天。
/// 内存账：每点 24 字节 → 每币约 13 万点 ≈ 3 MB，3 个币约 9 MB。
/// </summary>
public sealed class PremiumHistoryStore
{
    public const int HotMax = 10800;        // 最近 3 小时（1 秒粒度）
    public const int ColdMax = 120000;      // 更早（10 秒粒度）≈ 13.9 天
    private const int MergeBatch = 10;      // 每次合并几个点
    private const int MinSampleMs = 900;    // 采样最小间隔（跟 1 秒主循环对齐，防抖）
    private const int MarkMax = 4000;

    private sealed class Series
    {
        public DateTime FirstAt;
        public DateTime LastSampleAt;
        public readonly List<PremiumSample> Hot = new();
        public readonly List<PremiumSample> Cold = new();
        public readonly List<PremiumMark> Marks = new();
        public readonly DateTime[] LastPeriod = new DateTime[4];
        // ⚠ 必须从**负无穷**起，不能从 0 起：界面上的溢价显示值 = 负的实际溢价，绝大多数时候是负数，
        //    从 0 起的话 `v > Max` 永远不成立，"最高点差"会一直显示 0.00（2026-10-10 实测抓到）。
        public readonly float[] Max =
        {
            float.NegativeInfinity, float.NegativeInfinity,
            float.NegativeInfinity, float.NegativeInfinity
        };
        public readonly bool[] Has = new bool[4];
        public readonly int[] Iv = { 8, 8, 8, 8 };
        public bool Started;
    }

    private readonly Dictionary<string, Series> _map = new();
    private readonly object _lock = new();

    /// <summary>采样一次。同一币 1 秒内重复调用直接忽略。</summary>
    public void Record(CoinSlot slot)
    {
        if (slot == null || string.IsNullOrEmpty(slot.Symbol)) return;

        var now = DateTime.Now;
        decimal?[] prem =
        {
            slot.BinancePremiumDisplay, slot.BybitPremiumDisplay,
            slot.OkxPremiumDisplay,     slot.KucoinPremiumDisplay
        };
        decimal?[] rate =
        {
            slot.BinanceRate, slot.BybitRate, slot.OkxRate, slot.KucoinRate
        };
        int[] iv =
        {
            Norm(slot.BinanceInterval), Norm(slot.BybitInterval),
            Norm(slot.OkxInterval),     Norm(slot.KucoinInterval)
        };

        lock (_lock)
        {
            if (!_map.TryGetValue(slot.Symbol, out var s))
            {
                s = new Series { FirstAt = now };
                _map[slot.Symbol] = s;
            }

            if (s.Started && (now - s.LastSampleAt).TotalMilliseconds < MinSampleMs) return;

            var smp = new PremiumSample
            {
                Ticks = now.Ticks,
                B = F(prem[0]), Bi = F(prem[1]), O = F(prem[2]), K = F(prem[3])
            };
            s.Hot.Add(smp);
            s.LastSampleAt = now;
            s.Started = true;

            for (int i = 0; i < 4; i++)
            {
                s.Iv[i] = iv[i];
                float v = smp.Value(i);
                if (float.IsNaN(v)) continue;
                s.Has[i] = true;
                if (v > s.Max[i]) s.Max[i] = v;
            }

            // 结算点：跨过一个结算周期边界就记一条（含当时的费率）
            for (int i = 0; i < 4; i++)
            {
                if (rate[i] is not { } r) continue;
                var ps = PeriodStart(now, iv[i]);
                if (s.LastPeriod[i] == default)
                {
                    s.LastPeriod[i] = ps;      // 首次只对齐，不记点
                }
                else if (ps > s.LastPeriod[i])
                {
                    s.LastPeriod[i] = ps;
                    s.Marks.Add(new PremiumMark { Ticks = ps.Ticks, Ex = i, Rate = (float)r });
                    if (s.Marks.Count > MarkMax) s.Marks.RemoveRange(0, s.Marks.Count - MarkMax);
                }
            }

            // 两级降采样：热层超了就往冷层合并
            while (s.Hot.Count > HotMax)
            {
                var merged = MergeWorst(s.Hot, MergeBatch);
                s.Hot.RemoveRange(0, MergeBatch);
                s.Cold.Add(merged);
            }
            if (s.Cold.Count > ColdMax) s.Cold.RemoveRange(0, s.Cold.Count - ColdMax);
        }
    }

    /// <summary>币移出坑位 → 直接丢掉（老板要的"移出即清空"）。</summary>
    public void Remove(string symbol)
    {
        if (string.IsNullOrEmpty(symbol)) return;
        lock (_lock) _map.Remove(symbol);
    }

    public void Clear()
    {
        lock (_lock) _map.Clear();
    }

    /// <summary>当前是否已经攒到数据（给窗口判断要不要显示"积累中"）。</summary>
    public bool Has(string symbol)
    {
        lock (_lock) return _map.TryGetValue(symbol, out var s) && (s.Hot.Count + s.Cold.Count) > 0;
    }

    public PremiumSnapshot? Get(string symbol)
    {
        if (string.IsNullOrEmpty(symbol)) return null;
        lock (_lock)
        {
            if (!_map.TryGetValue(symbol, out var s)) return null;

            var snap = new PremiumSnapshot
            {
                Symbol = symbol,
                FirstAt = s.FirstAt,
                LastAt = s.Started ? s.LastSampleAt : s.FirstAt
            };
            snap.Points.Capacity = s.Cold.Count + s.Hot.Count;
            snap.Points.AddRange(s.Cold);
            snap.Points.AddRange(s.Hot);
            snap.Marks.AddRange(s.Marks);
            for (int i = 0; i < 4; i++)
            {
                snap.Max[i] = s.Max[i];
                snap.Has[i] = s.Has[i];
                snap.IntervalHours[i] = s.Iv[i];
            }
            return snap;
        }
    }

    // ==================== 内部工具 ====================

    /// <summary>每 10 秒合并成 1 点：对每一家各取绝对值最大的那个（保住插针，别被平均抹平）。</summary>
    private static PremiumSample MergeWorst(List<PremiumSample> src, int take)
    {
        if (take > src.Count) take = src.Count;
        var r = new PremiumSample { Ticks = src[take / 2].Ticks };
        for (int e = 0; e < 4; e++)
        {
            float best = float.NaN, bestAbs = -1f;
            for (int i = 0; i < take; i++)
            {
                float v = src[i].Value(e);
                if (float.IsNaN(v)) continue;
                float a = Math.Abs(v);
                if (a > bestAbs) { bestAbs = a; best = v; }
            }
            r.Set(e, best);
        }
        return r;
    }

    /// <summary>该时刻所属的结算周期起点（本地整点对齐。UTC+8 是整数偏移，所以本地对齐即可）。</summary>
    private static DateTime PeriodStart(DateTime t, int iv)
    {
        int h = t.Hour;
        return new DateTime(t.Year, t.Month, t.Day, h - h % iv, 0, 0);
    }

    private static int Norm(int iv) => iv is 1 or 2 or 4 or 8 ? iv : 8;

    /// <summary>decimal? → float（无数据给 NaN）。精度只要 0.01%，float 绰绰有余。</summary>
    private static float F(decimal? d) => d.HasValue ? (float)d.Value : float.NaN;
}
