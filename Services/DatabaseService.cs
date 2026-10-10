using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Dapper;
using FundingRateMonitor.Models;
using Microsoft.Data.Sqlite;

namespace FundingRateMonitor.Services;

/// <summary>
/// SQLite ���ݿ���񣬴洢�ʽ������ʷ��¼
/// </summary>
public partial class DatabaseService
{
    private readonly string _connectionString;
    public string ConnectionString => _connectionString;

    public DatabaseService(string dbPath)
    {
        _connectionString = $"Data Source={dbPath}";
        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute(@"
            CREATE TABLE IF NOT EXISTS FundingRateHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Symbol TEXT NOT NULL,
                Exchange TEXT NOT NULL,
                SettlementTime TEXT NOT NULL,
                FundingRate REAL NOT NULL,
                CollectedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_funding_rate_symbol_time 
                ON FundingRateHistory(Symbol, SettlementTime);

            CREATE TABLE IF NOT EXISTS CoinDetailSnapshots (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SessionId TEXT NOT NULL,
                Symbol TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                Exchange TEXT NOT NULL,
                SpotVolume TEXT,
                ContractVolume TEXT,
                OpenInterest TEXT,
                OiLongShort TEXT,
                CrossMargin TEXT,
                IsolatedMargin TEXT,
                CurrentRate TEXT,
                SettleInterval TEXT,
                WithdrawOn TEXT,
                WithdrawOff TEXT,
                DepositOn TEXT,
                DepositOff TEXT,
                SpotPrice TEXT,
                MarkPrice TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_snapshot_session
                ON CoinDetailSnapshots(SessionId);
            CREATE INDEX IF NOT EXISTS idx_snapshot_symbol_time
                ON CoinDetailSnapshots(Symbol, CreatedAt DESC);
        ");
            // 迁移：旧库补充 OiLongShort 列
            try { conn.Execute("ALTER TABLE CoinDetailSnapshots ADD COLUMN OiLongShort TEXT"); } catch { }
            InitializeMonitorTables();
            InitializeChainTables();       // 链上大额明细（ChainTransferEvents）
            InitializeIndexTables();       // 指数成分快照（IndexConstituentSnapshots）
    }

    public async Task SaveSettlementRecordsAsync(List<SettlementRecord> records)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        using var tx = conn.BeginTransaction();
        foreach (var r in records)
        {
            await conn.ExecuteAsync(
                @"INSERT OR IGNORE INTO FundingRateHistory (Symbol, Exchange, SettlementTime, FundingRate)
                  VALUES (@Symbol, @Exchange, @SettlementTime, @FundingRate)", r, tx);
        }
        tx.Commit();
    }

    public async Task<List<SettlementRecord>> QueryHistoryAsync(string symbol, IEnumerable<string> exchanges, int limit = 200)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var exchangeList = string.Join(",", exchanges.Select(e => $"'{e}'"));
        return (await conn.QueryAsync<SettlementRecord>(
            $@"SELECT Symbol, Exchange, SettlementTime, FundingRate 
               FROM FundingRateHistory 
               WHERE Symbol = @Symbol AND Exchange IN ({exchangeList})
               ORDER BY SettlementTime DESC
               LIMIT @Limit",
            new { Symbol = symbol.ToUpperInvariant(), Limit = limit })).AsList();
    }



    public async System.Threading.Tasks.Task InsertSnapshotAsync(string sessionId, string symbol, DateTime createdAt, System.Collections.Generic.List<FundingRateMonitor.Models.CoinDetailRow> rows)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await conn.OpenAsync();
        using var tx = conn.BeginTransaction();
        var ts = createdAt.ToString("yyyy-MM-dd HH:mm:ss");
        foreach (var r in rows)
        {
            await conn.ExecuteAsync(
                @"INSERT INTO CoinDetailSnapshots (SessionId, Symbol, CreatedAt, Exchange,
                    SpotVolume, ContractVolume, OpenInterest, OiLongShort, CrossMargin, IsolatedMargin,
                    CurrentRate, SettleInterval, WithdrawOn, WithdrawOff, DepositOn, DepositOff,
                    SpotPrice, MarkPrice)
                  VALUES (@SessionId, @Symbol, @CreatedAt, @Exchange,
                    @SpotVolume, @ContractVolume, @OpenInterest, @OiLongShort, @CrossMargin, @IsolatedMargin,
                    @CurrentRate, @SettleInterval, @WithdrawOn, @WithdrawOff, @DepositOn, @DepositOff,
                    @SpotPrice, @MarkPrice)",
                new
                {
                    SessionId = sessionId, Symbol = symbol, CreatedAt = ts, Exchange = r.Exchange,
                    SpotVolume = r.SpotVolume, ContractVolume = r.ContractVolume,
                    OpenInterest = r.OpenInterest, OiLongShort = r.OiLongShort, CrossMargin = r.CrossMargin,
                    IsolatedMargin = r.IsolatedMargin, CurrentRate = r.CurrentRate,
                    SettleInterval = r.SettlementInterval, WithdrawOn = r.WithdrawOn,
                    WithdrawOff = r.WithdrawOff, DepositOn = r.DepositOn,
                    DepositOff = r.DepositOff, SpotPrice = r.SpotPrice, MarkPrice = r.MarkPrice
                }, tx);
        }
        tx.Commit();
    }

    public async System.Threading.Tasks.Task<System.Collections.Generic.List<CoinDetailSnapshotGroup>> QuerySnapshotsAsync(string symbol)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(
            @"SELECT SessionId, CreatedAt, Exchange,
                SpotVolume, ContractVolume, OpenInterest, OiLongShort, CrossMargin, IsolatedMargin,
                CurrentRate, SettleInterval, WithdrawOn, WithdrawOff, DepositOn, DepositOff,
                SpotPrice, MarkPrice
              FROM CoinDetailSnapshots
              WHERE Symbol = @Symbol
              ORDER BY CreatedAt DESC",
            new { Symbol = symbol.ToUpperInvariant() });

        var groups = new System.Collections.Generic.List<CoinDetailSnapshotGroup>();
        CoinDetailSnapshotGroup? current = null;
        foreach (var r in rows)
        {
            var sid = (string)r.SessionId;
            if (current == null || current.SessionId != sid)
            {
                current = new CoinDetailSnapshotGroup
                {
                    SessionId = sid,
                    CreatedAt = DateTime.Parse((string)r.CreatedAt),
                    Rows = new System.Collections.Generic.List<FundingRateMonitor.Models.CoinDetailRow>()
                };
                groups.Add(current);
            }
            current!.Rows.Add(new FundingRateMonitor.Models.CoinDetailRow
            {
                Exchange = (string)r.Exchange,
                SpotVolume = r.SpotVolume as string ?? "��",
                ContractVolume = r.ContractVolume as string ?? "��",
                OpenInterest = r.OpenInterest as string ?? "��", OiLongShort = r.OiLongShort as string ?? "--",
                CrossMargin = r.CrossMargin as string ?? "��",
                IsolatedMargin = r.IsolatedMargin as string ?? "��",
                CurrentRate = r.CurrentRate as string ?? "��",
                SettlementInterval = r.SettleInterval as string ?? "��",
                WithdrawOn = r.WithdrawOn as string ?? "��API",
                WithdrawOff = r.WithdrawOff as string ?? "��API",
                DepositOn = r.DepositOn as string ?? "��API",
                DepositOff = r.DepositOff as string ?? "��API",
                SpotPrice = r.SpotPrice as string ?? "��",
                MarkPrice = r.MarkPrice as string ?? "��"
            });
        }
        return groups;
    }

    public async System.Threading.Tasks.Task DeleteSnapshotAsync(string sessionId)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            "DELETE FROM CoinDetailSnapshots WHERE SessionId = @SessionId",
            new { SessionId = sessionId });
    }

    public async System.Threading.Tasks.Task<int> CleanOldSnapshotsAsync(int days = 7)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        return await conn.ExecuteAsync("DELETE FROM CoinDetailSnapshots WHERE CreatedAt < @Cutoff", new { Cutoff = cutoff });
    }
}

public class CoinDetailSnapshotGroup
{
    public string SessionId { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public System.Collections.Generic.List<FundingRateMonitor.Models.CoinDetailRow> Rows { get; set; } = new();
}
