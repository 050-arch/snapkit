namespace Ta.Platform.Overlay;

/// <summary>整数像素矩形（左上闭、右下开），覆盖层客户区坐标。</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public static PixelRect FromPoints(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));

    public PixelRect Offset(int dx, int dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);

    public PixelRect Intersect(PixelRect other)
    {
        var left = Math.Max(Left, other.Left);
        var top = Math.Max(Top, other.Top);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new(left, top, right, bottom) : default;
    }
}

/// <summary>选区上的命中部位。</summary>
public enum SelectionHit
{
    None,
    Move,
    Left,
    Top,
    Right,
    Bottom,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

public enum SelectionPhase
{
    /// <summary>还没有选区：悬停吸附窗口，按下开始框选。</summary>
    Idle,

    /// <summary>按住左键框选中（尚未松开）。</summary>
    Drawing,

    /// <summary>选区已确定：可拖动、拉手柄调整，工具栏可见。</summary>
    Selected,

    /// <summary>正在拖动或拉手柄调整已有选区。</summary>
    Adjusting,
}

/// <summary>
/// 覆盖层的选区交互（snapkit M2），对标微信截图。纯逻辑，不碰 Win32，可完整单测。
///
/// <code>
/// Idle ──按下──▶ Drawing ──松开(拖动≥阈值)──▶ Selected ◀──松开── Adjusting
///  ▲  ╲                └─松开(几乎没动)─┬─ 悬停在窗口上 → Selected（选中整窗）    ▲
///  │   ╲                                └─ 否则 → Idle                         │
///  │    └ 悬停：高亮鼠标下的窗口（吸附）              Selected ──在手柄/选区内按下──┘
///  └──────── 右键（有选区时清除选区；无选区时由调用方退出截图）
/// </code>
///
/// 坐标全部是覆盖层客户区坐标，选区始终被限制在 <see cref="Bounds"/> 内。
/// </summary>
public sealed class SelectionModel
{
    /// <summary>拖动距离（曼哈顿）小于此值视为单击。对应上游 Native.DragThreshold。</summary>
    public const int DragThreshold = 3;

    /// <summary>最小选区边长。对应上游 Native.MinSelectionSize。</summary>
    public const int MinSize = 4;

    /// <summary>手柄命中半径（像素）。</summary>
    public const int HandleRadius = 6;

    private IReadOnlyList<PixelRect> _snapTargets = Array.Empty<PixelRect>();
    private bool _snapTargetsReady;
    private int _anchorX;
    private int _anchorY;
    private SelectionHit _adjusting;
    private PixelRect _adjustStart;

    public SelectionModel(PixelRect bounds) => Bounds = bounds;

    public PixelRect Bounds { get; }

    public SelectionPhase Phase { get; private set; }

    /// <summary>当前选区（Drawing/Selected/Adjusting）；Idle 时为 null。</summary>
    public PixelRect? Selection { get; private set; }

    /// <summary>Idle 时鼠标下的吸附窗口。</summary>
    public PixelRect? HoverTarget { get; private set; }

    /// <summary>
    /// 选区锁定（snapkit M3a）：开始标注后选区不能再移动、拉伸或微调（对标微信），
    /// 标注坐标因此始终相对同一个选区；右键也不再清除选区，避免误触丢掉标注。
    /// </summary>
    public bool IsLocked { get; set; }

    /// <summary>正在调整的部位（仅 Adjusting）。</summary>
    public SelectionHit AdjustingHit => Phase == SelectionPhase.Adjusting ? _adjusting : SelectionHit.None;

    /// <summary>
    /// 应以原亮度显示的区域：有非空选区显示选区，否则显示悬停窗口
    /// （按下还没拖动时选区是空的，仍保持窗口高亮）。
    /// </summary>
    public PixelRect? Highlight => Selection is { IsEmpty: false } ? Selection : HoverTarget;

    /// <summary>
    /// 吸附目标，按 Z 序从上到下排列（与 EnumWindows 返回序一致），第一个包含鼠标的胜出。
    /// 可以在交互进行中替换（枚举在后台完成后才送达）。
    /// </summary>
    public void SetSnapTargets(IReadOnlyList<PixelRect> targetsTopToBottom, int cursorX, int cursorY)
    {
        _snapTargets = targetsTopToBottom
            .Select(t => t.Intersect(Bounds))
            .Where(t => !t.IsEmpty)
            .ToList();
        _snapTargetsReady = true;

        if (Phase == SelectionPhase.Idle)
        {
            HoverTarget = TargetAt(cursorX, cursorY);
        }
    }

    /// <summary>直接设定选区（UI 冒烟测试的预设选区）。</summary>
    public void SetSelection(PixelRect rect)
    {
        Selection = Clamp(rect);
        Phase = SelectionPhase.Selected;
        HoverTarget = null;
    }

    public void MouseMove(int x, int y)
    {
        switch (Phase)
        {
            case SelectionPhase.Idle:
                HoverTarget = TargetAt(x, y);
                break;

            case SelectionPhase.Drawing:
                (x, y) = ClampPoint(x, y);
                Selection = PixelRect.FromPoints(_anchorX, _anchorY, x, y);
                break;

            case SelectionPhase.Adjusting:
                Selection = Adjust(_adjustStart, _adjusting, x - _anchorX, y - _anchorY);
                break;
        }
    }

    /// <summary>左键按下。返回 false 表示本次按下不产生交互（例如在选区外按下）。</summary>
    public bool MouseDown(int x, int y)
    {
        switch (Phase)
        {
            case SelectionPhase.Idle:
                (_anchorX, _anchorY) = ClampPoint(x, y);
                Phase = SelectionPhase.Drawing;
                Selection = new PixelRect(_anchorX, _anchorY, _anchorX, _anchorY);
                return true;

            case SelectionPhase.Selected:
                var hit = IsLocked ? SelectionHit.None : HitTest(x, y);
                if (hit == SelectionHit.None)
                {
                    // 对标微信：已有选区时在选区外按下不重新框选（右键清除后才能重选）。
                    return false;
                }

                _adjusting = hit;
                _adjustStart = Selection!.Value;
                (_anchorX, _anchorY) = (x, y);
                Phase = SelectionPhase.Adjusting;
                return true;

            default:
                return false;
        }
    }

    public void MouseUp(int x, int y)
    {
        switch (Phase)
        {
            case SelectionPhase.Drawing:
                var moved = Math.Abs(x - _anchorX) + Math.Abs(y - _anchorY);
                if (moved < DragThreshold)
                {
                    // 单击：选中吸附的窗口（桌面、任务栏处是整个屏幕）；没有吸附目标时什么也不发生。
                    if (HoverTarget is { } target)
                    {
                        SetSelection(target);
                    }
                    else
                    {
                        Reset();
                    }

                    return;
                }

                MouseMove(x, y);
                if (Selection is { } drawn && drawn.Width >= MinSize && drawn.Height >= MinSize)
                {
                    Phase = SelectionPhase.Selected;
                    HoverTarget = null;
                }
                else
                {
                    Reset();
                }

                break;

            case SelectionPhase.Adjusting:
                MouseMove(x, y);
                Phase = SelectionPhase.Selected;
                break;
        }
    }

    /// <summary>
    /// 右键。返回 true 表示调用方应退出整个截图；false 表示只是清除了选区。
    /// </summary>
    public bool RightClick(int cursorX, int cursorY)
    {
        if (Phase == SelectionPhase.Idle)
        {
            return true;
        }

        if (IsLocked)
        {
            return false;
        }

        Reset();
        HoverTarget = TargetAt(cursorX, cursorY);
        return false;
    }

    /// <summary>
    /// 选中整个屏幕（Ctrl+A）。开始标注后选区已锁定，不响应。返回是否改变了选区。
    /// </summary>
    public bool SelectAll()
    {
        if (IsLocked || Phase is not (SelectionPhase.Idle or SelectionPhase.Selected))
        {
            return false;
        }

        SetSelection(Bounds);
        return true;
    }

    /// <summary>方向键微调：已有选区时整体平移，保持在边界内。</summary>
    public void Nudge(int dx, int dy)
    {
        if (Phase != SelectionPhase.Selected || IsLocked || Selection is not { } rect)
        {
            return;
        }

        Selection = Adjust(rect, SelectionHit.Move, dx, dy);
    }

    public SelectionHit HitTest(int x, int y)
    {
        if (Selection is not { } r || Phase is SelectionPhase.Idle or SelectionPhase.Drawing)
        {
            return SelectionHit.None;
        }

        var nearLeft = Math.Abs(x - r.Left) <= HandleRadius;
        var nearRight = Math.Abs(x - r.Right) <= HandleRadius;
        var nearTop = Math.Abs(y - r.Top) <= HandleRadius;
        var nearBottom = Math.Abs(y - r.Bottom) <= HandleRadius;
        var withinX = x >= r.Left - HandleRadius && x <= r.Right + HandleRadius;
        var withinY = y >= r.Top - HandleRadius && y <= r.Bottom + HandleRadius;

        if (nearLeft && nearTop) return SelectionHit.TopLeft;
        if (nearRight && nearTop) return SelectionHit.TopRight;
        if (nearLeft && nearBottom) return SelectionHit.BottomLeft;
        if (nearRight && nearBottom) return SelectionHit.BottomRight;
        if (nearLeft && withinY) return SelectionHit.Left;
        if (nearRight && withinY) return SelectionHit.Right;
        if (nearTop && withinX) return SelectionHit.Top;
        if (nearBottom && withinX) return SelectionHit.Bottom;

        return r.Contains(x, y) ? SelectionHit.Move : SelectionHit.None;
    }

    private void Reset()
    {
        Phase = SelectionPhase.Idle;
        Selection = null;
    }

    private PixelRect? TargetAt(int x, int y)
    {
        foreach (var target in _snapTargets)
        {
            if (target.Contains(x, y))
            {
                return target;
            }
        }

        // 对标微信：桌面、任务栏这类不在吸附列表里的地方对应整个屏幕，单击即截全屏。
        // 窗口列表送达前不回退，免得一打开就整屏高亮再跳到窗口上。
        return _snapTargetsReady ? Bounds : null;
    }

    /// <summary>按命中部位把起始选区平移/拉伸 (dx, dy)，结果规范化并限制在边界内。</summary>
    private PixelRect Adjust(PixelRect start, SelectionHit hit, int dx, int dy)
    {
        if (hit == SelectionHit.Move)
        {
            // 整体平移：只限制位移，不改变尺寸。
            dx = Math.Clamp(dx, Bounds.Left - start.Left, Bounds.Right - start.Right);
            dy = Math.Clamp(dy, Bounds.Top - start.Top, Bounds.Bottom - start.Bottom);
            return start.Offset(dx, dy);
        }

        int left = start.Left, top = start.Top, right = start.Right, bottom = start.Bottom;

        if (hit is SelectionHit.Left or SelectionHit.TopLeft or SelectionHit.BottomLeft) left += dx;
        if (hit is SelectionHit.Right or SelectionHit.TopRight or SelectionHit.BottomRight) right += dx;
        if (hit is SelectionHit.Top or SelectionHit.TopLeft or SelectionHit.TopRight) top += dy;
        if (hit is SelectionHit.Bottom or SelectionHit.BottomLeft or SelectionHit.BottomRight) bottom += dy;

        // 拉过对边时翻转（与微信一致），再限制在边界内并保证最小尺寸。
        var rect = Clamp(PixelRect.FromPoints(left, top, right, bottom));
        if (rect.Width < MinSize)
        {
            rect = rect with { Right = Math.Min(Bounds.Right, rect.Left + MinSize) };
        }

        if (rect.Height < MinSize)
        {
            rect = rect with { Bottom = Math.Min(Bounds.Bottom, rect.Top + MinSize) };
        }

        return rect;
    }

    private PixelRect Clamp(PixelRect rect)
    {
        var clamped = rect.Intersect(Bounds);
        return clamped.IsEmpty ? new PixelRect(Bounds.Left, Bounds.Top, Bounds.Left + MinSize, Bounds.Top + MinSize) : clamped;
    }

    private (int X, int Y) ClampPoint(int x, int y) =>
        (Math.Clamp(x, Bounds.Left, Bounds.Right), Math.Clamp(y, Bounds.Top, Bounds.Bottom));
}
