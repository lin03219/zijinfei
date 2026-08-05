using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.ViewModels;

public partial class CoinAnalysisViewModel : ObservableObject
{
    private readonly BinanceApiService _api = new();
    private readonly DatabaseService _db;
    private CancellationTokenSource? _cts;

    [ObservableProperty] private string _symbol = string.Empty;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private bool _isQueryingHolder;
    [ObservableProperty] private bool _isTechExpanded;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHolderResult))]
    private HolderQueryResult? _holderResult;

    public bool HasHolderResult => HolderResult != null;
    [ObservableProperty] private string _status = "输入币种后点击分析";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private AnalysisResult? _result;

    public bool HasResult => Result != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrevious))]
    private Models.AnalysisHistory? _previousAnalysis;
    public bool HasPrevious => PreviousAnalysis != null;
    [ObservableProperty] private int _scoreChange;
    [ObservableProperty] private string _scoreChangeText = "";

    public CoinAnalysisViewModel() : this(null!, "", "") { }
    public CoinAnalysisViewModel(DatabaseService db) : this(db, "", "") { }
    public CoinAnalysisViewModel(DatabaseService db, string initialSymbol = "", string autoAction = "")
    {
        _db = db;
        if (!string.IsNullOrWhiteSpace(initialSymbol))
        {
            Symbol = initialSymbol;
            // 坑位直达：自动执行分析或持有查询
            if (autoAction == "analyze")
                _ = AnalyzeAsync();
            else if (autoAction == "holder")
                _ = QueryHolderAsync();
        }
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        var sym = Symbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        IsAnalyzing = true;
        Result = null;
        PreviousAnalysis = null;
        Status = string.Format("正在拉取 {0} 数据...", sym);

        try
        {
            var raw = await _api.FetchAsync(sym, _cts.Token);
            if (_cts.IsCancellationRequested) return;

            Status = string.Format("正在分析 {0}...", sym);
            Result = await Task.Run(() => BinanceAnalyzer.Analyze(raw), _cts.Token);

            if (Result.Symbol == "")
                Status = string.Format("未找到 {0} 的数据", sym);
            else
            {
                Status = string.Format("{0} 分析完成", Result.Symbol);
                if (_db != null)
                {
                    try
                    {
                        PreviousAnalysis = await _db.GetLatestAnalysisAsync(Result.Symbol);
                        if (PreviousAnalysis != null)
                        {
                            ScoreChange = Result.Summary.Score - PreviousAnalysis.Score;
                            ScoreChangeText = ScoreChange > 0
                                ? string.Format("▲ 趋势转好 +{0}分", ScoreChange)
                                : ScoreChange < 0
                                    ? string.Format("▼ 趋势转差 {0}分", ScoreChange)
                                    : "● 趋势持平";
                        }
                        await _db.SaveAnalysisHistoryAsync(new Models.AnalysisHistory
                        {
                            Symbol = Result.Symbol,
                            Score = Result.Summary.Score,
                            Summary = Result.Summary.Summary,
                            Conclusion = Result.Summary.Conclusion,
                            Price = Result.Price,
                            Change24h = Result.Change24h,
                            CreatedAt = DateTime.Now
                        });
                    }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            Status = "分析已取消";
        }
        catch (Exception ex)
        {
            Status = "分析失败: " + ex.Message;
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    [RelayCommand]
    private async Task QueryHolderAsync()
    {
        var sym = Symbol.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(sym)) return;

        IsQueryingHolder = true;
        HolderResult = null;
        Status = string.Format("正在查询 {0} 持有者链接...", sym);

        try
        {
            HolderResult = await CoinGeckoService.QueryAsync(sym);
            if (HolderResult.Error != null)
                Status = HolderResult.Error;
            else if (HolderResult.Links.Count == 0)
                Status = string.Format("{0} 无合约地址数据", sym);
            else
                Status = string.Format("{0} 持有链接查询完成 ({1}条链)", HolderResult.SearchName ?? sym, HolderResult.Links.Count);
        }
        catch (Exception ex)
        {
            Status = "查询失败: " + ex.Message;
        }
        finally
        {
            IsQueryingHolder = false;
        }
    }
}