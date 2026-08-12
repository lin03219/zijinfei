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
