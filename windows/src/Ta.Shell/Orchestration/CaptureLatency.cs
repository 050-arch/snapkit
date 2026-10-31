using System.Diagnostics;
using System.Text;

namespace Ta.Shell.Orchestration;

/// <summary>
/// 截图唤起延迟埋点（snapkit M0/M1）。
///
/// <see cref="Begin"/> 在快捷键触发（AppModel.StartCaptureAsync 入口）时调用，
/// 之后链路上各处 <see cref="Mark"/> 记分段，覆盖层出现时 <see cref="MarkOverlayShown"/>
/// 写一行 <c>[latency]</c> 日志：
/// <code>
/// [latency] total=45.1ms | prepare=0.2 permission=0.1 context=3.0 freeze=30.0 overlay=11.8
/// </code>
/// 每段是距上一个点的毫秒数。
///
/// 用 <see cref="Stopwatch.GetTimestamp"/>（QPC）而不是 DateTime：精度到微秒，且不受系统时间调整影响。
/// 截图会话同一时刻只有一个（AppModel 有重入保护），所以用静态字段即可。
/// </summary>
public static class CaptureLatency
{
    private static readonly List<(string Name, long At)> Marks = new();
    private static long _begin;

    public static void Begin()
    {
        lock (Marks)
        {
            Marks.Clear();
            _begin = Stopwatch.GetTimestamp();
        }
    }

    public static void Mark(string name)
    {
        lock (Marks)
        {
            if (_begin != 0)
            {
                Marks.Add((name, Stopwatch.GetTimestamp()));
            }
        }
    }

    public static void MarkOverlayShown()
    {
        string line;
        lock (Marks)
        {
            if (_begin == 0)
            {
                return;
            }

            Marks.Add(("overlay", Stopwatch.GetTimestamp()));

            var text = new StringBuilder();
            var previous = _begin;
            foreach (var (name, at) in Marks)
            {
                text.Append($" {name}={Milliseconds(previous, at):F1}");
                previous = at;
            }

            line = $"[latency] total={Milliseconds(_begin, previous):F1}ms |{text}";
            _begin = 0;
        }

        Program.Log(line);
    }

    private static double Milliseconds(long from, long to) =>
        (to - from) * 1000.0 / Stopwatch.Frequency;
}
