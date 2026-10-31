using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Ta.Core.Imaging;

namespace Ta.OCR.Tests.Paddle;

/// <summary>画出已知文字的“截图”，用来核对识别和排版是否与原文 1:1。</summary>
internal static class SampleScreens
{
    public sealed record Sample(string Name, RgbaBitmap Image, string Expected);

    /// <summary>白底文档：网址、全大写、手动换行、空行分段、编号列表、左右两栏。</summary>
    public static Sample Document()
    {
        var lines = new (int X, int Y, string Text)[]
        {
            (20, 20, "直接下载：https://github.com/example/demo/releases/v1.0.zip"),
            (20, 55, "API KEY 和 Base URL 都要原样保留，不能改成小写。"),
            (20, 90, "这一行故意写得比较长，用来看软换行会不会被合并到"),
            (20, 120, "下一行里面去。"),
            (20, 170, "1. 解压到 D:\\snapkit"),
            (20, 205, "2. 双击 snapkit.exe，按 Alt+A 截图"),
            (20, 260, "左栏：发布页"),
            (480, 260, "Right Column: SHOW MORE"),
        };
        var image = Render(900, 310, Color.White, Color.Black, "Microsoft YaHei UI", 14, lines);
        return new Sample("文档", image,
            "直接下载：https://github.com/example/demo/releases/v1.0.zip\n"
            + "API KEY 和 Base URL 都要原样保留，不能改成小写。\n"
            + "这一行故意写得比较长，用来看软换行会不会被合并到\n"
            + "下一行里面去。\n"
            + "\n"
            + "1. 解压到 D:\\snapkit\n"
            + "2. 双击 snapkit.exe，按 Alt+A 截图\n"
            + "\n"
            + "左栏：发布页 Right Column: SHOW MORE");
    }

    /// <summary>深色界面小字：表格式的几列、全大写状态、错误码。</summary>
    public static Sample DarkUi()
    {
        var rows = new (int X, int Y, string Text)[]
        {
            (14, 12, "名称"), (150, 12, "状态"), (260, 12, "版本"),
            (14, 40, "snapkit.exe"), (150, 40, "RUNNING"), (260, 40, "v0.1.0"),
            (14, 68, "Ta.Shell.exe"), (150, 68, "Stopped"), (260, 68, "v2.3"),
            (14, 110, "提示：按 Ctrl+Shift+S 可以 SAVE 当前截图到 Pictures\\snapkit。"),
            (14, 138, "Error 0xC00D3E85: MF_E_INVALIDMEDIATYPE"),
        };
        var image = Render(560, 168, Color.FromArgb(32, 33, 36), Color.FromArgb(220, 220, 220), "Microsoft YaHei UI", 9, rows);
        return new Sample("深色小字", image,
            "名称 状态 版本\n"
            + "snapkit.exe RUNNING v0.1.0\n"
            + "Ta.Shell.exe Stopped v2.3\n"
            + "\n"
            + "提示：按 Ctrl+Shift+S 可以 SAVE 当前截图到 Pictures\\snapkit。\n"
            + "Error 0xC00D3E85: MF_E_INVALIDMEDIATYPE");
    }

    /// <summary>聊天窗口式中英混排正文（与用户实测失败的截图同类）。</summary>
    public static Sample Chat()
    {
        var lines = new (int X, int Y, string Text)[]
        {
            (16, 14, "I'll put it in a GitHub Release on your private snapkit repo. You can download it from"),
            (16, 38, "there in a browser while signed in to GitHub."),
            (16, 76, "我把安装包上传到你自己的 GitHub 仓库了，用浏览器打开链接就能下载。"),
            (16, 112, "直接下载：https://github.com/050-arch/snapkit/releases/download/v0.1.0-preview/snapkit-"),
            (16, 136, "windows-x64-v0.1.0.zip"),
            (16, 172, "• 仓库是私有的，要先用你的 GitHub 账号 050-arch 登录才能下载。没登录时打开会显示 404，"),
            (34, 196, "这不是链接坏了。"),
            (16, 224, "• 文件 83.8 MB，是最新版，录屏和麦克风录音都在里面。"),
        };
        var image = Render(780, 252, Color.FromArgb(250, 249, 245), Color.FromArgb(40, 40, 40), "Microsoft YaHei UI", 10.5f, lines);
        return new Sample("聊天", image,
            "I'll put it in a GitHub Release on your private snapkit repo. You can download it from\n"
            + "there in a browser while signed in to GitHub.\n"
            + "\n"
            + "我把安装包上传到你自己的 GitHub 仓库了，用浏览器打开链接就能下载。\n"
            + "\n"
            + "直接下载：https://github.com/050-arch/snapkit/releases/download/v0.1.0-preview/snapkit-\n"
            + "windows-x64-v0.1.0.zip\n"
            + "\n"
            + "• 仓库是私有的，要先用你的 GitHub 账号 050-arch 登录才能下载。没登录时打开会显示 404，\n"
            + " 这不是链接坏了。\n"
            + "• 文件 83.8 MB，是最新版，录屏和麦克风录音都在里面。");
    }

    /// <summary>同一个字符串里用几个空格隔开的“列”：检测会把它们框成一个框，空格要靠字符位置补回来。</summary>
    public static Sample SpacedColumns()
    {
        var lines = new (int X, int Y, string Text)[]
        {
            (14, 12, "设置    快捷键    AI 模型"),
            (14, 36, "Error 0xC00D3E85: MF_E_INVALIDMEDIATYPE"),
        };
        var image = Render(420, 66, Color.FromArgb(32, 33, 36), Color.FromArgb(220, 220, 220), "Microsoft YaHei UI", 9, lines);
        return new Sample("空格分列", image, "设置 快捷键 AI 模型\nError 0xC00D3E85: MF_E_INVALIDMEDIATYPE");
    }

    public static IEnumerable<Sample> All() => new[] { Document(), DarkUi(), Chat(), SpacedColumns() };

    /// <summary>比较时把连续空格看作一个：分栏补几个空格取决于字宽估算，只要求有空格、行和空行一致。</summary>
    public static string Canonical(string text) =>
        string.Join("\n", text.Replace("\r", string.Empty).Split('\n')
            .Select(line => System.Text.RegularExpressions.Regex.Replace(line.Trim(), " {2,}", " ")));

    private static RgbaBitmap Render(int width, int height, Color background, Color foreground, string font, float size,
        IEnumerable<(int X, int Y, string Text)> lines)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            graphics.Clear(background);
            using var typeface = new Font(font, size);
            using var brush = new SolidBrush(foreground);
            foreach (var (x, y, text) in lines)
            {
                graphics.DrawString(text, typeface, brush, x, y);
            }
        }

        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[width * height * 4];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            var rgba = new RgbaBitmap(width, height);
            for (var i = 0; i < bgra.Length; i += 4)
            {
                rgba.Pixels[i] = bgra[i + 2];
                rgba.Pixels[i + 1] = bgra[i + 1];
                rgba.Pixels[i + 2] = bgra[i];
                rgba.Pixels[i + 3] = 255;
            }

            return rgba;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
