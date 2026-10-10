using System;
using System.Windows;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

/// <summary>
/// 数据库维护的接线（partial 扩展，避免主文件变长）。
///
/// 只做一件事：让 <see cref="DbMaintenanceService"/> 在启动时跑一次、之后每 6 小时补查 ——
/// 距上次清理超过 24 小时才会真正执行（清 7 天前的链上明细 + VACUUM 回收磁盘）。
/// </summary>
public partial class MainViewModel
{
    private DbMaintenanceService? _dbMaintenance;

    /// <summary>在 MainViewModel 构造函数里调用一次。</summary>
    private void InitDbMaintenance()
    {
        _dbMaintenance = new DbMaintenanceService(_db, () => _config);

        _dbMaintenance.OnLog += msg => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            InfoLog = msg;
            LogHistory.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            while (LogHistory.Count > 500) LogHistory.RemoveAt(0);
        });

        _dbMaintenance.Start();
    }
}
