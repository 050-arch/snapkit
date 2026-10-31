using Ta.Core.Agent;

namespace Ta.Annotation.Tests;

/// <summary>表情贴纸渲染（snapkit M3c 扩展类型）。</summary>
public class AnnotationRendererStickerTests
{
    private readonly TaAgentAnnotationRenderer _renderer = new();

    private static AnnotationOperation Sticker(double x, double y, string emoji = "😀", double size = 48) =>
        AnnotationOperation.CreateSticker(new AnnotationStickerOperation("st", new AnnotationPoint(x, y), emoji, size));

    [Fact]
    public void 贴纸以中心点放置且只改动贴纸范围内的像素()
    {
        var source = TestImages.Solid(200, 120, 255, 255, 255);

        var rendered = _renderer.Render(source, RecipeHelper.Of(Sticker(100, 60)));

        var bounds = TestImages.ChangedBounds(rendered, source);
        Assert.False(bounds.Empty);
        Assert.InRange(bounds.MinX, 76, 100);
        Assert.InRange(bounds.MaxX, 100, 124);
        Assert.InRange(bounds.MinY, 36, 60);
        Assert.InRange(bounds.MaxY, 60, 84);
    }

    [Fact]
    public void 贴纸是彩色的并与底图混合()
    {
        var source = TestImages.Solid(100, 100, 255, 255, 255);

        var rendered = _renderer.Render(source, RecipeHelper.Of(Sticker(50, 50, size: 64)));

        // 笑脸中心附近是黄色（彩色 emoji，而不是单色轮廓）
        var (r, g, b) = TestImages.Pixel(rendered, 50, 40);
        Assert.True(r > 200 && g > 150 && b < 120, $"期望黄色，实际 ({r},{g},{b})");

        // 角落保持底图白色（贴纸透明部分不覆盖底图）
        Assert.Equal((255, 255, 255), TestImages.Pixel(rendered, 2, 2));
    }

    [Fact]
    public void 贴纸部分越界时只画图内部分()
    {
        var source = TestImages.Solid(60, 60, 255, 255, 255);

        var rendered = _renderer.Render(source, RecipeHelper.Of(Sticker(0, 0, size: 48)));

        Assert.True(TestImages.ChangedPixelCount(rendered, source) > 0);
    }

    [Fact]
    public void 贴纸JSON往返且通过校验()
    {
        var recipe = RecipeHelper.Of(Sticker(12.5, 30, "👍", 40));

        var json = AnnotationRecipeJson.Serialize(recipe);
        var parsed = AnnotationRecipeJson.Parse(json);
        parsed.Validate();

        var sticker = Assert.Single(parsed.Operations).Sticker!;
        Assert.Equal("st", sticker.Id);
        Assert.Equal(new AnnotationPoint(12.5, 30), sticker.Center);
        Assert.Equal("👍", sticker.Emoji);
        Assert.Equal(40, sticker.Size);
    }

    [Fact]
    public void 空emoji校验失败()
    {
        var recipe = RecipeHelper.Of(AnnotationOperation.CreateSticker(
            new AnnotationStickerOperation("st", new AnnotationPoint(0, 0), "", 40)));

        Assert.Throws<AnnotationRecipeValidationError>(() => recipe.Validate());
    }
}
