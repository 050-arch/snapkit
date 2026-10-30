using System.Diagnostics;
using Ta.Core.Capture;
using Ta.Platform.Overlay;

namespace Ta.Shell.Orchestration;

/// <summary>
/// 启动后预热截图链路（snapkit M1）。
///
/// M0/M1 实测：热启动唤起约 45 ms，但进程启动后的**第一次**截图要 170 ms ——
/// 差值几乎全是 JIT 与 GDI/窗口类的首次初始化。启动后在后台把整屏冻结和覆盖层背景
/// 各走一遍，用户第一次按快捷键时就已是热路径。
///
/// 只做无副作用的事：抓一帧后立即丢弃，不显示任何窗口、不碰剪贴板。
/// </summary>
public static class CaptureWarmup
{
    public static void Run(IScreenCapture capture)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            // 截图入口的权限门槛会调 WinRT 的 IsSupported，首次 40–100 ms；先替用户付掉。
            _ = capture.HasPermission;

            var display = capture.Displays.FirstOrDefault(d => d.IsPrimary) ?? capture.Displays.FirstOrDefault();
            if (display is null)
            {
                return;
            }

            using var frame = capture.CaptureDisplay(display.Id, display.PixelScale);
            SelectionOverlay.Prewarm(frame);
            Program.Log($"[warmup] 截图链路预热完成 {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms");
        }
        catch (Exception error)
        {
            // 预热失败只影响首次速度，不影响功能。
            Program.Log($"[warmup] 预热失败：{error.GetType().Name}: {error.Message}");
        }
    }
}
