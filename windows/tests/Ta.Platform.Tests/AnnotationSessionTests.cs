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

    private static bool Write(AnnotationSession session, double x, double y, string text)
    {
        session.BeginText(x, y);
        session.UpdateText(text);
        return session.EndText();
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
        Assert.Equal(20, mosaic.Scale);
    }

    [Fact]
    public void 马赛克力度和粗细分开选_不影响已经画好的()
    {
        var session = With(AnnotationTool.Mosaic);
        session.SelectMosaicStrength(0);
        Drag(session, 0, 0, 50, 0);
        session.SelectMosaicStrength(3);
        session.SelectSize(99); // 最粗一档
        Drag(session, 0, 50, 50, 50);

        Assert.Equal((20.0, 10.0), (session.Operations[0].Mosaic!.LineWidth, session.Operations[0].Mosaic!.Scale));
        Assert.Equal((200.0, 64.0), (session.Operations[1].Mosaic!.LineWidth, session.Operations[1].Mosaic!.Scale));

        // 马赛克多出来的粗细档不带到别的工具去。
        session.ToggleTool(AnnotationTool.Pen);
        Assert.Equal(1, session.SizeLevel);
        Assert.Equal(3, new AnnotationSession { Style = session.Style }.MosaicStrength);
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
    public void 裁剪能撤销重做也不会被点中()
    {
        var session = new AnnotationSession();
        session.Add(AnnotationOperation.CreateCrop(new AnnotationCropOperation(new AnnotationRect(10, 10, 50, 50))));

        Assert.Null(session.HitTest(0, 0));
        Assert.True(session.Undo());
        Assert.Empty(session.Operations);
        Assert.True(session.Redo());
        Assert.Single(session.Operations);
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
        Assert.Equal(30, mosaic.Scale);

        var rect = scaled[1].RectShape!;
        Assert.Equal(new AnnotationRect(15, 15, 60, 30), rect.Rect);
        Assert.Equal(6, rect.LineWidth);
    }

    // ── M3b：选中、移动、删除、文字 ─────────────────────────────────

    [Fact]
    public void 刚画好的标注自动选中()
    {
        var session = With(AnnotationTool.Rectangle);

        Drag(session, 10, 10, 60, 60);

        Assert.Equal(0, session.SelectedIndex);
    }

    [Fact]
    public void 命中测试返回最上层的标注()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 100, 100);
        Drag(session, 40, 40, 80, 80);

        Assert.Equal(1, session.HitTest(50, 50));
        Assert.Equal(0, session.HitTest(10, 10));
        Assert.Null(session.HitTest(300, 300));
    }

    [Fact]
    public void 斜线箭头只在线附近命中()
    {
        var session = With(AnnotationTool.Arrow);
        Drag(session, 0, 0, 200, 200);

        Assert.Equal(0, session.HitTest(100, 101));
        Assert.Null(session.HitTest(180, 20)); // 在外接矩形内，但离线很远
    }

    [Fact]
    public void 拖动选中的标注整体平移()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 10, 10, 60, 40);

        Assert.True(session.BeginMove());
        session.Move(5, 5);
        session.EndMove(20, 30);

        Assert.Equal(new AnnotationRect(30, 40, 50, 30), Assert.Single(session.Operations).RectShape!.Rect);
    }

    [Fact]
    public void 移动可以撤销_没动不留撤销步骤()
    {
        var session = With(AnnotationTool.Pen);
        Drag(session, 0, 0, 50, 0);

        session.BeginMove();
        session.EndMove(0, 0);
        session.BeginMove();
        session.EndMove(10, 0);

        Assert.Equal(10, session.Operations[0].Stroke!.Points[0].X);
        Assert.True(session.Undo()); // 撤销移动
        Assert.Equal(0, session.Operations[0].Stroke!.Points[0].X);
        Assert.True(session.Undo()); // 撤销画笔本身
        Assert.False(session.HasOperations);
        Assert.False(session.Undo());
    }

    [Fact]
    public void 删除选中的标注并可撤销()
    {
        var session = With(AnnotationTool.Ellipse);
        Drag(session, 0, 0, 40, 40);
        Drag(session, 50, 50, 90, 90);
        session.Select(0);

        Assert.True(session.DeleteSelected());
        Assert.Equal(new AnnotationRect(50, 50, 40, 40), Assert.Single(session.Operations).RectShape!.Rect);
        Assert.Null(session.SelectedIndex);

        Assert.True(session.Undo());
        Assert.Equal(2, session.Operations.Count);
    }

    [Fact]
    public void 没有选中时删除无效()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 40, 40);
        session.Select(null);

        Assert.False(session.DeleteSelected());
        Assert.Single(session.Operations);
    }

    [Fact]
    public void 文字工具不走拖动草稿()
    {
        var session = With(AnnotationTool.Text);

        Assert.False(session.Begin(10, 10));
    }

    [Fact]
    public void 添加文字使用当前颜色和字号并选中()
    {
        var session = With(AnnotationTool.Text);
        session.SelectColor(2);
        session.SetTextSize(30);

        Assert.True(Write(session, 12, 34, "你好 snapkit\n第二行  "));

        var text = Assert.Single(session.Operations).Text!;
        Assert.Equal(new AnnotationPoint(12, 34), text.Origin);
        Assert.Equal("你好 snapkit\n第二行", text.Text);
        Assert.Equal(AnnotationSession.Palette[2], text.Color);
        Assert.Equal(30, text.FontSize);
        Assert.Equal(0, session.SelectedIndex);
    }

    [Fact]
    public void 空白文字不添加()
    {
        var session = With(AnnotationTool.Text);

        Assert.False(Write(session, 0, 0, "  \n "));
        Assert.False(session.HasOperations);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void 文字的外接矩形按行数和字数估算()
    {
        var session = With(AnnotationTool.Text);
        session.SetTextSize(16);
        Write(session, 0, 0, "中文字\nab");

        var bounds = AnnotationGeometry.Bounds(session.Operations[0]);

        Assert.Equal(48, bounds.Width, 3);        // 3 个全角字 × 16
        Assert.Equal(2 * 16 * 1.2, bounds.Height, 3);
    }

    [Fact]
    public void 文字缩放同时缩放位置和字号()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 10, 20, "x");

        var text = AnnotationGeometry.Scale(session.Operations, 2)[0].Text!;

        Assert.Equal(new AnnotationPoint(20, 40), text.Origin);
        Assert.Equal(44, text.FontSize);
    }

    [Fact]
    public void 写好的文字能回去改_撤销一次回到原样()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 10, 20, "写错了");

        Assert.True(session.BeginEditText(0));
        Assert.Equal("写错了", session.EditingText!.Text);
        session.UpdateText("写对了");
        Assert.True(session.EndText());

        Assert.Equal("写对了", Assert.Single(session.Operations).Text!.Text);
        Assert.Equal(new AnnotationPoint(10, 20), session.Operations[0].Text!.Origin);
        session.Undo();
        Assert.Equal("写错了", session.Operations[0].Text!.Text);
    }

    [Fact]
    public void 回去看一眼没改_不多出撤销步骤()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 10, 20, "没改");

        session.BeginEditText(0);
        Assert.False(session.EndText());

        session.Undo();
        Assert.False(session.HasOperations);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void 删空的文字就没了()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 10, 20, "不要了");

        session.BeginEditText(0);
        session.UpdateText("");
        session.EndText();

        Assert.False(session.HasOperations);
        Assert.Null(session.SelectedIndex);
        session.Undo();
        Assert.True(session.HasOperations);
    }

    [Fact]
    public void 正在写和写好选中的文字_换颜色大小都跟着变()
    {
        var session = With(AnnotationTool.Text);
        session.BeginText(0, 0);
        session.UpdateText("字");
        session.SelectColor(3);
        session.SetTextSize(30);
        session.EndText();
        Assert.Equal((AnnotationSession.Palette[3], 30.0), (session.Operations[0].Text!.Color, session.Operations[0].Text!.FontSize));

        session.SelectColor(1);

        Assert.Equal(AnnotationSession.Palette[1], session.Operations[0].Text!.Color);
        session.Undo();
        Assert.Equal(AnnotationSession.Palette[3], session.Operations[0].Text!.Color);
    }

    [Fact]
    public void 换颜色不影响选中的矩形()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 50, 50);

        session.SelectColor(3);

        Assert.Equal(AnnotationSession.Palette[0], session.Operations[0].RectShape!.Color);
    }

    [Fact]
    public void 拉角上的圆点改大小_左上角不动()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 10, 20, "放大");
        var b = AnnotationGeometry.Bounds(session.Operations[0]);

        Assert.True(session.BeginScale());
        session.ScaleTo(b.X + b.Width * 2, b.Y + b.Height * 2);
        session.EndScale();

        Assert.Equal(44, session.Operations[0].Text!.FontSize);
        Assert.Equal(new AnnotationPoint(10, 20), session.Operations[0].Text!.Origin);
        session.Undo();
        Assert.Equal(22, session.Operations[0].Text!.FontSize);

        session.Select(0);
        session.BeginScale();
        session.EndScale();
        session.Undo();
        Assert.False(session.HasOperations); // 拉了没变不算一步
    }

    [Fact]
    public void 字体加粗底色_写的时候和选中后都能改_撤销一步一步退()
    {
        var session = With(AnnotationTool.Text);
        session.SetFont("楷体");
        Write(session, 0, 0, "字");
        session.ToggleBold();
        session.TogglePlate();

        var text = session.Operations[0].Text!;
        Assert.Equal(("楷体", true, true), (text.Font, text.Bold, text.Plate));
        session.Undo();
        Assert.False(session.Operations[0].Text!.Plate);
        Assert.True(session.Operations[0].Text!.Bold);
    }

    [Fact]
    public void 选中哪段字_工具栏就显示哪段的样子()
    {
        var session = With(AnnotationTool.Text);
        session.SetTextSize(40);
        session.SetFont("宋体");
        Write(session, 0, 0, "大");
        session.Select(null);
        session.SetTextSize(14);
        session.SetFont(null);
        Write(session, 0, 100, "小");

        session.Select(0);

        Assert.Equal((40.0, "宋体"), (session.FontSize, session.TextFace));
        Assert.Equal(14, session.Operations[1].Text!.FontSize);
    }

    [Fact]
    public void 写字的样子能存下来再用()
    {
        var session = With(AnnotationTool.Text);
        session.SetFont("黑体");
        session.SetTextSize(36);
        session.ToggleBold();
        session.SetColor(new AnnotationColor(0.2, 0.4, 0.6));

        var next = new AnnotationSession { Style = session.Style };

        Assert.Equal(session.Style, next.Style);
        Assert.Equal(-1, next.ColorIndex); // 自己挑的颜色不在那六个里
        next.Style = new TextStyle(null, 9999, false, false, "不是颜色");
        Assert.Equal(AnnotationSession.MaxFontSize, next.FontSize);
    }

    [Fact]
    public void 撤销后能重做_画了新的就不能再重做()
    {
        var session = With(AnnotationTool.Text);
        Write(session, 0, 0, "一");
        session.Add(AnnotationOperation.CreateNumber(new AnnotationNumberOperation("n", new AnnotationPoint(5, 5), 1, session.Color, 28)));
        session.Undo();
        session.Undo();
        Assert.Empty(session.Operations);

        Assert.True(session.Redo());
        Assert.Equal("一", Assert.Single(session.Operations).Text!.Text);

        Write(session, 0, 50, "二");
        Assert.False(session.Redo());
        Assert.Equal(2, session.Operations.Count);
    }

    // ── M3c：表情贴纸 ───────────────────────────────────────────────

    [Fact]
    public void 单击放置当前emoji并选中()
    {
        var session = With(AnnotationTool.Emoji);
        session.SelectEmoji(4);
        session.SelectSize(2);

        Assert.False(session.Begin(10, 10)); // 不走拖动草稿
        Assert.True(session.AddSticker(50, 60));

        var sticker = Assert.Single(session.Operations).Sticker!;
        Assert.Equal(AnnotationSession.EmojiPalette[4], sticker.Emoji);
        Assert.Equal(new AnnotationPoint(50, 60), sticker.Center);
        Assert.Equal(72, sticker.Size);
        Assert.Equal(0, session.SelectedIndex);
    }

    [Fact]
    public void 贴纸可以命中拖动和撤销()
    {
        var session = With(AnnotationTool.Emoji);
        session.SelectSize(1); // 48
        session.AddSticker(100, 100);

        Assert.Equal(0, session.HitTest(120, 80));   // 在 48×48 范围内
        Assert.Null(session.HitTest(130, 100));      // 超出半边长 24 + 容差 4

        session.BeginMove();
        session.EndMove(10, -5);
        Assert.Equal(new AnnotationPoint(110, 95), session.Operations[0].Sticker!.Center);

        Assert.True(session.Undo());
        Assert.Equal(new AnnotationPoint(100, 100), session.Operations[0].Sticker!.Center);
    }

    [Fact]
    public void 贴纸缩放同时缩放中心和边长()
    {
        var session = With(AnnotationTool.Emoji);
        session.SelectSize(0); // 32
        session.AddSticker(10, 20);

        var sticker = AnnotationGeometry.Scale(session.Operations, 1.5)[0].Sticker!;

        Assert.Equal(new AnnotationPoint(15, 30), sticker.Center);
        Assert.Equal(48, sticker.Size);
    }

    [Fact]
    public void 缩放系数为1时原样返回()
    {
        var session = With(AnnotationTool.Rectangle);
        Drag(session, 0, 0, 40, 40);

        Assert.Same(session.Operations, AnnotationGeometry.Scale(session.Operations, 1));
    }
}
