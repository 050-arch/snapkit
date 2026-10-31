using Ta.Core.Agent;
using Ta.Core.Imaging;

namespace Ta.Annotation.Tests;

/// <summary>
/// Agent 连续标注会话（snapkit M5）。
/// 回归：Ta Windows v0.1.0 已知缺陷“先打码再加箭头，打码会消失”。
/// </summary>
public class AnnotationRecipeSessionTests
{
    private static AnnotationOperation Mosaic(string id, AnnotationRect rect) =>
        AnnotationOperation.CreateMosaic(new AnnotationMosaicOperation(id, AnnotationMosaicMode.Rect, rect, null, 0, 8));

    private static AnnotationOperation Arrow(string id) =>
        AnnotationOperation.CreateArrow(new AnnotationArrowOperation(
            id, new AnnotationPoint(70, 10), new AnnotationPoint(90, 30), AnnotationColor.Red_, 4, false));

    private static AnnotationOperation Eraser(params string[] ids) =>
        AnnotationOperation.CreateEraser(new AnnotationEraserOperation(ids));

    private static readonly AnnotationRect MosaicArea = new(0, 0, 40, 40);

    /// <summary>马赛克区域里是否还是原样（渐变没被块化）。</summary>
    private static bool MosaicAreaUntouched(RgbaBitmap rendered, RgbaBitmap source)
    {
        for (var x = 0; x < 40; x++)
        {
            if (TestImages.Pixel(rendered, x, 20) != TestImages.Pixel(source, x, 20))
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public void 先打码再加箭头_打码仍然保留()
    {
        var source = TestImages.HorizontalGradient(100, 50);
        var session = new AnnotationRecipeSession(source);

        session.Apply(RecipeHelper.Of(Mosaic("m", MosaicArea)));
        var result = session.Apply(RecipeHelper.Of(Arrow("a")));

        Assert.False(MosaicAreaUntouched(result.Image, source), "加箭头之后马赛克消失了（上游缺陷复现）。");
        Assert.True(TestImages.ChangedPixelCount(result.Image, source) > 0);
        Assert.Equal(2, result.ElementCount);
    }

    [Fact]
    public void 累积渲染等于一次性渲染全部操作()
    {
        var source = TestImages.Checker(100, 50);
        var session = new AnnotationRecipeSession(source);

        session.Apply(RecipeHelper.Of(Mosaic("m", MosaicArea)));
        var incremental = session.Apply(RecipeHelper.Of(Arrow("a"))).Image;

        var oneShot = new TaAgentAnnotationRenderer().Render(source, RecipeHelper.Of(Mosaic("m", MosaicArea), Arrow("a")));

        Assert.Equal(TestImages.Digest(oneShot), TestImages.Digest(incremental));
    }

    [Fact]
    public void 橡皮可以擦掉之前配方里的元素()
    {
        var source = TestImages.HorizontalGradient(100, 50);
        var session = new AnnotationRecipeSession(source);
        session.Apply(RecipeHelper.Of(Mosaic("m", MosaicArea)));
        session.Apply(RecipeHelper.Of(Arrow("a")));

        var result = session.Apply(RecipeHelper.Of(Eraser("m")));

        Assert.True(MosaicAreaUntouched(result.Image, source));
        Assert.Equal(1, result.ElementCount);
    }

    [Fact]
    public void 重复的元素ID被拒绝且会话状态不变()
    {
        var session = new AnnotationRecipeSession(TestImages.Checker(100, 50));
        session.Apply(RecipeHelper.Of(Arrow("a")));

        Assert.Throws<AnnotationRecipeValidationError>(() => session.Apply(RecipeHelper.Of(Arrow("a"))));
        Assert.Single(session.Elements);
    }

    [Fact]
    public void 橡皮擦不存在的元素被拒绝()
    {
        var session = new AnnotationRecipeSession(TestImages.Checker(100, 50));

        Assert.Throws<AnnotationRecipeValidationError>(() => session.Apply(RecipeHelper.Of(Eraser("nope"))));
    }

    [Fact]
    public void 撤销与重做按配方为单位()
    {
        var source = TestImages.HorizontalGradient(100, 50);
        var session = new AnnotationRecipeSession(source);
        session.Apply(RecipeHelper.Of(Mosaic("m", MosaicArea)));
        session.Apply(RecipeHelper.Of(Arrow("a")));

        var undone = session.Undo();
        Assert.Equal(1, undone.ElementCount);
        Assert.False(MosaicAreaUntouched(undone.Image, source)); // 撤销箭头，马赛克还在
        Assert.True(undone.CanUndo);
        Assert.True(undone.CanRedo);

        var empty = session.Undo();
        Assert.Equal(0, empty.ElementCount);
        Assert.Equal(TestImages.Digest(source), TestImages.Digest(empty.Image));
        Assert.False(empty.CanUndo);

        var redone = session.Redo();
        Assert.Equal(1, redone.ElementCount);
        Assert.False(MosaicAreaUntouched(redone.Image, source));
    }

    [Fact]
    public void 新操作清空重做栈()
    {
        var session = new AnnotationRecipeSession(TestImages.Checker(100, 50));
        session.Apply(RecipeHelper.Of(Arrow("a")));
        session.Undo();

        var result = session.Apply(RecipeHelper.Of(Mosaic("m", MosaicArea)));

        Assert.False(result.CanRedo);
    }

    [Fact]
    public void 裁剪在后续配方里保持()
    {
        var source = TestImages.Checker(100, 50);
        var session = new AnnotationRecipeSession(source);

        session.Apply(RecipeHelper.Of(
            AnnotationOperation.CreateCrop(new AnnotationCropOperation(new AnnotationRect(0, 0, 60, 30))),
            Mosaic("m", new AnnotationRect(0, 0, 20, 20))));
        var result = session.Apply(RecipeHelper.Of(Arrow("a")));

        Assert.Equal(60, result.Image.Width);
        Assert.Equal(30, result.Image.Height);
    }
}
