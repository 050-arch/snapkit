using Ta.Platform.Overlay;

namespace Ta.Platform.Tests;

/// <summary>覆盖层选区交互（snapkit M2）。</summary>
public class SelectionModelTests
{
    private static readonly PixelRect Screen = new(0, 0, 1920, 1080);

    private static SelectionModel Drawn(int x1, int y1, int x2, int y2)
    {
        var model = new SelectionModel(Screen);
        model.MouseDown(x1, y1);
        model.MouseMove(x2, y2);
        model.MouseUp(x2, y2);
        return model;
    }

    // ── 框选 ────────────────────────────────────────────────────────

    [Fact]
    public void 拖动框选后进入已选中()
    {
        var model = Drawn(100, 100, 300, 250);

        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(new PixelRect(100, 100, 300, 250), model.Selection);
    }

    [Fact]
    public void 反向拖动得到规范化选区()
    {
        var model = Drawn(300, 250, 100, 100);

        Assert.Equal(new PixelRect(100, 100, 300, 250), model.Selection);
    }

    [Fact]
    public void 拖到屏幕外被限制在边界内()
    {
        var model = Drawn(1800, 1000, 5000, 5000);

        Assert.Equal(new PixelRect(1800, 1000, 1920, 1080), model.Selection);
    }

    [Fact]
    public void 过小的框选回到空闲()
    {
        var model = Drawn(100, 100, 102, 110);

        Assert.Equal(SelectionPhase.Idle, model.Phase);
        Assert.Null(model.Selection);
    }

    // ── 窗口吸附 ────────────────────────────────────────────────────

    [Fact]
    public void 悬停高亮最上层的包含鼠标的窗口()
    {
        var model = new SelectionModel(Screen);
        var top = new PixelRect(200, 200, 600, 500);
        var below = new PixelRect(0, 0, 1000, 800);

        model.SetSnapTargets(new[] { top, below }, 10, 10);
        Assert.Equal(below, model.HoverTarget);

        model.MouseMove(300, 300);
        Assert.Equal(top, model.HoverTarget);
        Assert.Equal(top, model.Highlight);
    }

    [Fact]
    public void 单击吸附窗口选中整窗()
    {
        var model = new SelectionModel(Screen);
        var window = new PixelRect(200, 200, 600, 500);
        model.SetSnapTargets(new[] { window }, 300, 300);

        model.MouseDown(300, 300);
        Assert.Equal(window, model.Highlight); // 按下还没拖动，仍高亮窗口
        model.MouseUp(301, 300);

        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(window, model.Selection);
    }

    [Fact]
    public void 单击空白处不产生选区()
    {
        var model = new SelectionModel(Screen);

        model.MouseDown(300, 300);
        model.MouseUp(300, 300);

        Assert.Equal(SelectionPhase.Idle, model.Phase);
    }

    [Fact]
    public void 窗口之外的地方对应整个屏幕_单击截全屏()
    {
        var model = new SelectionModel(Screen);
        model.SetSnapTargets(new[] { new PixelRect(200, 200, 600, 500) }, 1500, 900);

        Assert.Equal(Screen, model.HoverTarget);

        model.MouseDown(1500, 900);
        model.MouseUp(1500, 900);

        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(Screen, model.Selection);
    }

    [Fact]
    public void 窗口列表送达前不整屏高亮()
    {
        var model = new SelectionModel(Screen);

        model.MouseMove(1500, 900);

        Assert.Null(model.HoverTarget);
    }

    [Fact]
    public void CtrlA_选中整个屏幕_已有选区时也替换()
    {
        var idle = new SelectionModel(Screen);
        Assert.True(idle.SelectAll());
        Assert.Equal(Screen, idle.Selection);
        Assert.Equal(SelectionPhase.Selected, idle.Phase);

        var selected = Drawn(100, 100, 300, 250);
        Assert.True(selected.SelectAll());
        Assert.Equal(Screen, selected.Selection);
    }

    [Fact]
    public void CtrlA_开始标注后不改选区()
    {
        var model = Drawn(100, 100, 300, 250);
        model.IsLocked = true;

        Assert.False(model.SelectAll());
        Assert.Equal(new PixelRect(100, 100, 300, 250), model.Selection);
    }

    [Fact]
    public void 吸附目标被裁到屏幕内()
    {
        var model = new SelectionModel(Screen);
        model.SetSnapTargets(new[] { new PixelRect(-100, -50, 400, 300) }, 10, 10);

        Assert.Equal(new PixelRect(0, 0, 400, 300), model.HoverTarget);
    }

    // ── 调整已有选区 ────────────────────────────────────────────────

    [Theory]
    [InlineData(100, 100, SelectionHit.TopLeft)]
    [InlineData(300, 100, SelectionHit.TopRight)]
    [InlineData(100, 250, SelectionHit.BottomLeft)]
    [InlineData(300, 250, SelectionHit.BottomRight)]
    [InlineData(100, 170, SelectionHit.Left)]
    [InlineData(304, 170, SelectionHit.Right)]
    [InlineData(200, 96, SelectionHit.Top)]
    [InlineData(200, 250, SelectionHit.Bottom)]
    [InlineData(200, 170, SelectionHit.Move)]
    [InlineData(500, 500, SelectionHit.None)]
    public void 命中手柄与选区(int x, int y, SelectionHit expected)
    {
        var model = Drawn(100, 100, 300, 250);

        Assert.Equal(expected, model.HitTest(x, y));
    }

    [Fact]
    public void 拖动选区整体平移且不改变尺寸()
    {
        var model = Drawn(100, 100, 300, 250);

        model.MouseDown(200, 170);
        model.MouseMove(250, 200);
        model.MouseUp(250, 200);

        Assert.Equal(new PixelRect(150, 130, 350, 280), model.Selection);
        Assert.Equal(SelectionPhase.Selected, model.Phase);
    }

    [Fact]
    public void 平移到边界时贴边而不变形()
    {
        var model = Drawn(100, 100, 300, 250);

        model.MouseDown(200, 170);
        model.MouseMove(-500, -500);
        model.MouseUp(-500, -500);

        Assert.Equal(new PixelRect(0, 0, 200, 150), model.Selection);
    }

    [Fact]
    public void 拉右下角手柄改变尺寸()
    {
        var model = Drawn(100, 100, 300, 250);

        model.MouseDown(300, 250);
        model.MouseMove(400, 300);
        model.MouseUp(400, 300);

        Assert.Equal(new PixelRect(100, 100, 400, 300), model.Selection);
    }

    [Fact]
    public void 拉手柄越过对边时翻转()
    {
        var model = Drawn(100, 100, 300, 250);

        model.MouseDown(300, 170); // 右边
        model.MouseMove(50, 170);
        model.MouseUp(50, 170);

        Assert.Equal(new PixelRect(50, 100, 100, 250), model.Selection);
    }

    [Fact]
    public void 选区外按下不重新框选()
    {
        var model = Drawn(100, 100, 300, 250);

        Assert.False(model.MouseDown(800, 800));
        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(new PixelRect(100, 100, 300, 250), model.Selection);
    }

    [Fact]
    public void 方向键微调平移一像素()
    {
        var model = Drawn(100, 100, 300, 250);

        model.Nudge(1, 0);
        model.Nudge(0, -1);

        Assert.Equal(new PixelRect(101, 99, 301, 249), model.Selection);
    }

    // ── 右键 ────────────────────────────────────────────────────────

    [Fact]
    public void 有选区时右键只清除选区()
    {
        var model = Drawn(100, 100, 300, 250);

        Assert.False(model.RightClick(200, 200));
        Assert.Equal(SelectionPhase.Idle, model.Phase);
        Assert.Null(model.Selection);
    }

    [Fact]
    public void 无选区时右键请求退出()
    {
        var model = new SelectionModel(Screen);

        Assert.True(model.RightClick(200, 200));
    }

    [Fact]
    public void 锁定后不能移动拉伸微调_右键也不清除选区()
    {
        var model = Drawn(100, 100, 300, 250);
        model.IsLocked = true;

        Assert.False(model.MouseDown(200, 170));
        model.Nudge(5, 5);
        Assert.False(model.RightClick(200, 200));

        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(new PixelRect(100, 100, 300, 250), model.Selection);
    }

    [Fact]
    public void 预设选区直接进入已选中()
    {
        var model = new SelectionModel(Screen);

        model.SetSelection(new PixelRect(10, 20, 110, 220));

        Assert.Equal(SelectionPhase.Selected, model.Phase);
        Assert.Equal(new PixelRect(10, 20, 110, 220), model.Selection);
    }
}
