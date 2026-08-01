using Dapper;
using Microsoft.Data.Sqlite;

namespace FundingRateMonitor.Services;

/// <summary>数据库扩展（partial class）</summary>
public partial class DatabaseService
{
    private void InitializeMonitorTables()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute(@"
            CREATE TABLE IF NOT EXISTS AnalysisHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Symbol TEXT NOT NULL,
                Score INTEGER NOT NULL DEFAULT 0,
                Summary TEXT NOT NULL DEFAULT '',
                Conclusion TEXT NOT NULL DEFAULT '',
                Price REAL NOT NULL DEFAULT 0,
                Change24h REAL NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_analysis_symbol_time
                ON AnalysisHistory(Symbol, CreatedAt DESC);
        ");
    }

    public async System.Threading.Tasks.Task SaveAnalysisHistoryAsync(Models.AnalysisHistory history)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.ExecuteAsync(
            @"INSERT INTO AnalysisHistory (Symbol, Score, Summary, Conclusion, Price, Change24h, CreatedAt)
              VALUES (@Symbol, @Score, @Summary, @Conclusion, @Price, @Change24h, @CreatedAt)",
            history);
    }

    public async System.Threading.Tasks.Task<Models.AnalysisHistory?> GetLatestAnalysisAsync(string symbol)
    {
        using var conn = new SqliteConnection(_connectionString);
        return await conn.QueryFirstOrDefaultAsync<Models.AnalysisHistory>(
            "SELECT * FROM AnalysisHistory WHERE Symbol = @Symbol ORDER BY CreatedAt DESC LIMIT 1",
            new { Symbol = symbol });
    }
}
