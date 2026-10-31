using Ta.Platform.Overlay;

namespace Ta.Platform.Tests;

/// <summary>工具栏布局（snapkit M2b）。</summary>
public class ToolbarLayoutTests
{
    private const int ScreenWidth = 1920;
    private const int ScreenHeight = 1080;

    // 3 组：2 + 2 + 1 个按钮
    private static readonly ToolbarItem[] Items =
    {
        new(ToolbarIcon.Annotate, "标注", 1),
        new(ToolbarIcon.Pin, "钉图", 2),
        new(ToolbarIcon.Save, "保存", 3, StartsGroup: true),
        new(ToolbarIcon.Translate, "翻译", 4),
        new(ToolbarIcon.Done, "完成", 5, StartsGroup: true),
    };

    private static readonly int ExpectedWidth =
        ToolbarLayout.Padding * 2 + 5 * ToolbarLayout.ButtonSize + 2 * ToolbarLayout.Gap + 2 * ToolbarLayout.GroupSpacing;

    [Fact]
    public void 放在选区右下方且右对齐()
    {
        var selection = new PixelRect(400, 300, 1200, 700);

        var layout = ToolbarLayout.Compute(Items, selection, ScreenWidth, ScreenHeight);

        Assert.Equal(ExpectedWidth, layout.Bounds.Width);
        Assert.Equal(selection.Right, layout.Bounds.Right);
        Assert.Equal(selection.Bottom + ToolbarLayout.Margin, layout.Bounds.Top);
        Assert.False(layout.IsAbove);
    }

    [Fact]
    public void 下方放不下时翻到选区上方()
    {
        var selection = new PixelRect(400, 300, 1200, 1060);

        var layout = ToolbarLayout.Compute(Items, selection, ScreenWidth, ScreenHeight);

        Assert.Equal(selection.Top - ToolbarLayout.Margin, layout.Bounds.Bottom);
        Assert.True(layout.IsAbove);
    }

    [Fact]
    public void 选区占满全屏时放进选区内底部()
    {
        var selection = new PixelRect(0, 0, ScreenWidth, ScreenHeight);

        var layout = ToolbarLayout.Compute(Items, selection, ScreenWidth, ScreenHeight);

        Assert.True(layout.Bounds.Top >= 0);
        Assert.True(layout.Bounds.Bottom <= ScreenHeight);
        Assert.Equal(ScreenHeight - ToolbarLayout.Margin, layout.Bounds.Bottom);
    }

    [Fact]
    public void 选区很窄靠左时不越出屏幕左边()
    {
        var selection = new PixelRect(0, 100, 30, 200);

        var layout = ToolbarLayout.Compute(Items, selection, ScreenWidth, ScreenHeight);

        Assert.True(layout.Bounds.Left >= 0);
        Assert.Equal(ExpectedWidth, layout.Bounds.Width);
    }

    [Fact]
    public void 分组之间留出分隔线位置()
    {
        var layout = ToolbarLayout.Compute(Items, new PixelRect(400, 300, 1200, 700), ScreenWidth, ScreenHeight);

        Assert.Equal(2, layout.SeparatorXs.Count);
        Assert.Equal(ToolbarLayout.Gap, layout.Buttons[1].Left - layout.Buttons[0].Right);
        Assert.Equal(ToolbarLayout.GroupSpacing, layout.Buttons[2].Left - layout.Buttons[1].Right);
        Assert.InRange(layout.SeparatorXs[0], layout.Buttons[1].Right, layout.Buttons[2].Left);
    }

    [Fact]
    public void 命中测试返回按钮索引()
    {
        var layout = ToolbarLayout.Compute(Items, new PixelRect(400, 300, 1200, 700), ScreenWidth, ScreenHeight);
        var third = layout.Buttons[2];

        Assert.Equal(2, layout.HitTest(third.Left + 1, third.Top + 1));
        Assert.Equal(-1, layout.HitTest(layout.SeparatorXs[0], third.Top + 1));
        Assert.Equal(-1, layout.HitTest(0, 0));
    }
}
