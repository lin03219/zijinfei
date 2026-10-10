using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FundingRateMonitor.Models;
using Microsoft.Data.Sqlite;

namespace FundingRateMonitor.Services;

/// <summary>
/// 链上大额转账明细的持久化（与 FundingRateHistory 共用同一个 fundingrate.db）。
///
/// 为什么需要：明细原先只在内存（进程退出即丢、每天 00:00 也清），
/// 落库之后重启软件仍能在窗口里看到历史，且能按符号回看。
/// </summary>
public partial class DatabaseService
{
    /// <summary>写入串行锁：SQLite 单文件并发写会 database is locked</summary>
    private static readonly object _chainDbLock = new();

    private void InitializeChainTables()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute(@"
            CREATE TABLE IF NOT EXISTS ChainTransferEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DedupKey TEXT NOT NULL,
                Symbol TEXT NOT NULL,
                ChainKey TEXT NOT NULL,
                OccurredAt TEXT NOT NULL,
                FromAddress TEXT NOT NULL,
                ToAddress TEXT NOT NULL,
                Amount REAL NOT NULL,
                UsdValue REAL NOT NULL,
                Direction INTEGER NOT NULL DEFAULT 0,
                Category INTEGER NOT NULL DEFAULT 0,
                FromLabel TEXT,
                ToLabel TEXT,
                BlockNumber INTEGER NOT NULL DEFAULT 0,
                IsBackfill INTEGER NOT NULL DEFAULT 0,
                SavedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_chain_event_dedup ON ChainTransferEvents(DedupKey);
            CREATE INDEX IF NOT EXISTS idx_chain_event_symbol_time ON ChainTransferEvents(Symbol, OccurredAt DESC);
        ");
    }

    /// <summary>去重键：同一条链上同一块的同一个 (from,to,金额) 只存一次（回溯重复拉也不会重复入库）</summary>
    public static string ChainDedupKey(ChainTransferEvent e)
        => string.Format("{0}|{1}|{2}|{3}|{4}",
            e.ChainKey, e.BlockNumber, e.From.ToLowerInvariant(), e.To.ToLowerInvariant(), e.UsdValue.ToString("F2"));

    public void SaveChainEvent(ChainTransferEvent e) => SaveChainEvents(new[] { e });

    /// <summary>批量写入（回溯一次几百条，走一个事务）</summary>
    public void SaveChainEvents(IEnumerable<ChainTransferEvent> events)
    {
        var list = events as IList<ChainTransferEvent> ?? events.ToList();
        if (list.Count == 0) return;

        try
        {
            lock (_chainDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();
                foreach (var e in list)
                {
                    conn.Execute(@"
                        INSERT OR IGNORE INTO ChainTransferEvents
                        (DedupKey, Symbol, ChainKey, OccurredAt, FromAddress, ToAddress,
                         Amount, UsdValue, Direction, Category, FromLabel, ToLabel, BlockNumber, IsBackfill)
                        VALUES
                        (@DedupKey, @Symbol, @ChainKey, @OccurredAt, @FromAddress, @ToAddress,
                         @Amount, @UsdValue, @Direction, @Category, @FromLabel, @ToLabel, @BlockNumber, @IsBackfill)",
                        new
                        {
                            DedupKey = ChainDedupKey(e),
                            e.Symbol,
                            e.ChainKey,
                            OccurredAt = e.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                            FromAddress = e.From,
                            ToAddress = e.To,
                            e.Amount,
                            e.UsdValue,
                            Direction = (int)e.Direction,
                            Category = (int)e.Category,
                            e.FromLabel,
                            e.ToLabel,
                            BlockNumber = (long)e.BlockNumber,
                            IsBackfill = e.IsBackfill ? 1 : 0,
                        }, tx);
                }
                tx.Commit();
            }
        }
        catch { }
    }

    /// <summary>读某个币最近的大额明细（时间倒序），上限 limit 条</summary>
    public List<ChainTransferEvent> QueryChainEvents(string symbol, int limit)
    {
        var list = new List<ChainTransferEvent>();
        try
        {
            lock (_chainDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                var rows = conn.Query(@"
                    SELECT * FROM ChainTransferEvents
                    WHERE Symbol = @symbol
                    ORDER BY OccurredAt DESC, Id DESC
                    LIMIT @limit", new { symbol, limit });

                foreach (var r in rows)
                {
                    DateTime.TryParse((string)r.OccurredAt, out var t);
                    list.Add(new ChainTransferEvent
                    {
                        Time = t,
                        Symbol = (string)r.Symbol,
                        ChainKey = (string)r.ChainKey,
                        From = (string)r.FromAddress,
                        To = (string)r.ToAddress,
                        Amount = (decimal)(double)r.Amount,
                        UsdValue = (decimal)(double)r.UsdValue,
                        Direction = (TransferDirection)Convert.ToInt32(r.Direction),
                        Category = (TransferCategory)Convert.ToInt32(r.Category),
                        FromLabel = (string?)r.FromLabel ?? "",
                        ToLabel = (string?)r.ToLabel ?? "",
                        BlockNumber = (ulong)Convert.ToInt64(r.BlockNumber),
                        IsBackfill = Convert.ToInt32(r.IsBackfill) == 1,
                    });
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 清掉超过 days 天的链上明细，避免库无限增长。返回删除的行数。
    ///
    /// ⚠️ 删完必须 VACUUM —— SQLite 的 DELETE 只把空间标记成「可复用」，**db 文件不会变小**，
    /// 只有 VACUUM 会重建文件真正把磁盘还回去（本机几 MB 的库，VACUUM 不到 1 秒）。
    /// </summary>
    /// <summary>
    /// 该币在该链上已存的最大块号（0 = 一条都没有）。**增量补数据据此只补缺口** ——
    /// 软件常驻时缺口往往只有几十块，几片就补完，请求量小、也不容易撞限流。
    /// </summary>
    public ulong GetLastChainBlock(string symbol, string chainKey)
    {
        try
        {
            lock (_chainDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                var v = conn.ExecuteScalar<long>(
                    "SELECT COALESCE(MAX(BlockNumber), 0) FROM ChainTransferEvents WHERE Symbol = @s AND ChainKey = @c",
                    new { s = (symbol ?? "").ToUpperInvariant().Trim(), c = chainKey ?? "" });
                return v > 0 ? (ulong)v : 0UL;
            }
        }
        catch { return 0UL; }
    }

    public int CleanOldChainEvents(int days = 7)
    {
        try
        {
            lock (_chainDbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                var deleted = conn.Execute(
                    "DELETE FROM ChainTransferEvents WHERE OccurredAt < datetime('now','localtime',@d)",
                    new { d = $"-{days} days" });
                if (deleted > 0) conn.Execute("VACUUM");
                return deleted;
            }
        }
        catch { return 0; }
    }
}
