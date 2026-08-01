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

            CREATE TABLE IF NOT EXISTS Announcements (
                Id INTEGER PRIMARY KEY,
                Title TEXT NOT NULL,
                TitleZh TEXT NOT NULL DEFAULT '',
                Body TEXT NOT NULL DEFAULT '',
                BodyZh TEXT NOT NULL DEFAULT '',
                PublishTime TEXT NOT NULL,
                Keywords TEXT NOT NULL DEFAULT '',
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_announce_time 
                ON Announcements(PublishTime DESC);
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
            CREATE TABLE IF NOT EXISTS UpbitAnnouncements (
                Id INTEGER PRIMARY KEY,
                Title TEXT NOT NULL,
                TitleZh TEXT NOT NULL DEFAULT '',
                PublishTime TEXT NOT NULL,
                Keywords TEXT NOT NULL DEFAULT '',
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_upbit_announce_time 
                ON UpbitAnnouncements(PublishTime DESC);
            CREATE TABLE IF NOT EXISTS BithumbAnnouncements (
                Id INTEGER PRIMARY KEY,
                Title TEXT NOT NULL,
                TitleZh TEXT NOT NULL DEFAULT '',
                PublishTime TEXT NOT NULL,
                Keywords TEXT NOT NULL DEFAULT '',
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_bithumb_announce_time 
                ON BithumbAnnouncements(PublishTime DESC);
            CREATE TABLE IF NOT EXISTS TagHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Asset TEXT NOT NULL,
                TagType TEXT NOT NULL,
                IsAdded INTEGER NOT NULL DEFAULT 0,
                ChangeTime TEXT NOT NULL,
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_tag_history_time
                ON TagHistory(ChangeTime DESC);
            CREATE INDEX IF NOT EXISTS idx_snapshot_symbol_time
                ON CoinDetailSnapshots(Symbol, CreatedAt DESC);
        ");
            // 迁移：旧库补充 OiLongShort 列
            try { conn.Execute("ALTER TABLE CoinDetailSnapshots ADD COLUMN OiLongShort TEXT"); } catch { }
            InitializeMonitorTables();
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

    /// <summary>��ȡ��72Сʱ�ۼƷ��ʣ�����������</summary>
    public async Task<Dictionary<string, decimal>> Get72HourAccumulatedAsync(string symbol, IEnumerable<string> exchanges)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var exchangeList = string.Join(",", exchanges.Select(e => $"'{e}'"));
        var since = DateTime.Now.AddHours(-72);

        var rows = await conn.QueryAsync<(string Exchange, decimal Sum)>(
            $@"SELECT Exchange, COALESCE(SUM(FundingRate), 0) AS Sum
               FROM FundingRateHistory 
               WHERE Symbol = @Symbol 
                 AND Exchange IN ({exchangeList})
                 AND SettlementTime >= @Since
               GROUP BY Exchange",
            new { Symbol = symbol.ToUpperInvariant(), Since = since.ToString("yyyy-MM-dd HH:mm:ss") });

        return rows.ToDictionary(r => r.Exchange, r => Math.Round(r.Sum, 2));
    }

    /// <summary>���湫�棨�Ѵ�������ԣ�</summary>
    public async Task SaveAnnouncementAsync(long id, string title, string titleZh, string body, string bodyZh, DateTime publishTime, string keywords)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            @"INSERT OR REPLACE INTO Announcements (Id, Title, TitleZh, Body, BodyZh, PublishTime, Keywords)
              VALUES (@Id, @Title, @TitleZh, @Body, @BodyZh, @PublishTime, @Keywords)",
            new { Id = id, Title = title, TitleZh = titleZh, Body = body,
                  BodyZh = bodyZh, PublishTime = publishTime.ToString("yyyy-MM-dd HH:mm:ss"), Keywords = keywords });
    }

    /// <summary>���ؽ�N��Ĺ���</summary>
    public async Task<List<(long Id, string Title, string TitleZh, string Body, string BodyZh, DateTime PublishTime, string Keywords)>> LoadRecentAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var since = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        var rows = await conn.QueryAsync(
            @"SELECT Id, Title, TitleZh, Body, BodyZh, PublishTime, Keywords 
              FROM Announcements 
              WHERE PublishTime >= @Since
              ORDER BY PublishTime DESC",
            new { Since = since });
        return rows.Select(r => (
            (long)r.Id, (string)r.Title, (string)r.TitleZh, (string)r.Body, (string)r.BodyZh,
            DateTime.Parse((string)r.PublishTime), (string)r.Keywords
        )).ToList();
    }


    public async Task SaveUpbitAnnouncementAsync(long id, string title, string titleZh, DateTime publishTime, string keywords)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            @"INSERT OR REPLACE INTO UpbitAnnouncements (Id, Title, TitleZh, PublishTime, Keywords)
              VALUES (@Id, @Title, @TitleZh, @PublishTime, @Keywords)",
            new { Id = id, Title = title, TitleZh = titleZh,
                  PublishTime = publishTime.ToString("yyyy-MM-dd HH:mm:ss"), Keywords = keywords });
    }

    public async Task<List<(long Id, string Title, string TitleZh, DateTime PublishTime, string Keywords)>> LoadRecentUpbitAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var since = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        var rows = await conn.QueryAsync(
            @"SELECT Id, Title, TitleZh, PublishTime, Keywords 
              FROM UpbitAnnouncements 
              WHERE PublishTime >= @Since
              ORDER BY PublishTime DESC",
            new { Since = since });
        return rows.Select(r => (
            (long)r.Id, (string)r.Title, (string)r.TitleZh,
            DateTime.Parse((string)r.PublishTime), (string)r.Keywords
        )).ToList();
    }

    public async Task DeleteOldUpbitAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        await conn.ExecuteAsync(
            @"DELETE FROM UpbitAnnouncements WHERE PublishTime < @Cutoff",
            new { Cutoff = cutoff });
    }

    public async Task SaveBithumbAnnouncementAsync(long id, string title, string titleZh, DateTime publishTime, string keywords)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            @"INSERT OR REPLACE INTO BithumbAnnouncements (Id, Title, TitleZh, PublishTime, Keywords)
              VALUES (@Id, @Title, @TitleZh, @PublishTime, @Keywords)",
            new { Id = id, Title = title, TitleZh = titleZh,
                  PublishTime = publishTime.ToString("yyyy-MM-dd HH:mm:ss"), Keywords = keywords });
    }

    public async Task<List<(long Id, string Title, string TitleZh, DateTime PublishTime, string Keywords)>> LoadRecentBithumbAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var since = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        var rows = await conn.QueryAsync(
            @"SELECT Id, Title, TitleZh, PublishTime, Keywords 
              FROM BithumbAnnouncements 
              WHERE PublishTime >= @Since
              ORDER BY PublishTime DESC",
            new { Since = since });
        return rows.Select(r => (
            (long)r.Id, (string)r.Title, (string)r.TitleZh,
            DateTime.Parse((string)r.PublishTime), (string)r.Keywords
        )).ToList();
    }

    public async Task<List<long>> LoadBithumbKnownIdsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var since = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        var rows = await conn.QueryAsync<long>(
            @"SELECT Id FROM BithumbAnnouncements WHERE PublishTime >= @Since", new { Since = since });
        return rows.ToList();
    }

    public async Task DeleteOldBithumbAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        await conn.ExecuteAsync(
            @"DELETE FROM BithumbAnnouncements WHERE PublishTime < @Cutoff",
            new { Cutoff = cutoff });
    }

        /// <summary>ɾ������N��Ĺ���</summary>
    public async Task DeleteOldAnnouncementsAsync(int days = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        await conn.ExecuteAsync(
            "DELETE FROM Announcements WHERE PublishTime < @Cutoff",
            new { Cutoff = cutoff });
    }

    /// <summary>保存标签变更记录</summary>
    public async Task SaveTagChangeAsync(string asset, string tagType, bool isAdded)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            @"INSERT INTO TagHistory (Asset, TagType, IsAdded, ChangeTime)
              VALUES (@Asset, @TagType, @IsAdded, @ChangeTime)",
            new { Asset = asset, TagType = tagType, IsAdded = isAdded ? 1 : 0,
                  ChangeTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") });
    }

    /// <summary>查询标签变更历史</summary>
    public async Task<List<(string Asset, string TagType, bool IsAdded, DateTime Time)>> QueryTagHistoryAsync(int limit = 100)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(
            @"SELECT Asset, TagType, IsAdded, ChangeTime
              FROM TagHistory ORDER BY ChangeTime DESC LIMIT @Limit",
            new { Limit = limit });
        return rows.Select(r => (
            (string)r.Asset, (string)r.TagType, (int)r.IsAdded == 1,
            DateTime.Parse((string)r.ChangeTime)
        )).ToList();
    }

    /// <summary>获取标签趋势统计（近N小时新增/移除数）</summary>
    public async Task<Dictionary<string, int>> GetTagTrendAsync(int hours, string tagType)
    {
        var since = DateTime.Now.AddHours(-hours).ToString("yyyy-MM-dd HH:mm:ss");
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(
            @"SELECT IsAdded, COUNT(*) AS Cnt
              FROM TagHistory
              WHERE ChangeTime >= @Since AND TagType = @TagType
              GROUP BY IsAdded",
            new { Since = since, TagType = tagType });
        var result = new Dictionary<string, int> { ["added"] = 0, ["removed"] = 0 };
        foreach (var r in rows)
        {
            if ((int)r.IsAdded == 1)
                result["added"] = (int)r.Cnt;
            else
                result["removed"] = (int)r.Cnt;
        }
        return result;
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
