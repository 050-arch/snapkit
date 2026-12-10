using Ta.Core.Agent;

namespace Ta.Platform.Overlay;

/// <summary>覆盖层里可直接在选区上使用的标注工具（snapkit M3a；文字 M3b）。</summary>
public enum AnnotationTool
{
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Mosaic,
    Text,
    Emoji,
}

/// <summary>写字的样子（U5）和马赛克力度。颜色是 #RRGGBB。</summary>
public sealed record TextStyle(string? Face, double Size, bool Bold, bool Plate, string Color, int Mosaic = 1);

/// <summary>
/// 覆盖层的标注会话（snapkit M3a）：当前工具、颜色、粗细，正在画的草稿，已提交的标注与撤销。
/// 纯逻辑，不碰 Win32，可完整单测。
///
/// 坐标全部是**选区内局部坐标**（覆盖层客户区像素，原点为选区左上角）。产出的
/// <see cref="AnnotationOperation"/> 与 Ta 现有的配方渲染器（TaAgentAnnotationRenderer）同一数据模型，
/// 宿主按“输出像素 / 客户区像素”缩放后即可直接渲染进最终图片（见 <see cref="AnnotationGeometry.Scale"/>）。
/// </summary>
public sealed class AnnotationSession
{
    /// <summary>对标微信的 6 色调色板：红、黄、绿、蓝、黑、白。</summary>
    public static readonly IReadOnlyList<AnnotationColor> Palette = new[]
    {
        new AnnotationColor(1, 59.0 / 255, 48.0 / 255),
        new AnnotationColor(1, 204.0 / 255, 0),
        new AnnotationColor(52.0 / 255, 199.0 / 255, 89.0 / 255),
        new AnnotationColor(0, 122.0 / 255, 1),
        new AnnotationColor(0.13, 0.13, 0.13),
        new AnnotationColor(1, 1, 1),
    };

    /// <summary>表情贴纸的可选 emoji（snapkit M3c）。</summary>
    public static readonly IReadOnlyList<string> EmojiPalette = new[]
    {
        "😀", "😂", "😍", "😭", "👍", "❤️", "✅", "❌",
    };


    private static readonly double[] LineWidths = { 2, 4, 6, 10, 16 };
    private static readonly double[] MosaicWidths = { 12, 20, 32, 56, 90, 140, 200 };
    private static readonly double[] StickerSizes = { 32, 48, 72 };

    /// <summary>马赛克四档力度：一格多大（像素），越大越看不清。</summary>
    public static readonly IReadOnlyList<double> MosaicBlocks = new double[] { 10, 20, 36, 64 };

    /// <summary>这个工具有几档粗细。</summary>
    public static int SizeCount(AnnotationTool? tool) => tool switch
    {
        AnnotationTool.Mosaic => MosaicWidths.Length,
        AnnotationTool.Emoji => StickerSizes.Length,
        _ => LineWidths.Length,
    };

    private int _sizeLevel = 1;
    private int _mosaicSizeLevel = 1;

    /// <summary>马赛克力度，<see cref="MosaicBlocks"/> 里的第几档。</summary>
    public int MosaicStrength { get; private set; } = 1;

    public void SelectMosaicStrength(int index) => MosaicStrength = Math.Clamp(index, 0, MosaicBlocks.Count - 1);

    /// <summary>小于此尺寸的矩形/椭圆、短于此长度的箭头视为误触，不提交。</summary>
    public const double MinShapeSize = 3;

    private List<AnnotationOperation> _operations = new();
    private readonly Stack<List<AnnotationOperation>> _history = new();
    private readonly Stack<List<AnnotationOperation>> _undone = new();
    private readonly List<AnnotationPoint> _draftPoints = new();
    private AnnotationPoint _draftStart;
    private AnnotationPoint _draftEnd;
    private AnnotationOperation? _moveOriginal;
    private int _nextId = 1;

    public AnnotationTool? ActiveTool { get; private set; }

    /// <summary>当前颜色是调色板里的第几个；自己挑的颜色为 -1。</summary>
    public int ColorIndex => Palette.ToList().FindIndex(c => c.ToHex() == Color.ToHex());

    public int SizeLevel
    {
        get => ActiveTool == AnnotationTool.Mosaic ? _mosaicSizeLevel : Math.Min(_sizeLevel, SizeCount(ActiveTool) - 1);
        private set
        {
            if (ActiveTool == AnnotationTool.Mosaic)
            {
                _mosaicSizeLevel = value;
            }
            else
            {
                _sizeLevel = value;
            }
        }
    }

    public AnnotationColor Color { get; private set; } = Palette[0];

    /// <summary>当前工具当前档位的线宽（马赛克为画笔宽度）。</summary>
    public double LineWidth => ActiveTool == AnnotationTool.Mosaic ? MosaicWidths[SizeLevel] : LineWidths[SizeLevel];

    /// <summary>文字工具当前的字号（像素）。</summary>
    public double FontSize { get; private set; } = 22;

    public const double MinFontSize = 10;
    public const double MaxFontSize = 160;

    /// <summary>文字工具当前的字体；null 是系统默认。</summary>
    public string? TextFace { get; private set; }

    public bool TextBold { get; private set; }

    /// <summary>字后面垫一块底色。</summary>
    public bool TextPlate { get; private set; }

    /// <summary>写字的样子，记下来下次截图接着用。</summary>
    public TextStyle Style
    {
        get => new(TextFace, FontSize, TextBold, TextPlate, Color.ToHex(), MosaicStrength);
        set
        {
            TextFace = value.Face;
            FontSize = Math.Clamp(value.Size, MinFontSize, MaxFontSize);
            TextBold = value.Bold;
            TextPlate = value.Plate;
            SelectMosaicStrength(value.Mosaic);
            if (AnnotationColor.TryParseHex(value.Color, out var color, out _))
            {
                Color = color;
            }
        }
    }

    public int EmojiIndex { get; private set; }

    public string Emoji => EmojiPalette[EmojiIndex];

    /// <summary>表情贴纸当前档位的边长（像素）。</summary>
    public double StickerSize => StickerSizes[SizeLevel];

    public void SelectEmoji(int index) => EmojiIndex = Math.Clamp(index, 0, EmojiPalette.Count - 1);

    /// <summary>以 (x, y) 为中心放一个当前选中的 emoji，并选中它（snapkit M3c）。</summary>
    public bool AddSticker(double x, double y)
    {
        if (IsDrafting || IsMoving)
        {
            return false;
        }

        PushHistory();
        _operations.Add(AnnotationOperation.CreateSticker(new AnnotationStickerOperation(
            $"s{_nextId++}", new AnnotationPoint(x, y), Emoji, StickerSize)));
        SelectedIndex = _operations.Count - 1;
        return true;
    }

    public bool IsDrafting { get; private set; }

    public IReadOnlyList<AnnotationOperation> Operations => _operations;

    public bool HasOperations => _operations.Count > 0;

    /// <summary>
    /// 是否有可撤销的步骤。撤销以快照为单位（snapkit M3b）：新增、移动、删除各算一步。
    /// </summary>
    public bool CanUndo => _history.Count > 0 && !IsDrafting && !IsMoving;

    /// <summary>当前选中的标注（可拖动、按 Delete 删除）；没有选中时为 null。</summary>
    public int? SelectedIndex { get; private set; }

    public AnnotationOperation? Selected => SelectedIndex is { } i ? _operations[i] : null;

    /// <summary>正在拖动选中的标注。</summary>
    public bool IsMoving { get; private set; }

    /// <summary>
    /// 命中测试：返回包含该点的最上层标注（后画的在上）；没有返回 null。
    /// 判定用外接矩形加上半个线宽和 4 像素的容差，细线也好点中。
    /// </summary>
    public int? HitTest(double x, double y)
    {
        for (var i = _operations.Count - 1; i >= 0; i--)
        {
            if (AnnotationGeometry.Hit(_operations[i], x, y, tolerance: 4))
            {
                return i;
            }
        }

        return null;
    }

    public void Select(int? index)
    {
        SelectedIndex = index is { } i && i >= 0 && i < _operations.Count ? i : null;
        if (ActiveTool == AnnotationTool.Text && Selected?.Text is { } text)
        {
            FollowStyle(text);
        }
    }

    /// <summary>开始拖动选中的标注。</summary>
    public bool BeginMove()
    {
        if (Selected is not { } selected || IsDrafting || IsMoving)
        {
            return false;
        }

        PushHistory();
        _moveOriginal = selected;
        IsMoving = true;
        return true;
    }

    /// <summary>拖动中：(dx, dy) 是相对拖动起点的累计位移。</summary>
    public void Move(double dx, double dy)
    {
        if (!IsMoving || SelectedIndex is not { } i || _moveOriginal is null)
        {
            return;
        }

        _operations[i] = AnnotationGeometry.Translate(_moveOriginal, dx, dy);
    }

    /// <summary>结束拖动。没有实际移动时不留撤销步骤。</summary>
    public void EndMove(double dx, double dy)
    {
        if (!IsMoving)
        {
            return;
        }

        Move(dx, dy);
        IsMoving = false;
        _moveOriginal = null;

        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)
        {
            _history.Pop();
        }
    }

    /// <summary>删除选中的标注。</summary>
    public bool DeleteSelected()
    {
        if (SelectedIndex is not { } i || IsDrafting || IsMoving)
        {
            return false;
        }

        PushHistory();
        _operations.RemoveAt(i);
        SelectedIndex = null;
        return true;
    }

    /// <summary>正在写的文字（还没落定）；没有时为 null。</summary>
    public AnnotationTextOperation? EditingText { get; private set; }

    /// <summary>正在改的是哪一个已有的文字；新写的为 null。</summary>
    public int? EditingIndex { get; private set; }

    /// <summary>在 (x, y) 开始写一段新文字（左上角；第一条基线在 y + 字号）。</summary>
    public void BeginText(double x, double y)
    {
        SelectedIndex = null;
        EditingIndex = null;
        EditingText = new AnnotationTextOperation(
            $"s{_nextId++}", new AnnotationPoint(x, y), string.Empty, Color, FontSize, TextFace, TextBold, TextPlate);
    }

    /// <summary>回去改一段写好的文字。工具、颜色、大小跟着切过去，方便接着调。</summary>
    public bool BeginEditText(int index)
    {
        if (index < 0 || index >= _operations.Count || _operations[index].Text is not { } text || IsDrafting || IsMoving)
        {
            return false;
        }

        SelectedIndex = null;
        EditingIndex = index;
        EditingText = text;
        ActiveTool = AnnotationTool.Text;
        FollowStyle(text);
        return true;
    }

    /// <summary>工具栏上显示这段文字的样子。</summary>
    private void FollowStyle(AnnotationTextOperation text)
    {
        Color = text.Color;
        FontSize = text.FontSize;
        TextFace = text.Font;
        TextBold = text.Bold;
        TextPlate = text.Plate;
    }

    public void UpdateText(string text)
    {
        if (EditingText is not null)
        {
            EditingText = EditingText with { Text = text };
        }
    }

    /// <summary>写完了。空的不留（把已有的删空就是删掉它）；真有变化才算一步撤销。</summary>
    public bool EndText()
    {
        if (EditingText is not { } editing)
        {
            return false;
        }

        var index = EditingIndex;
        EditingText = null;
        EditingIndex = null;

        var text = editing with { Text = editing.Text.TrimEnd() };
        if (text.Text.Length == 0)
        {
            if (index is { } emptied)
            {
                PushHistory();
                _operations.RemoveAt(emptied);
            }

            return index is not null;
        }

        if (index is { } i)
        {
            SelectedIndex = i;
            if (_operations[i].Text == text)
            {
                return false;
            }

            PushHistory();
            _operations[i] = AnnotationOperation.CreateText(text);
            return true;
        }

        PushHistory();
        _operations.Add(AnnotationOperation.CreateText(text));
        SelectedIndex = _operations.Count - 1;
        return true;
    }

    /// <summary>颜色或大小变了：正在写的、或选中的那段文字跟着变。</summary>
    private void RestyleText(Func<AnnotationTextOperation, AnnotationTextOperation> change)
    {
        if (EditingText is { } editing)
        {
            EditingText = change(editing);
            return;
        }

        if (ActiveTool != AnnotationTool.Text || IsMoving || SelectedIndex is not { } i || _operations[i].Text is not { } text)
        {
            return;
        }

        var changed = change(text);
        if (changed != text)
        {
            PushHistory();
            _operations[i] = AnnotationOperation.CreateText(changed);
        }
    }

    /// <summary>正在拉角上的圆点改文字大小。</summary>
    public bool IsScaling { get; private set; }

    public bool BeginScale()
    {
        if (Selected?.Text is null || !BeginMove())
        {
            return false;
        }

        IsScaling = true;
        return true;
    }

    /// <summary>右下角拉到 (x, y)：左上角不动，字跟着放大缩小。</summary>
    public void ScaleTo(double x, double y)
    {
        if (!IsScaling || SelectedIndex is not { } i || _moveOriginal?.Text is not { } text)
        {
            return;
        }

        var bounds = AnnotationGeometry.Bounds(_moveOriginal);
        var factor = ((x - bounds.X) * bounds.Width + (y - bounds.Y) * bounds.Height)
                     / (bounds.Width * bounds.Width + bounds.Height * bounds.Height);
        var size = Math.Clamp(Math.Round(text.FontSize * factor), MinFontSize, MaxFontSize);
        _operations[i] = AnnotationOperation.CreateText(text with { FontSize = size });
    }

    public void EndScale()
    {
        if (!IsScaling)
        {
            return;
        }

        IsScaling = false;
        IsMoving = false;
        if (ActiveTool == AnnotationTool.Text && Selected?.Text is { } scaled)
        {
            FollowStyle(scaled);
        }

        if (Selected?.Text == _moveOriginal?.Text)
        {
            _history.Pop();
        }

        _moveOriginal = null;
    }

    private void PushHistory()
    {
        _history.Push(new List<AnnotationOperation>(_operations));
        _undone.Clear();
    }

    /// <summary>加一个别处画好的标注（钉图标注窗口用）。</summary>
    public void Add(AnnotationOperation operation)
    {
        PushHistory();
        _operations.Add(operation);
        SelectedIndex = null;
    }

    /// <summary>点选工具；再点同一个工具取消选择（回到可调整选区的状态）。</summary>
    public void ToggleTool(AnnotationTool tool)
    {
        if (IsDrafting || IsMoving)
        {
            return;
        }

        ActiveTool = ActiveTool == tool ? null : tool;
    }

    public void SelectColor(int index) => SetColor(Palette[Math.Clamp(index, 0, Palette.Count - 1)]);

    public void SetColor(AnnotationColor color)
    {
        Color = color;
        RestyleText(text => text with { Color = color });
    }

    public void SelectSize(int level) => SizeLevel = Math.Clamp(level, 0, SizeCount(ActiveTool) - 1);

    public void SetTextSize(double size)
    {
        FontSize = Math.Clamp(size, MinFontSize, MaxFontSize);
        RestyleText(text => text with { FontSize = FontSize });
    }

    public void SetFont(string? face)
    {
        TextFace = face;
        RestyleText(text => text with { Font = face });
    }

    public void ToggleBold()
    {
        TextBold = !TextBold;
        RestyleText(text => text with { Bold = TextBold });
    }

    public void TogglePlate()
    {
        TextPlate = !TextPlate;
        RestyleText(text => text with { Plate = TextPlate });
    }

    /// <summary>开始画草稿。没有选中工具（或选的是文字、表情这类单击放置的工具）时返回 false。</summary>
    public bool Begin(double x, double y)
    {
        if (ActiveTool is null or AnnotationTool.Text or AnnotationTool.Emoji || IsDrafting || IsMoving)
        {
            return false;
        }

        IsDrafting = true;
        _draftStart = _draftEnd = new AnnotationPoint(x, y);
        _draftPoints.Clear();
        _draftPoints.Add(_draftStart);
        return true;
    }

    public void Extend(double x, double y)
    {
        if (!IsDrafting)
        {
            return;
        }

        var point = new AnnotationPoint(x, y);
        _draftEnd = point;

        if (ActiveTool is AnnotationTool.Pen or AnnotationTool.Mosaic)
        {
            // 与上一点几乎重合的点不加，避免慢速拖动时点数暴涨拖慢渲染。
            var last = _draftPoints[^1];
            if (Math.Abs(last.X - x) + Math.Abs(last.Y - y) >= 1.5)
            {
                _draftPoints.Add(point);
            }
        }
    }

    /// <summary>结束草稿。返回 true 表示提交了一个标注。</summary>
    public bool End(double x, double y)
    {
        if (!IsDrafting)
        {
            return false;
        }

        Extend(x, y);
        var operation = Draft();
        IsDrafting = false;
        _draftPoints.Clear();

        if (operation is null)
        {
            return false;
        }

        PushHistory();
        _operations.Add(operation);
        _nextId++;

        // 刚画好的标注自动选中，可以立即拖动调整位置（对标微信）。
        SelectedIndex = _operations.Count - 1;
        return true;
    }

    /// <summary>放弃正在画的草稿（例如右键、Esc）。</summary>
    public void CancelDraft()
    {
        IsDrafting = false;
        _draftPoints.Clear();
    }

    /// <summary>撤销上一步（新增、移动或删除）。没有可撤销的返回 false。</summary>
    public bool Undo()
    {
        if (!CanUndo)
        {
            return false;
        }

        _undone.Push(_operations);
        _operations = _history.Pop();
        SelectedIndex = null;
        return true;
    }

    public bool CanRedo => _undone.Count > 0 && !IsDrafting && !IsMoving;

    /// <summary>恢复刚撤销的一步。</summary>
    public bool Redo()
    {
        if (!CanRedo)
        {
            return false;
        }

        _history.Push(_operations);
        _operations = _undone.Pop();
        SelectedIndex = null;
        return true;
    }

    /// <summary>
    /// 当前草稿对应的标注；草稿太小（误触）时为 null。供实时预览与提交共用，保证两者一致。
    /// </summary>
    public AnnotationOperation? Draft()
    {
        if (!IsDrafting || ActiveTool is not { } tool)
        {
            return null;
        }

        var id = $"s{_nextId}";
        var color = Color;
        var width = LineWidth;

        switch (tool)
        {
            case AnnotationTool.Rectangle:
            case AnnotationTool.Ellipse:
                var rect = NormalizedRect(_draftStart, _draftEnd);
                if (rect.Width < MinShapeSize || rect.Height < MinShapeSize)
                {
                    return null;
                }

                var shape = new AnnotationRectOperation(id, rect, color, width, Dashed: false);
                return tool == AnnotationTool.Rectangle
                    ? AnnotationOperation.CreateRectangle(shape)
                    : AnnotationOperation.CreateEllipse(shape);

            case AnnotationTool.Arrow:
                var dx = _draftEnd.X - _draftStart.X;
                var dy = _draftEnd.Y - _draftStart.Y;
                if (Math.Sqrt(dx * dx + dy * dy) < MinShapeSize * 2)
                {
                    return null;
                }

                return AnnotationOperation.CreateArrow(
                    new AnnotationArrowOperation(id, _draftStart, _draftEnd, color, width, Dashed: false));

            case AnnotationTool.Pen:
                return AnnotationOperation.CreatePen(
                    new AnnotationStrokeOperation(id, _draftPoints.ToArray(), color, width, Dashed: false));

            case AnnotationTool.Mosaic:
                return AnnotationOperation.CreateMosaic(new AnnotationMosaicOperation(
                    id, AnnotationMosaicMode.Brush, Rect: null, _draftPoints.ToArray(), width, MosaicBlocks[MosaicStrength]));

            // 文字不走拖动草稿，见 BeginText。
            default:
                return null;
        }
    }

    private static AnnotationRect NormalizedRect(AnnotationPoint a, AnnotationPoint b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
}

/// <summary>标注坐标换算。</summary>
public static class AnnotationGeometry
{
    /// <summary>
    /// 把标注整体按 <paramref name="factor"/> 缩放（坐标、线宽、马赛克块大小一起缩放），
    /// 用于“覆盖层客户区像素 → 冻结帧/输出图像素”。factor 为 1 时原样返回。
    /// </summary>
    public static IReadOnlyList<AnnotationOperation> Scale(IReadOnlyList<AnnotationOperation> operations, double factor)
    {
        if (Math.Abs(factor - 1) < 1e-9)
        {
            return operations;
        }

        AnnotationPoint P(AnnotationPoint p) => new(p.X * factor, p.Y * factor);
        AnnotationRect R(AnnotationRect r) => new(r.X * factor, r.Y * factor, r.Width * factor, r.Height * factor);
        AnnotationPoint[] Ps(AnnotationPoint[] ps) => ps.Select(P).ToArray();

        return operations.Select(op => op.Type switch
        {
            AnnotationOperationType.Rectangle => AnnotationOperation.CreateRectangle(
                op.RectShape! with { Rect = R(op.RectShape!.Rect), LineWidth = op.RectShape.LineWidth * factor }),
            AnnotationOperationType.Ellipse => AnnotationOperation.CreateEllipse(
                op.RectShape! with { Rect = R(op.RectShape!.Rect), LineWidth = op.RectShape.LineWidth * factor }),
            AnnotationOperationType.Arrow => AnnotationOperation.CreateArrow(
                op.Arrow! with { Start = P(op.Arrow!.Start), End = P(op.Arrow.End), LineWidth = op.Arrow.LineWidth * factor }),
            AnnotationOperationType.Pen => AnnotationOperation.CreatePen(
                op.Stroke! with { Points = Ps(op.Stroke!.Points), LineWidth = op.Stroke.LineWidth * factor }),
            AnnotationOperationType.Highlighter => AnnotationOperation.CreateHighlighter(
                op.Stroke! with { Points = Ps(op.Stroke!.Points), LineWidth = op.Stroke.LineWidth * factor }),
            AnnotationOperationType.Mosaic => AnnotationOperation.CreateMosaic(op.Mosaic! with
            {
                Rect = op.Mosaic!.Rect is { } rect ? R(rect) : null,
                Points = op.Mosaic.Points is { } points ? Ps(points) : null,
                LineWidth = op.Mosaic.LineWidth * factor,
                Scale = op.Mosaic.Scale * factor,
            }),
            AnnotationOperationType.Text => AnnotationOperation.CreateText(
                op.Text! with { Origin = P(op.Text!.Origin), FontSize = op.Text.FontSize * factor }),
            AnnotationOperationType.Sticker => AnnotationOperation.CreateSticker(
                op.Sticker! with { Center = P(op.Sticker!.Center), Size = op.Sticker.Size * factor }),
            _ => op,
        }).ToList();
    }

    /// <summary>整体平移一个标注（snapkit M3b：拖动选中的标注）。</summary>
    public static AnnotationOperation Translate(AnnotationOperation op, double dx, double dy)
    {
        AnnotationPoint P(AnnotationPoint p) => new(p.X + dx, p.Y + dy);
        AnnotationRect R(AnnotationRect r) => r with { X = r.X + dx, Y = r.Y + dy };
        AnnotationPoint[] Ps(AnnotationPoint[] ps) => ps.Select(P).ToArray();

        return op.Type switch
        {
            AnnotationOperationType.Rectangle => AnnotationOperation.CreateRectangle(op.RectShape! with { Rect = R(op.RectShape!.Rect) }),
            AnnotationOperationType.Ellipse => AnnotationOperation.CreateEllipse(op.RectShape! with { Rect = R(op.RectShape!.Rect) }),
            AnnotationOperationType.Arrow => AnnotationOperation.CreateArrow(op.Arrow! with { Start = P(op.Arrow!.Start), End = P(op.Arrow.End) }),
            AnnotationOperationType.Pen => AnnotationOperation.CreatePen(op.Stroke! with { Points = Ps(op.Stroke!.Points) }),
            AnnotationOperationType.Highlighter => AnnotationOperation.CreateHighlighter(op.Stroke! with { Points = Ps(op.Stroke!.Points) }),
            AnnotationOperationType.Mosaic => AnnotationOperation.CreateMosaic(op.Mosaic! with
            {
                Rect = op.Mosaic!.Rect is { } rect ? R(rect) : null,
                Points = op.Mosaic.Points is { } points ? Ps(points) : null,
            }),
            AnnotationOperationType.Text => AnnotationOperation.CreateText(op.Text! with { Origin = P(op.Text!.Origin) }),
            AnnotationOperationType.Sticker => AnnotationOperation.CreateSticker(op.Sticker! with { Center = P(op.Sticker!.Center) }),
            _ => op,
        };
    }

    /// <summary>
    /// 标注的外接矩形（含线宽）。文字按真实字宽量（见 TextLayout）。
    /// </summary>
    public static AnnotationRect Bounds(AnnotationOperation op)
    {
        static AnnotationRect FromPoints(IEnumerable<AnnotationPoint> points, double pad)
        {
            var list = points.ToList();
            if (list.Count == 0)
            {
                return default;
            }

            var minX = list.Min(p => p.X) - pad;
            var minY = list.Min(p => p.Y) - pad;
            var maxX = list.Max(p => p.X) + pad;
            var maxY = list.Max(p => p.Y) + pad;
            return new AnnotationRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
        }

        static AnnotationRect Inflate(AnnotationRect r, double pad) =>
            new(r.X - pad, r.Y - pad, r.Width + pad * 2, r.Height + pad * 2);

        switch (op.Type)
        {
            case AnnotationOperationType.Rectangle:
            case AnnotationOperationType.Ellipse:
                return Inflate(op.RectShape!.Rect, op.RectShape.LineWidth / 2);

            case AnnotationOperationType.Arrow:
                return FromPoints(new[] { op.Arrow!.Start, op.Arrow.End }, op.Arrow.LineWidth * 2);

            case AnnotationOperationType.Pen:
            case AnnotationOperationType.Highlighter:
                return FromPoints(op.Stroke!.Points, op.Stroke.LineWidth / 2);

            case AnnotationOperationType.Mosaic:
                return op.Mosaic!.Rect ?? FromPoints(op.Mosaic.Points ?? Array.Empty<AnnotationPoint>(), op.Mosaic.LineWidth / 2);

            case AnnotationOperationType.Text:
            {
                var text = op.Text!;
                var lines = text.Text.Split('\n');
                var width = lines.Max(line => TextLayout.Offsets(line, TextFont.Of(text))[^1]);
                var height = lines.Length * text.FontSize * TextLayout.LineSpacing;
                return new AnnotationRect(text.Origin.X, text.Origin.Y, Math.Max(width, text.FontSize), height);
            }

            case AnnotationOperationType.Sticker:
            {
                var sticker = op.Sticker!;
                return new AnnotationRect(
                    sticker.Center.X - sticker.Size / 2, sticker.Center.Y - sticker.Size / 2, sticker.Size, sticker.Size);
            }

            default:
                return default;
        }
    }

    /// <summary>
    /// 命中测试。线状标注（箭头、画笔、马赛克）按到线段的距离判定，避免一笔长斜线的
    /// 外接矩形吞掉大片区域；矩形、椭圆、文字按外接矩形判定（点到内部也算选中）。
    /// </summary>
    public static bool Hit(AnnotationOperation op, double x, double y, double tolerance)
    {
        switch (op.Type)
        {
            case AnnotationOperationType.Arrow:
                return DistanceToSegment(op.Arrow!.Start, op.Arrow.End, x, y) <= op.Arrow.LineWidth * 1.5 + tolerance;

            case AnnotationOperationType.Pen:
            case AnnotationOperationType.Highlighter:
                return DistanceToPolyline(op.Stroke!.Points, x, y) <= op.Stroke.LineWidth / 2 + tolerance;

            case AnnotationOperationType.Crop:
                return false;

            case AnnotationOperationType.Mosaic when op.Mosaic!.Points is { } points:
                return DistanceToPolyline(points, x, y) <= op.Mosaic.LineWidth / 2 + tolerance;

            default:
                var b = Bounds(op);
                return x >= b.X - tolerance && x <= b.X + b.Width + tolerance
                       && y >= b.Y - tolerance && y <= b.Y + b.Height + tolerance;
        }
    }

    private static double DistanceToPolyline(AnnotationPoint[] points, double x, double y)
    {
        if (points.Length == 0)
        {
            return double.PositiveInfinity;
        }

        if (points.Length == 1)
        {
            return Math.Sqrt(Math.Pow(points[0].X - x, 2) + Math.Pow(points[0].Y - y, 2));
        }

        var best = double.PositiveInfinity;
        for (var i = 1; i < points.Length; i++)
        {
            best = Math.Min(best, DistanceToSegment(points[i - 1], points[i], x, y));
        }

        return best;
    }

    private static double DistanceToSegment(AnnotationPoint a, AnnotationPoint b, double x, double y)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / lengthSquared, 0, 1);
        var px = a.X + t * dx - x;
        var py = a.Y + t * dy - y;
        return Math.Sqrt(px * px + py * py);
    }
}
