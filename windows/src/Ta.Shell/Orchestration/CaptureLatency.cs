using System.Diagnostics;

namespace Ta.Shell.Orchestration;

/// <summary>
/// 截图唤起延迟埋点（snapkit M0）。
///
/// 一次截图记三个时间点：
/// <code>
/// Begin       快捷键触发 → AppModel.StartCaptureAsync 入口
/// Frozen      整屏冻结完成
/// OverlayShown 覆盖层 ShowWindow 之后（用户可见）
/// </code>
/// 覆盖层出现时写一行 <c>[latency]</c> 日志，供基线对比与 M1 验收。
///
/// 用 <see cref="Stopwatch.GetTimestamp"/>（QPC）而不是 DateTime：精度到微秒，且不受系统时间调整影响。
/// 截图会话同一时刻只有一个（AppModel 有重入保护），所以用静态字段即可。
/// </summary>
public static class CaptureLatency
{
    private static long _begin;
    private static long _frozen;

    public static void Begin()
    {
        _begin = Stopwatch.GetTimestamp();
        _frozen = 0;
    }

    public static void MarkFrozen() => _frozen = Stopwatch.GetTimestamp();

    public static void MarkOverlayShown()
    {
        if (_begin == 0)
        {
            return;
        }

        var shown = Stopwatch.GetTimestamp();
        var freeze = _frozen == 0 ? double.NaN : Milliseconds(_begin, _frozen);
        var overlay = _frozen == 0 ? double.NaN : Milliseconds(_frozen, shown);
        var total = Milliseconds(_begin, shown);

        Program.Log($"[latency] freeze={freeze:F1}ms overlay={overlay:F1}ms total={total:F1}ms");
        _begin = 0;
    }

    private static double Milliseconds(long from, long to) =>
        (to - from) * 1000.0 / Stopwatch.Frequency;
}
