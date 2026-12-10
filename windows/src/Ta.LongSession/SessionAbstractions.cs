using System.Runtime.InteropServices;
using Ta.Core.Capture;
using Ta.LongSession.Win32;

namespace Ta.LongSession;

/// <summary>时钟抽象（双精度秒）。测试用手动时钟推进，不产生真实等待。</summary>
public interface IClock
{
    double Now();
}

/// <summary>Stopwatch 时钟。</summary>
public sealed class StopwatchClock : IClock
{
    private readonly System.Diagnostics.Stopwatch _stopwatch = System.Diagnostics.Stopwatch.StartNew();

    public double Now() => _stopwatch.Elapsed.TotalSeconds;
}

/// <summary>自动滚动用的鼠标滚轮。</summary>
public interface IWheelDriver
{
    /// <summary>鼠标是否在选区里，且下面不是 snapkit 自己的窗口 —— 滚轮只会滚鼠标下面的东西。</summary>
    bool IsCursorOver(RectD region);

    /// <summary>把鼠标移到选区中间。</summary>
    void MoveCursorTo(RectD region);

    /// <summary>滚动若干格，正数向下。</summary>
    void Scroll(int notches);
}

/// <summary>
/// 真实滚轮（SendInput）。
///
/// 上游的实现有三处错，自动滚动因此完全不能用：滚轮方向反了（正数是向上）；发完滚轮立刻把
/// 鼠标移回原处，系统处理到这次滚轮时鼠标已经不在页面上；在浏览器里把一步拆成十几块，
/// 每块翻一整页。这里改成：鼠标留在页面上，一格一格往下滚。
/// </summary>
public sealed class MouseWheelDriver : IWheelDriver
{
    public bool IsCursorOver(RectD region)
    {
        if (!Native.GetCursorPos(out var point)
            || point.x < region.MinX || point.x >= region.MaxX
            || point.y < region.MinY || point.y >= region.MaxY)
        {
            return false;
        }

        Native.GetWindowThreadProcessId(Native.WindowFromPoint(point), out var processId);
        return processId != Environment.ProcessId;
    }

    public void MoveCursorTo(RectD region) => Native.SetCursorPos(
        (int)Math.Round(region.X + (region.Width / 2)),
        (int)Math.Round(region.Y + (region.Height / 2)));

    public void Scroll(int notches)
    {
        var inputs = new[]
        {
            new Native.INPUT
            {
                type = Native.INPUT_MOUSE,
                mi = new Native.MOUSEINPUT
                {
                    mouseData = unchecked((uint)(-notches * Native.WHEEL_DELTA)),
                    dwFlags = Native.MOUSEEVENTF_WHEEL,
                },
            },
        };
        Native.SendInput(1, inputs, Marshal.SizeOf<Native.INPUT>());
    }
}
