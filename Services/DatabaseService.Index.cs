using System;
using System.Collections.Generic;
using System.Text.Json;
using Dapper;
using FundingRateMonitor.Models;
using Microsoft.Data.Sqlite;

namespace FundingRateMonitor.Services;

/// <summary>
/// 指数成分快照的持久化（与 fundingrate.db 同库）。
///
/// 为什么需要：成分窗口关闭时存一份，下次打开同一个币时拿它当基线，
/// 把「成分增删 / 权重变化」高亮出来；同时它也是飞书提醒的对比基线。
///
/// 存储策略：**每个 (币种, 交易所) 只保留最新一条**（覆盖写）。
/// 一条约 500 字节 —— 10 个币 × 4 家 ≈ 20KB 封顶，磁盘几乎无感。
/// </summary>
public partial class DatabaseService
{
    /// <summary>写入串行锁（SQLite 单文件并发写会 database is locked）。</summary>
    private static readonly object _indexDbLock = new();

    private void InitializeIndexTables()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute(@"
            CREATE TABLE IF NOT EXISTS IndexConstituentSnapshots (
                Symbol TEXT NOT NULL,
                Exchange TEXT NOT NULL,
                CapturedAt TEXT NOT NULL,
                IndexSymbol TEXT,
                IndexPrice REAL NOT NULL DEFAULT 0,
                ContractPrice REAL NOT NULL DEFAULT 0,
                ComponentsJson TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (Symbol, Exchange)
            );");

            // 「变化前」快照 —— 后台推完飞书会把新成分存成新基线，界面再比就没得比；
            // 单独留一份"变化前长什么样"，界面打开时拿它当基线，就能把那几处变化标出来。
            //
            // CapturedAt = 变化**前**那份快照是什么时候存的；
            // DetectedAt = **发现这次变化**的时刻（2026-10-01 加）。
            // 老板要的是后者 —— 原来只有前者，界面上的「上次变化 15:40」其实是基线时间，
            // 不是变化时间，等于把时间标错了一格。
            conn.Execute(@"
            CREATE TABLE IF NOT EXISTS IndexConstituentPrevSnapshots (
                Symbol TEXT NOT NULL,
                Exchange TEXT NOT NULL,
                CapturedAt TEXT NOT NULL,
                DetectedAt TEXT NOT NULL DEFAULT '',
                ComponentsJson TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (Symbol, Exchange)
            );");

            // 老库迁移：上面的 CREATE TABLE IF NOT EXISTS 对**已存在**的表不生效，列不会补上，
            // 得单独 ALTER 一次。新库走不到这里（列已存在 → ALTER 抛 → 吞掉）。
            try { conn.Execute("ALTER TABLE IndexConstituentPrevSnapshots ADD COLUMN DetectedAt TEXT NOT NULL DEFAULT ''"); }
            catch { }
    }

    /// <summary>保存某币在四家的成分快照（同一 币种+交易所 覆盖旧记录）。</summary>
    public void SaveIndexSnapshot(string symbol, IEnumerable<IndexSnapshot> snapshots)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        if (sym.Length == 0) return;
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        lock (_indexDbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();
            foreach (var s in snapshots)
            {
                // 没取到数据的那家不写，免得把有效基线覆盖成空的
                if (!s.HasData) continue;

                // ⚠️ 只存「真实存在」的成分，排除被移除的幽灵行：
                // ComputeDiff 为了让界面能渲染删除线，会把被移除的旧成分 Add 回 Components；
                // 若原样落库，下一轮它又被判成「上次有、这次没有」→ 每轮重复推同一条飞书（2026-09-30 修）。
                var clean = new List<IndexComponent>(s.Components.Count);
                foreach (var c in s.Components)
                    if (c.ChangeKind != ComponentChangeKind.Removed) clean.Add(c);
                if (clean.Count == 0) continue;

                var json = JsonSerializer.Serialize(clean);
                conn.Execute(@"
                    INSERT INTO IndexConstituentSnapshots
                        (Symbol, Exchange, CapturedAt, IndexSymbol, IndexPrice, ContractPrice, ComponentsJson)
                    VALUES (@Symbol, @Exchange, @CapturedAt, @IndexSymbol, @IndexPrice, @ContractPrice, @ComponentsJson)
                    ON CONFLICT(Symbol, Exchange) DO UPDATE SET
                        CapturedAt     = excluded.CapturedAt,
                        IndexSymbol    = excluded.IndexSymbol,
                        IndexPrice     = excluded.IndexPrice,
                        ContractPrice  = excluded.ContractPrice,
                        ComponentsJson = excluded.ComponentsJson;",
                    new
                    {
                        Symbol = sym,
                        Exchange = s.Exchange,
                        CapturedAt = now,
                        IndexSymbol = s.IndexSymbol,
                        IndexPrice = (double)s.IndexPrice,
                        ContractPrice = (double)s.ContractPrice,
                        ComponentsJson = json,
                    }, tx);
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// 记录「某家这次变化发生**之前**的成分」，顺带记下**发现变化的那一刻**。
    ///
    /// 为什么单独存：后台检测推完飞书后会把新成分存成新基线（<see cref="SaveIndexSnapshot"/>），
    /// 界面打开时读到的是"变化后"，再跟当前比就什么都看不到 —— 这就是
    /// 「飞书说变了、点进软件却看不到」的根因。留一份变化前的状态即可回看（2026-10-01）。
    /// </summary>
    /// <param name="at">变化**前**那份快照的采集时间（基线时间）。</param>
    /// <param name="detectedAt">**发现这次变化**的时刻 —— 界面要显示的是这个，不是 <paramref name="at"/>。</param>
    public void SavePrevSnapshot(string symbol, string exchange, List<IndexComponent> components,
                                 DateTime at, DateTime detectedAt)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        if (sym.Length == 0 || components == null || components.Count == 0) return;

        // 排除被移除的幽灵行：ComputeDiff 会给 oldComponents 里的对象打上 Removed 标记并复用同一批对象
        var clean = new List<IndexComponent>(components.Count);
        foreach (var c in components)
            if (c.ChangeKind != ComponentChangeKind.Removed) clean.Add(c);
        if (clean.Count == 0) return;

        try
        {
            lock (_indexDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                conn.Execute(@"
                    INSERT INTO IndexConstituentPrevSnapshots (Symbol, Exchange, CapturedAt, DetectedAt, ComponentsJson)
                    VALUES (@Symbol, @Exchange, @CapturedAt, @DetectedAt, @ComponentsJson)
                    ON CONFLICT(Symbol, Exchange) DO UPDATE SET
                        CapturedAt     = excluded.CapturedAt,
                        DetectedAt     = excluded.DetectedAt,
                        ComponentsJson = excluded.ComponentsJson;",
                    new
                    {
                        Symbol = sym,
                        Exchange = exchange ?? "",
                        CapturedAt = at.ToString("yyyy-MM-dd HH:mm:ss"),
                        DetectedAt = detectedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        ComponentsJson = JsonSerializer.Serialize(clean),
                    });
            }
        }
        catch { }
    }

    /// <summary>
    /// 读取「上次变化前」的成分：交易所 → 快照行（含**发现变化的时刻**）。没有记录的家不出现。
    /// </summary>
    public Dictionary<string, IndexSnapshotRow> LoadPrevSnapshot(string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        var result = new Dictionary<string, IndexSnapshotRow>();
        if (sym.Length == 0) return result;
        try
        {
            lock (_indexDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                var rows = conn.Query(@"
                    SELECT Exchange, CapturedAt, DetectedAt, ComponentsJson
                    FROM IndexConstituentPrevSnapshots WHERE Symbol = @Symbol",
                    new { Symbol = sym });
                foreach (var r in rows)
                {
                    var exch = (string)r.Exchange;
                    if (!DateTime.TryParse((string)r.CapturedAt, out var at)) continue;
                    // 老库那批记录没有 DetectedAt，退回基线时间 —— 至少不显示成空的
                    var detected = DateTime.TryParse(r.DetectedAt as string, out var dt) ? dt : at;
                    List<IndexComponent>? list = null;
                    try { list = JsonSerializer.Deserialize<List<IndexComponent>>((string)r.ComponentsJson); } catch { }
                    if (list == null || list.Count == 0) continue;
                    result[exch] = new IndexSnapshotRow
                    {
                        CapturedAt = at,
                        DetectedAt = detected,
                        Components = list,
                    };
                }
            }
        }
        catch { }
        return result;
    }

    /// <summary>清除某币的「变化前」记录（界面上点 ✕ 之后，回到普通对比）。</summary>
    public void ClearPrevSnapshot(string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        if (sym.Length == 0) return;
        try
        {
            lock (_indexDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                conn.Execute("DELETE FROM IndexConstituentPrevSnapshots WHERE Symbol = @Symbol", new { Symbol = sym });
            }
        }
        catch { }
    }

    /// <summary>
    /// 读取某币上次保存的成分：交易所 → 快照行。
    /// 除了成分本身，还带出指数价 / 合约价 —— 界面打开时先用这一屏渲染，不用干等网络（秒开）。
    /// </summary>
    public Dictionary<string, IndexSnapshotRow> LoadIndexSnapshot(string symbol)
    {
        var sym = (symbol ?? "").ToUpperInvariant().Trim();
        var result = new Dictionary<string, IndexSnapshotRow>();
        if (sym.Length == 0) return result;
        try
        {
            lock (_indexDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                var rows = conn.Query(@"
                    SELECT Exchange, CapturedAt, IndexSymbol, IndexPrice, ContractPrice, ComponentsJson
                    FROM IndexConstituentSnapshots WHERE Symbol = @Symbol",
                    new { Symbol = sym });
                foreach (var r in rows)
                {
                    var exch = (string)r.Exchange;
                    if (!DateTime.TryParse((string)r.CapturedAt, out var at)) continue;
                    List<IndexComponent>? list = null;
                    try { list = JsonSerializer.Deserialize<List<IndexComponent>>((string)r.ComponentsJson); } catch { }

                    // 兼容修复前写坏的存量快照：里面混着被移除的幽灵行（ChangeKind=Removed）。
                    // 读出来直接丢掉，否则第一轮又会报一次「移除」。新快照这些字段已 [JsonIgnore]，
                    // 读回时恒为 None，不受影响（2026-09-30 幽灵行修复）。
                    if (list != null)
                    {
                        var keep = new List<IndexComponent>(list.Count);
                        foreach (var c in list)
                            if (c.ChangeKind != ComponentChangeKind.Removed) keep.Add(c);
                        list = keep;
                    }

                    result[exch] = new IndexSnapshotRow
                    {
                        CapturedAt = at,
                        IndexSymbol = r.IndexSymbol as string ?? "",
                        IndexPrice = Convert.ToDecimal(r.IndexPrice),
                        ContractPrice = Convert.ToDecimal(r.ContractPrice),
                        Components = list ?? new List<IndexComponent>(),
                    };
                }
            }
        }
        catch { }
        return result;
    }
}
