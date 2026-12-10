using Ta.Platform.Overlay;
using Xunit;

namespace Ta.Platform.Tests;

/// <summary>截图上写字的排版（U4）。</summary>
public class TextLayoutTests
{
    private static string Wrap(string text, double width) => TextLayout.Join(text, TextLayout.Wrap(text, 20, width));

    [Fact]
    public void 写到边上自动折行_一个字都不丢()
    {
        Assert.Equal("一二三\n四五", Wrap("一二三四五", 65));
        Assert.Equal("一二\n三四", Wrap("一二\n三四", 500));
        Assert.Equal("一\n二", Wrap("一二", 1)); // 再窄也不会卡死
        Assert.Equal("", Wrap("", 100));
        Assert.Equal("\n", Wrap("\n", 100));
    }

    [Fact]
    public void 英文在空格处断()
    {
        Assert.Equal("hello \nworld", Wrap("hello world", TextLayout.Offsets("hello wor", 20)[^1]));
    }

    [Fact]
    public void 光标位置和点击位置互相对得上()
    {
        const string text = "第一行\n长长的第二行abc";
        var lines = TextLayout.Wrap(text, 20, 90);
        for (var i = 0; i <= text.Length; i++)
        {
            var (x, y) = TextLayout.CaretAt(text, lines, 20, i);
            Assert.Equal(i, TextLayout.IndexAt(text, lines, 20, x, y + 5));
        }
    }
}
