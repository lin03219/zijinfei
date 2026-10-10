using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Models;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

public partial class CoinDetailViewModel : ObservableObject
{
    private readonly CoinDetailService _service;
    private readonly DatabaseService _db;
    private string _symbol = "";
    private CoinSlot? _slot;

    [ObservableProperty] private string _title = "币种详情";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _hasRecentSnapshots;

    public ObservableCollection<CoinDetailRow> Rows { get; } = new();
    public ObservableCollection<CoinDetailSnapshotGroup> Snapshots { get; } = new();
    public ObservableCollection<CoinDetailSnapshotGroup> RecentSnapshots { get; } = new();

    public CoinDetailViewModel(DatabaseService db, AppConfig? config = null)
    {
        _service = new CoinDetailService(config);
        _db = db;
    }

    public async Task LoadAsync(string symbol, CoinSlot? slot = null)
    {
        _symbol = symbol.ToUpperInvariant();
        _slot = slot;
        IsLoading = true;
        try
        {
            Title = _symbol + " 币种详情";
            var rows = await _service.FetchAllAsync(_symbol);
            Rows.Clear();
            foreach (var r in rows)
            {
                if (slot != null)
                {
                    switch (r.Exchange)
                    {
                        case "币安":
                            r.CurrentRate = slot.BinanceRate?.ToString("+0.0000;-0.0000") ?? "—";
                            r.SettlementInterval = slot.BinanceInterval + "时";
                            break;
                        case "BIT":
                            r.CurrentRate = slot.BybitRate?.ToString("+0.0000;-0.0000") ?? "—";
                            r.SettlementInterval = slot.BybitInterval + "时";
                            break;
                        case "OK":
                            r.CurrentRate = slot.OkxRate?.ToString("+0.0000;-0.0000") ?? "—";
                            r.SettlementInterval = slot.OkxInterval + "时";
                            break;
                        case "KU":
                            r.CurrentRate = slot.KucoinRate?.ToString("+0.0000;-0.0000") ?? "—";
                            r.SettlementInterval = slot.KucoinInterval + "时";
                            break;
                    }
                }
                Rows.Add(r);
            }
            await LoadRecentSnapshotsAsync();
            await LoadSnapshotsAsync();
            await _db.CleanOldSnapshotsAsync();
        }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task Refresh()
    {
        await LoadAsync(_symbol, _slot);
    }

    [RelayCommand]
    private async Task TakeSnapshot()
    {
        if (Rows.Count == 0) return;
        try
        {
            var sessionId = Guid.NewGuid().ToString("N");
            var now = DateTime.Now;
            await _db.InsertSnapshotAsync(sessionId, _symbol, now, Rows.ToList());
            Status = "快照已保存 " + now.ToString("HH:mm:ss");
            await LoadRecentSnapshotsAsync();
            await LoadSnapshotsAsync();
            await _db.CleanOldSnapshotsAsync();
        }
        catch (Exception ex)
        {
            Status = "快照失败: " + ex.Message;
        }
    }

    /// <summary>
    /// 关窗时自动存一次快照（2026-10-09 老板要求）。
    /// 目的和指数成分窗口一致：**下次打开就能跟"上次你看的时候"对比**，
    /// 不用惦记着先点那个 📸 按钮。
    ///
    /// 和手动 <see cref="TakeSnapshot"/> 的区别：
    /// - **静默**：不更新 Status、不重载界面列表 —— 窗口马上就关了，那些都是白做
    /// - **同步等待落盘**：抢在窗口真正关闭之前写完，避免"窗口关了、写还没跑完"
    /// - 没数据直接跳过（打开就关的情况，Rows 是空的）
    ///
    /// 手动点过 📸 之后再关窗会多存一条，这是有意的：
    /// 手动那次是"你看的时候"，关窗这次是"你走的时候"，两者本来就可能不一样。
    /// 嫌多可以用快照上的删除按钮单独删掉。
    /// </summary>
    public void SaveSnapshotOnClose()
    {
        if (Rows.Count == 0) return;
        try
        {
            var snapshot = Rows.ToList();          // 先拷一份，避免写入期间集合被 UI 改
            var sessionId = Guid.NewGuid().ToString("N");
            var now = DateTime.Now;
            _db.InsertSnapshotAsync(sessionId, _symbol, now, snapshot).GetAwaiter().GetResult();
            _db.CleanOldSnapshotsAsync().GetAwaiter().GetResult();
        }
        catch { /* 存不上就算了，别让关窗报错 */ }
    }

    [RelayCommand]
    private async Task DeleteSnapshot(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        try
        {
            await _db.DeleteSnapshotAsync(sessionId);
            await LoadRecentSnapshotsAsync();
            await LoadSnapshotsAsync();
            await _db.CleanOldSnapshotsAsync();
            Status = "快照已删除";
        }
        catch (Exception ex)
        {
            Status = "删除失败: " + ex.Message;
        }
    }

    private async Task LoadSnapshotsAsync()
    {
        try
        {
            var groups = await _db.QuerySnapshotsAsync(_symbol);
            Snapshots.Clear();
            foreach (var g in groups)
                Snapshots.Add(g);
        }
        catch { }
    }

    private async Task LoadRecentSnapshotsAsync()
    {
        try
        {
            var groups = await _db.QuerySnapshotsAsync(_symbol);
            RecentSnapshots.Clear();
            foreach (var g in groups.Take(3))
                RecentSnapshots.Add(g);
            HasRecentSnapshots = RecentSnapshots.Count > 0;
        }
        catch { }
    }
}
