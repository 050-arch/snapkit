using Ta.Core.Agent;
using Ta.Platform.Overlay;

namespace Ta.Platform.Tests;

/// <summary>覆盖层标注会话（snapkit M3a）。</summary>
public class AnnotationSessionTests
{
    private static AnnotationSession With(AnnotationTool tool)
    {
        var session = new AnnotationSession();
        session.ToggleTool(tool);
        return session;
    }

    private static void Drag(AnnotationSession session, double x1, double y1, double x2, double y2)
    {
        session.Begin(x1, y1);
        session.Extend((x1 + x2) / 2, (y1 + y2) / 2);
        session.End(x2, y2);
    }

    [Fact]
    public void 没有选工具时不能开始画()
    {
        var session = new AnnotationSession();

        Assert.False(session.Begin(10, 10));
        Assert.False(session.HasOperations);
    }

    [Fact]
    public void 再点同一个工具取消选择()
    {
        var session = With(AnnotationTool.Arrow);

        session.ToggleTool(AnnotationTool.Arrow);

        Assert.Null(session.ActiveTool);
    }

    [Fact]
    public void 反向拖出的矩形被规范化()
    {
        var session = With(AnnotationTool.Rectangle);

        Drag(session, 120, 80, 20, 10);

        var op = Assert.Single(session.Operations);
        Assert.Equal(AnnotationOperationType.Rectangle, op.Type);
        Assert.Equal(new AnnotationRect(20, 10, 100, 70), op.RectShape!.Rect);
    }

    [Fact]
    public void 误触的小矩形不提交()
    {
        var session = With(AnnotationTool.Ellipse);

        session.Begin(10, 10);

        Assert.False(session.End(11, 12));
        Assert.False(session.HasOperations);
    }

    [Fact]
    public void 箭头记录起点和终点()
    {
        var session = With(AnnotationTool.Arrow);

        Drag(session, 5, 5, 90, 40);

        var arrow = Assert.Single(session.Operations).Arrow!;
        Assert.Equal(new AnnotationPoint(5, 5), arrow.Start);
        Assert.Equal(new AnnotationPoint(90, 40), arrow.End);
    }

    [Fact]
    public void 画笔记录轨迹并忽略几乎重合的点()
    {
        var session = With(AnnotationTool.Pen);

        session.Begin(0, 0);
        session.Extend(0.5, 0.5); // 太近，忽略
        session.Extend(10, 0);
        session.Extend(20, 5);
        session.End(20, 5); // 与上一点重合，忽略

        var stroke = Assert.Single(session.Operations).Stroke!;
        Assert.Equal(3, stroke.Points.Length);
    }

    [Fact]
    public void 单击画笔也留下一个点()
    {
        var session = With(AnnotationTool.Pen);

        session.Begin(30, 30);
        session.End(30, 30);

        Assert.Single(Assert.Single(session.Operations).Stroke!.Points);
    }

    [Fact]
    public void 马赛克是画笔模式并使用马赛克档位宽度()
    {
        var session = With(AnnotationTool.Mosaic);
        session.SelectSize(2);

        Drag(session, 0, 0, 50, 0);

        var mosaic = Assert.Single(session.Operations).Mosaic!;
        Assert.Equal(AnnotationMosaicMode.Brush, mosaic.Mode);
        Assert.Equal(32, mosaic.LineWidth);
        Assert.Equal(AnnotationSession.MosaicBlockSize, mosaic.Scale);
    }

    [Fact]
    public void 颜色和粗细作用于新标注()
    {
        var session = With(AnnotationTool.Rectangle);
        session.SelectColor(3);
        session.SelectSize(0);

        Drag(session, 0, 0, 40, 40);

        var rect = Assert.Single(session.Operations).RectShape!;
        Assert.Equal(AnnotationSession.Palette[3], rect.Color);
        Assert.Equal(2, rect.LineWidth);
    }

    [Fact]
    public void 撤销按顺序移除最后一个标注()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 40, 40);
        session.ToggleTool(AnnotationTool.Arrow);
        Drag(session, 0, 0, 40, 40);

        Assert.True(session.Undo());
        Assert.Equal(AnnotationOperationType.Rectangle, Assert.Single(session.Operations).Type);
        Assert.True(session.Undo());
        Assert.False(session.Undo());
    }

    [Fact]
    public void 每个标注的编号唯一()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 40, 40);
        Drag(session, 10, 10, 60, 60);

        var ids = session.Operations.Select(o => o.ElementId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void 草稿与提交结果一致()
    {
        var session = With(AnnotationTool.Rectangle);
        session.Begin(10, 10);
        session.Extend(60, 50);

        var draft = session.Draft();
        session.End(60, 50);

        Assert.Equal(draft!.RectShape!.Rect, Assert.Single(session.Operations).RectShape!.Rect);
    }

    [Fact]
    public void 缩放同时缩放坐标线宽和马赛克块()
    {
        var session = With(AnnotationTool.Mosaic);
        Drag(session, 10, 20, 30, 20);
        session.ToggleTool(AnnotationTool.Rectangle);
        Drag(session, 10, 10, 50, 30);

        var scaled = AnnotationGeometry.Scale(session.Operations, 1.5);

        var mosaic = scaled[0].Mosaic!;
        Assert.Equal(new AnnotationPoint(15, 30), mosaic.Points![0]);
        Assert.Equal(30, mosaic.LineWidth);
        Assert.Equal(15, mosaic.Scale);

        var rect = scaled[1].RectShape!;
        Assert.Equal(new AnnotationRect(15, 15, 60, 30), rect.Rect);
        Assert.Equal(6, rect.LineWidth);
    }

    [Fact]
    public void 缩放系数为1时原样返回()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 40, 40);

        Assert.Same(session.Operations, AnnotationGeometry.Scale(session.Operations, 1));
    }
}
