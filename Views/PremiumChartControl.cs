using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.Views;

/// <summary>
/// 多图共享的视窗（索引范围）。一个变化，所有图一起重画 —— 这就是"4 家联动缩放/联动竖线"的底子。
/// </summary>
public sealed class PremiumViewport
{
    public double A;
    public double B;
    public int MaxIndex = 1;

    public event Action? Changed;
    public void Notify() => Changed?.Invoke();

    public void Reset()
    {
        A = 0;
        B = Math.Max(1, MaxIndex);
        Notify();
    }
}

/// <summary>
/// 溢价走势图（自绘，无第三方图表库）。
/// 十字中心 = 鼠标位置；鼠标所在那张图的读数取"鼠标高度反算出来的值"，其他图取各自曲线在该时刻的值。
/// 各家按自己的数据范围铺满整块（**不共享 Y 轴**，否则 4 家量级不同会挤成一条窄带、糊在一起），
/// 十字横线按"屏幕高度百分比"在 4 家之间同步 —— 同一百分比 = 屏幕上同一相对高度，横线对齐着比高低。
/// 滚轮缩放 / 按住左键拖动平移，4 家共享同一个 <see cref="PremiumViewport"/>。
/// </summary>
public sealed class PremiumChartControl : FrameworkElement
{
    private const double PADL = 46, PADR = 14, PADT = 22, PADB = 17;
    private const int MinSpan = 60;

    private static readonly Brush BgLine = Frozen(Color.FromRgb(0xEA, 0xEC, 0xEF));
    private static readonly Brush BgVLine = Frozen(Color.FromRgb(0xF2, 0xF4, 0xF6));
    private static readonly Brush AxisFg = Frozen(Color.FromRgb(0xB4, 0xB8, 0xBE));
    private static readonly Brush LineFg = Frozen(Color.FromRgb(0x2F, 0x6F, 0xB5));
    private static readonly Brush SpikeFg = Frozen(Color.FromRgb(0xEF, 0x9F, 0x27));
    private static readonly Brush PosFg = Frozen(Color.FromRgb(0x00, 0xA0, 0x00));
    private static readonly Brush NegFg = Frozen(Color.FromRgb(0xD0, 0x00, 0x00));
    private static readonly Brush TitleFg = Frozen(Color.FromRgb(0x8A, 0x90, 0x99));
    private static readonly Brush PeakFg = Frozen(Color.FromRgb(0xB0, 0x60, 0x00));
    private static readonly Brush CrossFg = Frozen(Color.FromRgb(0x8A, 0x90, 0x99));
    private static readonly Brush CrossSoft = Frozen(Color.FromRgb(0xB9, 0xBE, 0xC6));
    private static readonly Brush DotFg = Frozen(Color.FromRgb(0x6A, 0x70, 0x79));
    private static readonly Brush WhiteFg = Frozen(Colors.White);
    private static readonly Brush EmptyFg = Frozen(Color.FromRgb(0x9A, 0xA3, 0xB2));
    private static readonly Brush PremiumPos = Frozen(Color.FromRgb(0xC0, 0x39, 0x2B));
    private static readonly Brush PremiumNeg = Frozen(Color.FromRgb(0x1A, 0x7F, 0x4B));

    private static readonly Pen PenLine = FrozenPen(LineFg, 1);
    private static readonly Pen PenGrid = FrozenPen(BgLine, 1);
    private static readonly Pen PenVGrid = FrozenPen(BgVLine, 1);
    private static readonly Pen PenDash = Dashed(FrozenPen(CrossFg, 1));
    private static readonly Pen PenDashSoft = Dashed(FrozenPen(CrossSoft, 1));
    private static readonly Pen PenDotRing = FrozenPen(WhiteFg, 1.5);

    private PremiumViewport? _view;
    private double _dragX, _dragA, _dragB;
    private bool _dragging;

    /// <summary>十字的横坐标（索引，允许小数；-1 = 不显示）。</summary>
    public double HoverT { get; set; } = -1;
    /// <summary>鼠标是否停在本图上（决定读数取鼠标高度还是取曲线值）。</summary>
    public bool HoverIsMine { get; set; }

    public List<PremiumSample> Points { get; set; } = new();
    public List<PremiumMark> Marks { get; set; } = new();
    public int ExIndex { get; set; }
    public string ExName { get; set; } = "";
    public float MaxValue { get; set; }
    public int IntervalHours { get; set; } = 8;

    /// <summary>
    /// 平滑后的序列（与 <see cref="Points"/> 等长；null = 不平滑）。
    /// 由窗口在每秒刷新时按 15 秒滑动平均**预先算好**，避免拖鼠标时每帧重算十几万个点。
    /// </summary>
    public float[]? Smoothed { get; set; }

    /// <summary>
    /// 鼠标停在本图时，十字中心的 y 落在绘图区的**相对高度百分比**（0 = 顶，1 = 底；-1 = 无）。
    /// 窗口把它下发给另外 3 家，让横线按同一百分比画 —— 这样各家量级不同也能对齐着比高低。
    /// </summary>
    public double HoverPct { get; set; } = -1;

    /// <summary>本图某个索引上"实际要画"的值：平滑开着就用平滑值，否则用原始值。</summary>
    private float Val(int i)
        => Smoothed != null && i >= 0 && i < Smoothed.Length ? Smoothed[i] : Points[i].Value(ExIndex);

    /// <summary>鼠标移动（参数：索引位置、绘图区内的相对高度 0~1）。</summary>
    public event Action<double, double>? HoverMoved;
    public event Action? HoverLeft;
    /// <summary>滚轮缩放（参数：放大倍数、以哪个索引为锚点）。</summary>
    public event Action<double, double>? Zoomed;

    public PremiumChartControl()
    {
        SnapsToDevicePixels = true;
        Focusable = false;
    }

    public PremiumViewport? View
    {
        get => _view;
        set
        {
            if (_view != null) _view.Changed -= OnViewChanged;
            _view = value;
            if (_view != null) _view.Changed += OnViewChanged;
            InvalidateVisual();
        }
    }

    private void OnViewChanged() => InvalidateVisual();

    // ==================== 交互 ====================

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var v = _view;

        if (_dragging && v != null)
        {
            double plotW = Math.Max(1, ActualWidth - PADL - PADR);
            double span = _dragB - _dragA;
            double shift = (p.X - _dragX) / plotW * span;
            double a = _dragA - shift, b = _dragB - shift;
            ClampWindow(ref a, ref b, span, v.MaxIndex);
            v.A = a; v.B = b;
            v.Notify();
            return;
        }

        if (v == null || ActualWidth <= 0) return;
        double t = TFromX(p.X, v);
        HoverMoved?.Invoke(t, PctFromY(p.Y));
    }

    /// <summary>把鼠标像素 y 换成绘图区内的相对高度百分比（0 = 顶，1 = 底），夹紧到 0~1。</summary>
    private double PctFromY(double y)
    {
        double plotH = Math.Max(1, ActualHeight - PADT - PADB);
        double rel = (y - PADT) / plotH;
        return Math.Max(0, Math.Min(1, rel));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!_dragging) HoverLeft?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var v = _view;
        if (v == null) return;
        if (e.ClickCount == 2)          // 双击 = 复位（缩放拉回全部）
        {
            v.Reset();
            e.Handled = true;
            return;
        }
        _dragging = true;
        _dragX = e.GetPosition(this).X;
        _dragA = v.A; _dragB = v.B;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        HoverLeft?.Invoke();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var v = _view;
        if (v == null) return;
        double anchor = TFromX(e.GetPosition(this).X, v);
        Zoomed?.Invoke(e.Delta > 0 ? 1.25 : 1.0 / 1.25, anchor);
        e.Handled = true;
    }

    private double TFromX(double x, PremiumViewport v)
    {
        double plotW = Math.Max(1, ActualWidth - PADL - PADR);
        double rel = (x - PADL) / plotW;
        rel = Math.Max(0, Math.Min(1, rel));
        return v.A + rel * (v.B - v.A);
    }

    public static void ClampWindow(ref double a, ref double b, double span, int maxIndex)
    {
        if (a < 0) { a = 0; b = span; }
        if (b > maxIndex) { b = maxIndex; a = b - span; }
        if (a < 0) a = 0;
    }

    public static void ZoomAt(PremiumViewport v, double factor, double anchor)
    {
        double span = Math.Max(1, v.B - v.A);
        // ⚠ 最小视窗不能是固定的 60：数据点比 60 还少时（MaxIndex < MinSpan），
        //    ns 会被抬到 60 → b = a+60 超过 MaxIndex 被夹回全量 → 缩放彻底卡死。
        //    所以取 min(MinSpan, MaxIndex) 封顶，保证至少留 1 个点的缩放余地。
        double floor = Math.Min(MinSpan, Math.Max(1, v.MaxIndex));
        double ns = Math.Max(floor, Math.Min(v.MaxIndex, Math.Round(span / factor)));
        double ratio = span > 0 ? (anchor - v.A) / span : 0.5;
        double a = Math.Round(anchor - ratio * ns);
        double b = a + ns;
        ClampWindow(ref a, ref b, ns, v.MaxIndex);
        v.A = a; v.B = b;
        v.Notify();
    }

    // ==================== 绘制 ====================

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        if (W <= 4 || H <= 4) return;

        // ⚠ 必须先在整块画布上铺一层**透明矩形**：自绘 FrameworkElement 没有 Background，
        //    WPF 的命中测试(hit-test)在空白像素上不命中 → 真鼠标滚轮/拖拽事件根本派发不进来
        //    （2026-10-11 实测抓到：手工 RaiseEvent 能过、真滚轮 zoomEvents=0）。
        //    铺一层透明矩形后整块矩形都参与 hit-test，滚轮缩放才真正生效。
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));

        double plotW = W - PADL - PADR, plotH = H - PADT - PADB;
        if (plotW <= 4 || plotH <= 4) return;

        var v = _view;
        textTitle(dc);

        if (v == null || Points.Count < 2)
        {
            var t = T("数据积累中 —— 这个币刚进坑位，采样才刚开始", 11, EmptyFg, false);
            dc.DrawText(t, new Point(PADL, PADT + plotH / 2 - 8));
            return;
        }

        double va = Math.Max(0, v.A), vb = Math.Min(v.MaxIndex, v.B);
        if (vb - va < 1) vb = va + 1;
        double span = vb - va;

        int i0 = (int)Math.Floor(va), i1 = (int)Math.Ceiling(vb);
        i0 = Math.Max(0, i0); i1 = Math.Min(Points.Count - 1, i1);

        // —— Y 轴范围：4 家对比时用窗口下发的**共享范围**（同一屏幕高度 = 同一数值），
        //    单家时用本家自己的范围 ——
        if (!VisibleRange(out double lo, out double hi))
        {
            var t = T("这一家本时段没有溢价数据", 11, EmptyFg, false);
            dc.DrawText(t, new Point(PADL, PADT + plotH / 2 - 8));
            drawCrossIfNeeded(dc, plotW, plotH);
            return;
        }

        double YOf(double val) => PADT + (hi - val) / (hi - lo) * plotH;
        double XOf(double t) => PADL + (t - v.A) / Math.Max(1e-6, v.B - v.A) * plotW;

        // —— 横向网格 + Y 标签 ——
        for (int k = 0; k <= 4; k++)
        {
            double y = PADT + plotH * k / 4;
            dc.DrawLine(PenGrid, new Point(PADL, y), new Point(PADL + plotW, y));
            var txt = T((hi - (hi - lo) * k / 4).ToString("0.00", CultureInfo.InvariantCulture), 10, AxisFg, false);
            dc.DrawText(txt, new Point(PADL - 6 - txt.Width, y - txt.Height / 2));
        }
        if (lo < 0 && hi > 0)
            dc.DrawLine(PenGrid, new Point(PADL, YOf(0)), new Point(PADL + plotW, YOf(0)));

        // —— 纵向刻度 + 时间标签 ——
        var t0 = Points[0].At; var tEnd = Points[^1].At;
        double totalSec = Math.Max(1, (tEnd - t0).TotalSeconds);
        double stepSec = TickStep(span / Math.Max(1, Points.Count - 1) * totalSec);
        var tStart = t0.AddSeconds(Math.Ceiling((va / Math.Max(1, Points.Count - 1)) * totalSec / stepSec) * stepSec);
        for (var tt = tStart; tt <= tEnd; tt = tt.AddSeconds(stepSec))
        {
            double idx = (tt - t0).TotalSeconds / totalSec * (Points.Count - 1);
            if (idx < v.A || idx > v.B) continue;
            double x = XOf(idx);
            if (x < PADL + 16 || x > PADL + plotW - 6) continue;
            dc.DrawLine(PenVGrid, new Point(x, PADT), new Point(x, PADT + plotH));
            // 刻度间隔 ≥1 分钟就只显示到分钟（5 分钟一格还带秒看着很脏），
            // 只有 30 秒档才需要秒来区分
            var txt = T(tt.ToString(stepSec >= 60 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture), 10, AxisFg, false);
            dc.DrawText(txt, new Point(x - txt.Width / 2, H - PADB + 3));
        }

        // —— 折线 ——
        // 点密的时候按像素列抽稀：每列取 **min 和 max 两个点**（保住尖刺），
        // 但**接进同一条线**。⚠ 早先是每列画一条独立竖线，列间不连 ——
        // 画出来是一把"梳子"，老板一眼就说是"密密麻麻零零碎碎"（2026-10-11 修）。
        int count = i1 - i0 + 1;
        if (count <= plotW * 2)
        {
            var geo = new StreamGeometry();
            using (var gc = geo.Open())
            {
                bool started = false;
                for (int i = i0; i <= i1; i++)
                {
                    float val = Val(i);
                    if (float.IsNaN(val)) { started = false; continue; }
                    var pt = new Point(XOf(i), YOf(val));
                    if (!started) { gc.BeginFigure(pt, false, false); started = true; }
                    else gc.LineTo(pt, true, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, PenLine, geo);
        }
        else
        {
            var geo = new StreamGeometry();
            using (var gc = geo.Open())
            {
                int cols = (int)Math.Max(1, plotW);
                bool started = false;

                for (int c = 0; c < cols; c++)
                {
                    int s0 = i0 + (int)((long)c * count / cols);
                    int s1 = i0 + (int)((long)(c + 1) * count / cols);
                    if (s1 <= s0) s1 = s0 + 1;

                    float cmn = float.NaN, cmx = float.NaN;
                    int iMn = -1, iMx = -1;
                    for (int i = s0; i < s1 && i <= i1; i++)
                    {
                        float val = Val(i);
                        if (float.IsNaN(val)) continue;
                        if (float.IsNaN(cmn) || val < cmn) { cmn = val; iMn = i; }
                        if (float.IsNaN(cmx) || val > cmx) { cmx = val; iMx = i; }
                    }

                    if (float.IsNaN(cmn)) { started = false; continue; }   // 这一列没数据 → 断开

                    double xc = PADL + (c + 0.5) * plotW / cols;
                    // 按两者在列内的**时间先后**输出，这样锯齿仍然顺着趋势走
                    var pa = iMn <= iMx ? new Point(xc, YOf(cmn)) : new Point(xc, YOf(cmx));
                    var pb = iMn <= iMx ? new Point(xc, YOf(cmx)) : new Point(xc, YOf(cmn));

                    if (!started) { gc.BeginFigure(pa, false, false); started = true; }
                    else gc.LineTo(pa, true, false);
                    gc.LineTo(pb, true, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, PenLine, geo);
        }

        // —— 结算点（橙色圆点 + 不带 % 的费率，正绿负红）——
        foreach (var mk in Marks)
        {
            if (mk.Ex != ExIndex) continue;
            int idx = IndexOfTicks(mk.Ticks);
            if (idx < i0 || idx > i1) continue;
            float val = Val(idx);
            if (float.IsNaN(val)) continue;
            double x = XOf(idx), y = YOf(val);
            dc.DrawEllipse(SpikeFg, null, new Point(x, y), 3, 3);
            string s = (mk.Rate >= 0 ? "+" : "") + mk.Rate.ToString("0.00", CultureInfo.InvariantCulture);
            var txt = T(s, 10, mk.Rate >= 0 ? PosFg : NegFg, true);
            dc.DrawText(txt, new Point(x - txt.Width / 2, y - 7 - txt.Height));
        }

        // —— 十字 ——
        drawCrossIfNeeded(dc, plotW, plotH);
    }

    /// <summary>
    /// 十字：竖线在所有图上是同一时刻；横线也画在所有图上，**按鼠标同一相对高度百分比**（HoverPct）画，
    /// 于是各家量级不同也能"放在一条线上"比高低。鼠标所在那张图额外点一个实心点（那是十字中心）。
    /// </summary>
    private void drawCrossIfNeeded(DrawingContext dc, double plotW, double plotH)
    {
        var v = _view;
        if (v == null || HoverT < 0 || HoverT < v.A || HoverT > v.B) return;

        double x = PADL + (HoverT - v.A) / Math.Max(1e-6, v.B - v.A) * plotW;

        var pen = HoverIsMine ? PenDash : PenDashSoft;
        dc.DrawLine(pen, new Point(x, PADT), new Point(x, PADT + plotH));

        if (HoverPct >= 0)
        {
            double y = PADT + HoverPct * plotH;
            dc.DrawLine(pen, new Point(PADL, y), new Point(PADL + plotW, y));
            if (HoverIsMine)
                dc.DrawEllipse(DotFg, PenDotRing, new Point(x, y), 3.5, 3.5);
        }
    }

    private void textTitle(DrawingContext dc)
    {
        // 左上：哪一家 + 当前读数
        string nm = ExName;
        if (Points.Count >= 2 && HoverT >= 0)
        {
            double? val = ReadValue();
            if (val.HasValue)
            {
                nm += "   " + (val.Value >= 0 ? "+" : "") + val.Value.ToString("0.00", CultureInfo.InvariantCulture) + "%";
                var brush = val.Value >= 0 ? PremiumPos : PremiumNeg;
                var t = T(nm, 11, brush, true);
                dc.DrawText(t, new Point(9, 5));
                DrawPeak(dc);
                return;
            }
        }
        dc.DrawText(T(nm, 11, TitleFg, false), new Point(9, 5));
        DrawPeak(dc);
    }

    private void DrawPeak(DrawingContext dc)
    {
        if (MaxValue <= -1e8f) return;
        var txt = T("最高 +" + MaxValue.ToString("0.00", CultureInfo.InvariantCulture) + "%", 11, PeakFg, true);
        dc.DrawText(txt, new Point(ActualWidth - 10 - txt.Width, 5));
    }

    /// <summary>
    /// 当前读数：只要鼠标在图上（不论是不是本家），都取"鼠标高度反算的值" ——
    /// 用**本家自己的 Y 轴范围**反算，于是同一屏幕高度在 4 家给出各自的值，
    /// 4 家读数一起跟手，且能横向比高低（方案 B）。
    /// </summary>
    private double? ReadValue()
    {
        if (HoverT < 0 || Points.Count < 2) return null;
        if (HoverPct >= 0)
        {
            if (!VisibleRange(out double lo, out double hi)) return null;
            return hi - HoverPct * (hi - lo);
        }
        return Interpolate(HoverT);
    }

    /// <summary>本图的 Y 轴范围：按**自己**视窗内的数据算 —— 各家铺满整块，互不挤压。</summary>
    private bool VisibleRange(out double lo, out double hi)
    {
        lo = 0; hi = 0;
        var v = _view;
        if (v == null) return false;

        int i0 = Math.Max(0, (int)Math.Floor(v.A)), i1 = Math.Min(Points.Count - 1, (int)Math.Ceiling(v.B));
        float mn = float.NaN, mx = float.NaN;
        for (int i = i0; i <= i1; i++)
        {
            float val = Val(i);
            if (float.IsNaN(val)) continue;
            if (float.IsNaN(mn) || val < mn) mn = val;
            if (float.IsNaN(mx) || val > mx) mx = val;
        }
        if (float.IsNaN(mn)) return false;
        double sp = mx - mn; if (sp < 0.4) sp = 0.4;
        lo = mn - sp * 0.18; hi = mx + sp * 0.18;
        return true;
    }

    private double? Interpolate(double t)
    {
        if (t <= 0) { float v0 = Val(0); return float.IsNaN(v0) ? null : v0; }
        if (t >= Points.Count - 1) { float v1 = Val(Points.Count - 1); return float.IsNaN(v1) ? null : v1; }
        int i = (int)Math.Floor(t);
        double f = t - i;
        float a = Val(i), b = Val(i + 1);
        if (float.IsNaN(a) && float.IsNaN(b)) return null;
        if (float.IsNaN(a)) return b;
        if (float.IsNaN(b)) return a;
        return a * (1 - f) + b * f;
    }

    private int IndexOfTicks(long ticks)
    {
        int lo = 0, hi = Points.Count - 1, best = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Points[mid].Ticks < ticks) lo = mid + 1;
            else { best = mid; hi = mid - 1; }
        }
        return best < 0 ? Points.Count - 1 : best;
    }

    private static double TickStep(double spanSec)
    {
        if (spanSec > 6 * 3600) return 2 * 3600;
        if (spanSec > 2 * 3600) return 3600;
        if (spanSec > 3600) return 1800;
        if (spanSec > 1200) return 300;
        if (spanSec > 300) return 60;
        return 30;
    }

    private FormattedText T(string text, double size, Brush brush, bool bold)
    {
        double dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"), FontStyles.Normal,
                         bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Brush b, double th)
    {
        var p = new Pen(b, th);
        p.Freeze();
        return p;
    }

    private static Pen Dashed(Pen src)
    {
        var p = src.Clone();
        p.DashStyle = new DashStyle(new double[] { 3, 3 }, 0);
        p.Freeze();
        return p;
    }
}
