using System.Drawing;
using Ta.Core.Agent;
using Ta.Core.Imaging;

namespace Ta.Platform.Overlay;

/// <summary>正在写的文字排好版的样子，连同输入法还没上屏的字。截图和钉图标注共用。</summary>
internal readonly record struct TextView(
    string Text, IReadOnlyList<TextLayout.Line> Lines, TextFont Font, AnnotationPoint Origin, AnnotationColor Color,
    int SelectionStart, int SelectionEnd, int CompositionStart, int CompositionEnd)
{
    public const int FramePad = 4;
    public const int CaretBlinkMs = 530;
    public static readonly Color FrameColor = System.Drawing.Color.FromArgb(255, 0, 122, 255);

    /// <param name="areaWidth">图有多宽，写到右边就折行。</param>
    public static TextView? Of(TextInputBox? input, AnnotationTextOperation? text, double areaWidth, bool withComposition = true)
    {
        if (input is not { IsOpen: true } box || text is not { } editing)
        {
            return null;
        }

        var content = box.Text;
        var (start, end) = box.Selection;
        var composing = withComposition ? box.Composition : string.Empty;
        if (composing.Length > 0)
        {
            content = content[..start] + composing + content[end..];
            end = start;
        }

        var room = Math.Max(editing.FontSize * 4, areaWidth - editing.Origin.X);
        var font = TextFont.Of(editing);
        return new TextView(content, TextLayout.Wrap(content, font, room), font, editing.Origin, editing.Color,
            start, end, start, start + composing.Length);
    }

    /// <summary>折好行的文字。</summary>
    public string Joined => TextLayout.Join(Text, Lines);

    /// <summary>文字占的地方（图内坐标）。</summary>
    public RectangleF Bounds
    {
        get
        {
            var width = 0;
            foreach (var line in Lines)
            {
                width = Math.Max(width, TextLayout.Offsets(Text.Substring(line.Start, line.Length), Font)[^1]);
            }

            return new RectangleF((float)Origin.X, (float)Origin.Y,
                (float)Math.Max(width, Font.Size), (float)(Lines.Count * Font.Size * TextLayout.LineSpacing));
        }
    }

    /// <summary>离图内 (x, y) 最近的光标位置。</summary>
    public int IndexAt(double x, double y) => TextLayout.IndexAt(Text, Lines, Font, x - Origin.X, y - Origin.Y);

    /// <summary>输入法候选框该挨着的位置（图内坐标）。</summary>
    public (double X, double Y) InputAt
    {
        get
        {
            var at = TextLayout.CaretAt(Text, Lines, Font, CompositionEnd > CompositionStart ? CompositionStart : SelectionEnd);
            return (Origin.X + at.X, Origin.Y + at.Y);
        }
    }

    /// <summary>选中的底色、组字下划线、光标。g 的原点在图的左上角。</summary>
    public void DrawMarks(Graphics g, long caretSince)
    {
        var saved = g.Save();
        g.TranslateTransform((float)Origin.X, (float)Origin.Y);
        var lineHeight = (float)(Font.Size * TextLayout.LineSpacing);
        using (var selected = new SolidBrush(System.Drawing.Color.FromArgb(80, FrameColor)))
        using (var underline = new Pen(ToolbarPainter.ToColor(Color), 1.5f))
        {
            for (var row = 0; row < Lines.Count; row++)
            {
                var line = Lines[row];
                var offsets = TextLayout.Offsets(Text.Substring(line.Start, line.Length), Font);

                (float From, float To)? Span(int start, int end)
                {
                    var from = Math.Clamp(start - line.Start, 0, line.Length);
                    var to = Math.Clamp(end - line.Start, 0, line.Length);
                    return to > from ? (offsets[from], offsets[to]) : null;
                }

                if (Span(SelectionStart, SelectionEnd) is { } s)
                {
                    g.FillRectangle(selected, s.From, row * lineHeight, s.To - s.From, lineHeight);
                }

                if (Span(CompositionStart, CompositionEnd) is { } u)
                {
                    g.DrawLine(underline, u.From, (row + 1) * lineHeight, u.To, (row + 1) * lineHeight);
                }
            }
        }

        // 光标：两像素蓝色，外面一圈白，什么底色上都看得见。
        if ((Environment.TickCount64 - caretSince) / CaretBlinkMs % 2 == 0)
        {
            var at = TextLayout.CaretAt(Text, Lines, Font, CompositionEnd > CompositionStart ? CompositionEnd : SelectionEnd);
            using var halo = new SolidBrush(System.Drawing.Color.FromArgb(200, 255, 255, 255));
            using var bar = new SolidBrush(FrameColor);
            var y = (float)at.Y + lineHeight * 0.08f;
            g.FillRectangle(halo, (float)at.X - 1, y - 1, 4, lineHeight + 2);
            g.FillRectangle(bar, (float)at.X, y, 2, lineHeight);
        }

        g.Restore(saved);
    }

    /// <summary>外框。g 的原点在图的左上角。</summary>
    public void DrawFrame(Graphics g)
    {
        var b = Bounds;
        using var pen = new Pen(FrameColor, 1);
        g.DrawRectangle(pen, b.X - FramePad, b.Y - FramePad, b.Width + FramePad * 2, b.Height + FramePad * 2);
    }

    /// <summary>选中的文字右下角的圆点（拉它改大小），图内坐标。</summary>
    public static PointF? ScaleHandle(AnnotationSession session)
    {
        if (session.Selected is not { Text: not null } op || session.IsDrafting)
        {
            return null;
        }

        var b = AnnotationGeometry.Bounds(op);
        return new PointF((float)(b.X + b.Width + FramePad), (float)(b.Y + b.Height + FramePad));
    }

    public static bool OnScaleHandle(AnnotationSession session, double x, double y) =>
        ScaleHandle(session) is { } handle && Math.Abs(x - handle.X) <= 9 && Math.Abs(y - handle.Y) <= 9;

    /// <summary>在图内 (x, y) 点一下，文字从哪开始：对着第一行的中间，离右边、下边太近就往里挪。</summary>
    public static (double X, double Y) StartAt(double x, double y, double width, double height, double size) =>
        (Math.Clamp(x, 0, Math.Max(0, width - size * 6)), Math.Clamp(y - size * 0.7, 0, Math.Max(0, height - size * 1.3)));
}

/// <summary>用出图的渲染器画一段文字，只画文字所在的一小块。写的时候、拖的时候和存出来的一模一样。</summary>
internal sealed record LiveText(AnnotationOperation Op, Bitmap Image, RectangleF At)
{
    /// <param name="area">底图。</param>
    /// <param name="scale">底图一个逻辑像素有多少个像素。</param>
    /// <param name="under">文字底下已经画的标注；底图上已经有了就传空的。</param>
    public static LiveText? Render(
        Func<RgbaBitmap, IReadOnlyList<AnnotationOperation>, RgbaBitmap> render,
        RgbaBitmap area, double scale, IEnumerable<AnnotationOperation> under, AnnotationOperation op)
    {
        if (op.Text is not { } text)
        {
            return null;
        }

        var b = AnnotationGeometry.Bounds(op);
        var pad = text.FontSize / 2;
        var left = Math.Clamp((int)Math.Floor((b.X - pad) * scale), 0, area.Width);
        var top = Math.Clamp((int)Math.Floor((b.Y - pad) * scale), 0, area.Height);
        var right = Math.Clamp((int)Math.Ceiling((b.X + b.Width + pad) * scale), 0, area.Width);
        var bottom = Math.Clamp((int)Math.Ceiling((b.Y + b.Height + pad) * scale), 0, area.Height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        var operations = AnnotationGeometry
            .Scale(under.Append(op).ToList(), scale)
            .Select(o => AnnotationGeometry.Translate(o, -left, -top))
            .ToList();
        using var image = render(area.Crop(left, top, right - left, bottom - top), operations);
        return new LiveText(op, ToolbarPainter.ToBitmap(image), new RectangleF(
            (float)(left / scale), (float)(top / scale), (float)((right - left) / scale), (float)((bottom - top) / scale)));
    }
}
