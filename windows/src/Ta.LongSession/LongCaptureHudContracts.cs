using Ta.Core.Capture;
using Ta.Core.Imaging;

namespace Ta.LongSession;

/// <summary>控制条上的按钮。</summary>
public enum HudButton
{
    AutoScroll,
    Cancel,
    Finish,
}

/// <summary>长截图正处在什么情况 —— 控制条据此告诉用户下一步做什么。</summary>
public enum LongCaptureHint
{
    /// <summary>刚开始，还没往下滚。</summary>
    ScrollDown,

    /// <summary>正在接着截。</summary>
    Growing,

    /// <summary>这一屏和上一段没接上（滚得太快，或往回滚过头）。</summary>
    LostTrack,

    AutoScrolling,

    /// <summary>自动滚动中，鼠标离开了选区（滚轮只对鼠标下面的窗口有效）。</summary>
    AutoWaitingForCursor,

    /// <summary>自动滚到底了。</summary>
    ReachedBottom,
}

/// <summary>控制条状态。</summary>
public sealed record LongCaptureHudState
{
    public LongCaptureHint Hint { get; init; }
    public bool IsAutoScrolling { get; init; }
    public int PixelHeight { get; init; }
    public bool FinishEnabled { get; init; }

    /// <summary>已截长图的缩小预览；null 表示和上次一样，不用重画。</summary>
    public RgbaBitmap? Preview { get; init; }
}

/// <summary>控制条、选区边框和预览。控制器只依赖它，便于测试替身。</summary>
public interface ILongCaptureHud
{
    void Start(CaptureSelection selection);
    void Update(LongCaptureHudState state);
    void Close();
    event Action<HudButton>? ButtonPressed;
}
