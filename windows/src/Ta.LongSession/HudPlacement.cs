using Ta.Core.Capture;
using Ta.LongSession.Win32;

namespace Ta.LongSession;

/// <summary>选区旁边的浮动小窗该放哪里（纯函数，可单测）。录屏控制条也用它。</summary>
public static class HudPlacement
{
    public const int Margin = 10;

    /// <summary>
    /// 选区下方居中；下方放不下放上方；上下都放不下（接近全屏）时放进选区底部内侧。
    /// 水平方向夹在工作区内。这些小窗都排除捕获，放在选区内侧也不会被截进去。
    /// </summary>
    public static (int X, int Y) PlaceBar(RectD selection, RectD workArea, int width, int height)
    {
        var x = selection.X + ((selection.Width - width) / 2);
        x = Math.Clamp(x, workArea.X + 4, Math.Max(workArea.X + 4, workArea.MaxX - width - 4));

        var below = selection.MaxY + Margin;
        var above = selection.Y - Margin - height;
        double y;
        if (below + height <= workArea.MaxY)
        {
            y = below;
        }
        else if (above >= workArea.Y)
        {
            y = above;
        }
        else
        {
            y = Math.Min(selection.MaxY, workArea.MaxY) - Margin - height;
        }

        return ((int)Math.Round(x), (int)Math.Round(y));
    }

    /// <summary>预览：选区右边；放不下放左边；两边都放不下就放进选区右侧内沿。与选区顶部对齐。</summary>
    public static (int X, int Y) PlacePreview(RectD selection, RectD workArea, int width, int height)
    {
        var right = selection.MaxX + Margin;
        var left = selection.X - Margin - width;
        double x;
        if (right + width <= workArea.MaxX)
        {
            x = right;
        }
        else if (left >= workArea.X)
        {
            x = left;
        }
        else
        {
            x = Math.Min(selection.MaxX, workArea.MaxX) - Margin - width;
        }

        var y = Math.Clamp(selection.Y, workArea.Y + 4, Math.Max(workArea.Y + 4, workArea.MaxY - height - 4));
        return ((int)Math.Round(x), (int)Math.Round(y));
    }

    /// <summary>选区所在显示器的工作区（不含任务栏）。</summary>
    public static RectD WorkAreaFor(RectD selection)
    {
        var monitor = Native.MonitorFromRect(
            new Native.RECT(
                (int)Math.Round(selection.MinX), (int)Math.Round(selection.MinY),
                (int)Math.Round(selection.MaxX), (int)Math.Round(selection.MaxY)),
            Native.MONITOR_DEFAULTTONEAREST);
        var info = Native.MONITORINFO.Create();
        return monitor != IntPtr.Zero && Native.GetMonitorInfo(monitor, ref info)
            ? new RectD(info.rcWork.left, info.rcWork.top, info.rcWork.Width, info.rcWork.Height)
            : new RectD(0, 0, 1920, 1040);
    }
}
