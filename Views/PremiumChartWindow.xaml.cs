using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.Views;

/// <summary>
/// 溢价走势窗口。两种形态：
///   · 单所（右键单击进来）—— 只画那一家
///   · 4 家竖排（右键双击进来）—— 哪家没有溢价数据，整块就不出现
/// 数据全部来自内存里的 <see cref="PremiumHistoryStore"/>，不读库、不落库。
/// </summary>
public partial class PremiumChartWindow : Window
{
    private static readonly string[] ExKeys = { "币安", "BIT", "OK", "KU" };

    private readonly PremiumHistoryStore _store;
    private readonly string _symbol;
    private readonly int? _only;
    private readonly PremiumViewport _view = new();
    private readonly List<PremiumChartControl> _charts = new();
    private readonly DispatcherTimer _timer;

    private List<int>? _shown;
    private List<PremiumSample> _points = new();
    private bool _everLoaded;
    private bool _sized;

    // 平滑：开着时按 15 秒滑动平均**预先算好**（每秒算一次），绘制时直接用 ——
    // 不在拖鼠标的每帧里重算十几万个点。
    private const int SmoothWin = 15;
    private bool _smoothOn;
    private readonly float[]?[] _sm = new float[]?[4];

    public PremiumChartWindow(PremiumHistoryStore store, string symbol, string? onlyExchange = null)
    {
        InitializeComponent();

        _store = store;
        _symbol = (symbol ?? "").ToUpperInvariant().Trim();

        if (!string.IsNullOrEmpty(onlyExchange))
        {
            int idx = Array.IndexOf(ExKeys, onlyExchange);
            _only = idx >= 0 ? idx : 0;
        }

        Title = $"{_symbol} · 溢价走势";
        TitleText.Text = $"{_symbol} · 溢价走势";
        TimeText.Text = "自进坑位起";

        ChartHost.MouseLeave += (_, _) => ClearHover();
        ResetBtn.Click += (_, _) => _view.Reset();
        SmoothChk.Checked += (_, _) => { _smoothOn = true; Reload(); };
        SmoothChk.Unchecked += (_, _) => { _smoothOn = false; Reload(); };

        Reload();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Reload();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    // ==================== 取数 ====================

    private void Reload()
    {
        var snap = _store.Get(_symbol);
        if (snap == null)
        {
            // 币被移出坑位 → 内存里的数据已经跟着清掉了，窗口自己关掉
            if (_everLoaded) Close();
            return;
        }
        _everLoaded = true;
        _points = snap.Points;

        var want = new List<int>();
        if (_only.HasValue)
        {
            want.Add(_only.Value);
        }
        else
        {
            for (int i = 0; i < 4; i++)
                if (snap.Has[i]) want.Add(i);
        }

        // _shown 为 null = 头一回加载，必须建一次图（否则"一家都没数据"时会留个空框）
        if (_shown == null || !Same(want, _shown)) Rebuild(want);

        _view.MaxIndex = Math.Max(1, _points.Count - 1);
        if (_view.B <= 0) { _view.A = 0; _view.B = _view.MaxIndex; }

        // 平滑序列：每秒预算一次（前缀和，O(N)，4 家十几万点也就几毫秒）
        for (int e = 0; e < 4; e++)
            _sm[e] = _smoothOn ? BuildSmooth(_points, e, SmoothWin) : null;

        foreach (var c in _charts)
        {
            c.Points = _points;
            c.Marks = snap.Marks;
            c.MaxValue = snap.Max[c.ExIndex];
            c.IntervalHours = snap.IntervalHours[c.ExIndex];
            c.Smoothed = _sm[c.ExIndex];
            c.InvalidateVisual();
        }

        ModeText.Text = _only.HasValue ? "单所" : $"{_charts.Count} 家对比";
    }

    private void Rebuild(List<int> want)
    {
        ChartHost.Children.Clear();
        ChartHost.RowDefinitions.Clear();
        _charts.Clear();
        _shown = new List<int>(want);

        for (int r = 0; r < want.Count; r++)
            ChartHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        for (int r = 0; r < want.Count; r++)
        {
            var c = new PremiumChartControl
            {
                ExIndex = want[r],
                ExName = ExKeys[want[r]],
                View = _view,
                Margin = new Thickness(0, r == 0 ? 0 : 4, 0, 0)
            };
            c.HoverMoved += (t, y) => OnHover(c, t, y);
            c.Zoomed += (f, a) => PremiumChartControl.ZoomAt(_view, f, a);
            Grid.SetRow(c, r);
            ChartHost.Children.Add(c);
            _charts.Add(c);
        }

        if (want.Count == 0)
        {
            ChartHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var tb = new TextBlock
            {
                Text = "还没有采到溢价值 —— 等这一拍数据回来再看",
                FontSize = 12,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x9A, 0xA3, 0xB2)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(tb, 0);
            ChartHost.Children.Add(tb);
        }

        _view.A = 0;
        _view.B = Math.Max(1, _points.Count - 1);
        _view.MaxIndex = Math.Max(1, _points.Count - 1);

        if (!_sized)
        {
            _sized = true;
            Height = want.Count switch { 0 => 360, 1 => 560, 2 => 620, 3 => 700, _ => 780 };
        }
    }

    // ==================== 平滑 ====================

    /// <summary>
    /// 15 秒滑动平均（前缀和 O(N)）。窗口里跳过没数据的点，全空则该位置给 NaN。
    /// 只影响"画出来的线"，不影响右上角的最高值（那仍然是原始数据的最高）。
    /// </summary>
    private static float[] BuildSmooth(List<PremiumSample> pts, int ex, int win)
    {
        int n = pts.Count;
        var res = new float[n];
        if (n == 0) return res;

        var ps = new double[n + 1];
        var pc = new int[n + 1];
        for (int i = 0; i < n; i++)
        {
            float v = pts[i].Value(ex);
            bool ok = !float.IsNaN(v);
            ps[i + 1] = ps[i] + (ok ? v : 0);
            pc[i + 1] = pc[i] + (ok ? 1 : 0);
        }

        int half = win / 2;
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - half), b = Math.Min(n, i + half + 1);
            int c = pc[b] - pc[a];
            res[i] = c > 0 ? (float)((ps[b] - ps[a]) / c) : float.NaN;
        }
        return res;
    }

    // ==================== 十字联动 ====================

    private void OnHover(PremiumChartControl src, double t, double pct)
    {
        foreach (var c in _charts)
        {
            c.HoverT = t;
            c.HoverPct = pct;
            c.HoverIsMine = ReferenceEquals(c, src);
            c.InvalidateVisual();
        }
        TimeText.Text = TimeAt(t);
    }

    private void ClearHover()
    {
        foreach (var c in _charts)
        {
            c.HoverT = -1;
            c.HoverPct = -1;
            c.HoverIsMine = false;
            c.InvalidateVisual();
        }
        TimeText.Text = "自进坑位起";
    }

    private string TimeAt(double t)
    {
        if (_points.Count < 2 || t < 0) return "自进坑位起";
        int i = (int)Math.Round(t);
        i = Math.Max(0, Math.Min(_points.Count - 1, i));
        return _points[i].At.ToString("HH:mm:ss");
    }

    private static bool Same(List<int> a, List<int> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}
