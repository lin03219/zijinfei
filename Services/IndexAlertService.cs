using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 指数成分变化的检测与飞书提醒。
///
/// - 差异**只比交易所层面**（成分市场增删 + 权重），不比指数价/合约价/点差（秒级刷新，比了没意义）
/// - 后台检测只盯**坑位里的币**：10 币 × 4 家 = 40 请求/轮，30 分钟一轮，可忽略
/// - 飞书推送复用 <see cref="FeishuService"/>（已带签名校验 + 按内容去重）
/// </summary>
public class IndexAlertService
{
    private readonly IndexConstituentsService _fetcher = new();
    private readonly DatabaseService _db;
    private readonly Func<AppConfig> _configProvider;
    private readonly Func<string[]> _symbolsProvider;

    private Timer? _timer;
    private readonly SemaphoreSlim _gate = new(1, 1);   // 防止上一轮没跑完又起一轮

    /// <summary>日志回调（接到主窗口的日志里）。</summary>
    public event Action<string>? OnLog;

    public IndexAlertService(DatabaseService db, Func<AppConfig> configProvider, Func<string[]> symbolsProvider)
    {
        _db = db;
        _configProvider = configProvider;
        _symbolsProvider = symbolsProvider;
    }

    /// <summary>按当前配置启停后台检测（设置里改了开关后调用）。</summary>
    public void Apply()
    {
        // 顺手预热两家「全量合约表」（Bybit 470 KB / KuCoin 1.4 MB）——
        // 等打开成分窗口那一刻才拉，就要白等 0.5~8 秒（2026-10-01）
        IndexConstituentsService.Prewarm();

        _timer?.Dispose();
        _timer = null;
        var cfg = _configProvider().IndexAlert;
        if (!cfg.Enabled || !cfg.BackgroundCheck) return;

        var minutes = Math.Max(5, cfg.BackgroundIntervalMinutes);   // 下限 5 分钟，防止误设成 0 把接口打爆
        _timer = new Timer(_ => _ = RunOnceAsync(), null,
            TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(minutes));
        OnLog?.Invoke($"[成分提醒] 后台检测已启动，每 {minutes} 分钟一轮");
    }

    public void Stop() { _timer?.Dispose(); _timer = null; }

    /// <summary>跑一轮：拉坑位币的成分 → 与库里基线对比 → 有变化且开了开关就推飞书 → 存新基线。</summary>
    public async Task RunOnceAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;   // 上一轮还在跑，跳过
        try
        {
            var cfg = _configProvider().IndexAlert;
            if (!cfg.Enabled) return;

            var symbols = _symbolsProvider();
            if (symbols == null || symbols.Length == 0) return;

            foreach (var sym in symbols)
            {
                List<IndexSnapshot> list;
                try { list = await _fetcher.FetchAllAsync(sym).ConfigureAwait(false); }
                catch (Exception ex) { OnLog?.Invoke($"[成分提醒] {sym} 拉取失败：{ex.Message}"); continue; }

                var baseline = _db.LoadIndexSnapshot(sym);

                // 1) 先算差异（对比库里的基线）。没基线的那家跳过，不算"变化"
                var diffs = new List<IndexSnapshotDiff>();
                // DetectedAt = **发现这次变化**的时刻 —— 界面要显示的是它，不是基线时间
                var prevToKeep = new List<(string Exchange, List<IndexComponent> Comps, DateTime At, DateTime DetectedAt)>();
                var detectedAt = DateTime.Now;
                foreach (var snap in list)
                {
                    // ⚠ 没取到数据的那家直接跳过：否则会被算成"成分全被移除"，
                    //  进而推一条假的飞书告警（2026-10-01 修）。
                    if (!snap.HasData) continue;
                    if (!baseline.TryGetValue(snap.Exchange, out var old)) continue;
                    var diff = ComputeDiff(snap, old.Components, old.CapturedAt, cfg.WeightChangeThreshold);
                    if (!diff.HasChange) continue;
                    diffs.Add(diff);
                    prevToKeep.Add((snap.Exchange, old.Components, old.CapturedAt, detectedAt));
                }

                // 2) 有变化 → 按开关推飞书；同时把「变化前长什么样」单独留一份，
                //    否则第 3 步会覆盖基线，界面就再也回看不了这次变化了（2026-10-01）
                if (diffs.Count > 0)
                {
                    Push(sym, diffs, cfg);
                    foreach (var pv in prevToKeep)
                        _db.SavePrevSnapshot(sym, pv.Exchange, pv.Comps, pv.At, pv.DetectedAt);
                }

                // 3) 把这次的成分存成新基线
                _db.SaveIndexSnapshot(sym, list);
            }
        }
        finally { _gate.Release(); }
    }

    // ==================== 差异计算 ====================

    /// <summary>
    /// 算出「本次」相对「上次快照」的差异，并把变化标记写回 <paramref name="current"/> 的成分里
    /// （界面直接绑这些标记上色，不用再算一遍）。
    /// </summary>
    /// <param name="weightThresholdPct">权重变化达到多少个百分点才算变化（如 1.0）。</param>
    public static IndexSnapshotDiff ComputeDiff(IndexSnapshot current, List<IndexComponent> oldComponents,
                                                DateTime? oldAt, decimal weightThresholdPct)
    {
        var diff = new IndexSnapshotDiff { Exchange = current.Exchange, BaselineAt = oldAt };

        var oldMap = new Dictionary<string, IndexComponent>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in oldComponents) oldMap[Key(c)] = c;

        var newKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var nc in current.Components)
        {
            var k = Key(nc);
            newKeys.Add(k);

            if (!oldMap.TryGetValue(k, out var oc))
            {
                nc.ChangeKind = ComponentChangeKind.Added;
                diff.Added.Add(nc);
            }
            else if (Math.Abs(nc.Weight - oc.Weight) * 100m >= weightThresholdPct)
            {
                nc.ChangeKind = ComponentChangeKind.WeightChanged;
                nc.OldWeight = oc.Weight;
                diff.WeightChanges.Add(new ComponentWeightChange
                {
                    Exchange = nc.Exchange,
                    Pair = nc.Pair,
                    OldWeight = oc.Weight,
                    NewWeight = nc.Weight,
                });
            }
        }

        // 上次有、这次没有的 = 被移除。补到列表尾部，界面才能显示删除线
        foreach (var oc in oldComponents)
        {
            if (newKeys.Contains(Key(oc))) continue;
            oc.ChangeKind = ComponentChangeKind.Removed;
            oc.OldWeight = oc.Weight;
            current.Components.Add(oc);
            diff.Removed.Add(oc);
        }

        return diff;
    }

    private static string Key(IndexComponent c) => (c.Exchange ?? "") + "|" + (c.Pair ?? "");

    // ==================== 飞书推送 ====================

    private void Push(string symbol, List<IndexSnapshotDiff> diffs, IndexAlertConfig cfg)
    {
        // 按「每家 × 每类」的开关过滤：只留下开了的那部分变化
        var hit = new List<IndexSnapshotDiff>();
        foreach (var d in diffs)
        {
            var keepComponent = cfg.IsComponentEnabled(d.Exchange) && (d.Added.Count > 0 || d.Removed.Count > 0);
            var keepWeight = cfg.IsWeightEnabled(d.Exchange) && d.WeightChanges.Count > 0;
            if (keepComponent || keepWeight) hit.Add(d);
        }
        if (hit.Count == 0) return;

        var root = _configProvider();
        var webhook = string.IsNullOrWhiteSpace(cfg.FeishuWebhook) ? root.FeishuWebhook : cfg.FeishuWebhook;
        var secret = string.IsNullOrWhiteSpace(cfg.FeishuSecret) ? root.FeishuWebhookSecret : cfg.FeishuSecret;
        if (string.IsNullOrWhiteSpace(webhook))
        {
            OnLog?.Invoke("[成分提醒] 未配置飞书地址，已跳过推送");
            return;
        }

        var text = BuildText(symbol, hit);
        // 不去重（老板 2026-09-28 定）；底层 FeishuService 仍有 5 秒硬保护，只防连发
        FeishuService.Push(webhook, secret, text, cfg.DedupSeconds);
        OnLog?.Invoke($"[成分提醒] {symbol} 已推送（{hit.Sum(d => d.ChangeCount)} 处变化）");
    }

    /// <summary>组装推送文案：只列变化项，没变的不出现。</summary>
    public static string BuildText(string symbol, List<IndexSnapshotDiff> diffs)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【指数成分变化】{symbol}");
        foreach (var d in diffs)
        {
            sb.AppendLine($"— {d.Exchange}　{d.Summary}");
            foreach (var c in d.Removed) sb.AppendLine($"    移除 {c.Exchange}（原权重 {c.Weight * 100:0.##}%）");
            foreach (var c in d.Added) sb.AppendLine($"    新增 {c.Exchange}（权重 {c.Weight * 100:0.##}%）");
            foreach (var w in d.WeightChanges) sb.AppendLine($"    权重 {w.Text}");
        }
        sb.Append($"检测时间 {DateTime.Now:MM-dd HH:mm}");
        return sb.ToString();
    }
}
