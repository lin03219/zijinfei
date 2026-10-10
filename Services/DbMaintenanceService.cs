using System;
using System.Threading;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 数据库维护：定期清掉过期的链上明细，并回收磁盘。
///
/// 设计要点（老板 2026-09-28 定）：
/// - **不用「每天 24 点整触发」** —— 软件那时不一定开着，整点定时会永久漏掉。
///   改成「**启动时检查一次 + 运行中每 6 小时补查**」，只要距上次清理超过 24 小时就清，漏不掉。
/// - **清理后 VACUUM**：SQLite 的 DELETE 只标记空间可复用，文件不会变小，要 VACUUM 才真正还盘。
/// - **成分快照不在这里清**：它是「每币×每家一条」的覆盖写，上限 40 行 ≈ 20KB，本来就不会增长。
/// </summary>
public class DbMaintenanceService
{
    /// <summary>保留天数的兜底值（正常走配置 <see cref="AppConfig.ChainRetainDays"/>，默认 15）。
    /// 实测每行含索引约 470 字节，就算 10 个活跃币也才约 4.7MB/天 —— 15 天 ≈ 70MB，压力很小。</summary>
    private const int DefaultRetainDays = 15;

    /// <summary>两次清理之间至少隔这么久（避免频繁 VACUUM）。</summary>
    private const int MinIntervalHours = 24;

    /// <summary>运行中每隔这么久补查一次（覆盖长时间不关机的场景）。</summary>
    private const int CheckEveryHours = 6;

    private readonly DatabaseService _db;
    private readonly Func<AppConfig> _configProvider;
    private readonly object _gate = new();
    private Timer? _timer;

    /// <summary>日志回调（接到主窗口的日志里）。</summary>
    public event Action<string>? OnLog;

    public DbMaintenanceService(DatabaseService db, Func<AppConfig> configProvider)
    {
        _db = db;
        _configProvider = configProvider;
    }

    /// <summary>启动：立刻查一次（距上次超过 24 小时就清），之后每 6 小时补查。</summary>
    public void Start()
    {
        RunIfDue();
        _timer = new Timer(_ => RunIfDue(), null,
            TimeSpan.FromHours(CheckEveryHours), TimeSpan.FromHours(CheckEveryHours));
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>到期才清；没到期直接返回。</summary>
    public void RunIfDue()
    {
        if (!Monitor.TryEnter(_gate)) return;   // 上一轮还在跑就跳过
        try
        {
            var cfg = _configProvider();
            var last = cfg.LastDbCleanupAt;
            if (last != default(DateTime) && (DateTime.Now - last).TotalHours < MinIntervalHours) return;

            var days = cfg.ChainRetainDays >= 1 ? cfg.ChainRetainDays : DefaultRetainDays;
            var deleted = _db.CleanOldChainEvents(days);

            cfg.LastDbCleanupAt = DateTime.Now;
            try { ConfigService.Save(cfg); } catch { }

            OnLog?.Invoke(deleted > 0
                ? $"[维护] 已清理 {days} 天前的链上明细（{deleted} 条）并回收磁盘"
                : $"[维护] 链上明细无过期数据（保留 {days} 天）");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke("[维护] 清理失败：" + ex.Message);
        }
        finally { Monitor.Exit(_gate); }
    }
}
