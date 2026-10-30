using Ta.Core.Agent;

namespace Ta.Platform.Overlay;

/// <summary>覆盖层里可直接在选区上使用的标注工具（snapkit M3a）。</summary>
public enum AnnotationTool
{
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Mosaic,
}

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

    /// <summary>三档粗细（小/中/大）。</summary>
    public const int SizeLevels = 3;

    private static readonly double[] LineWidths = { 2, 4, 6 };
    private static readonly double[] MosaicWidths = { 12, 20, 32 };

    /// <summary>马赛克块大小（像素）。</summary>
    public const double MosaicBlockSize = 10;

    /// <summary>小于此尺寸的矩形/椭圆、短于此长度的箭头视为误触，不提交。</summary>
    public const double MinShapeSize = 3;

    private readonly List<AnnotationOperation> _operations = new();
    private readonly List<AnnotationPoint> _draftPoints = new();
    private AnnotationPoint _draftStart;
    private AnnotationPoint _draftEnd;
    private int _nextId = 1;

    public AnnotationTool? ActiveTool { get; private set; }

    public int ColorIndex { get; private set; }

    public int SizeLevel { get; private set; } = 1;

    public AnnotationColor Color => Palette[ColorIndex];

    /// <summary>当前工具当前档位的线宽（马赛克为画笔宽度）。</summary>
    public double LineWidth => ActiveTool == AnnotationTool.Mosaic ? MosaicWidths[SizeLevel] : LineWidths[SizeLevel];

    public bool IsDrafting { get; private set; }

    public IReadOnlyList<AnnotationOperation> Operations => _operations;

    public bool HasOperations => _operations.Count > 0;

    /// <summary>点选工具；再点同一个工具取消选择（回到可调整选区的状态）。</summary>
    public void ToggleTool(AnnotationTool tool)
    {
        if (IsDrafting)
        {
            return;
        }

        ActiveTool = ActiveTool == tool ? null : tool;
    }

    public void SelectColor(int index) => ColorIndex = Math.Clamp(index, 0, Palette.Count - 1);

    public void SelectSize(int level) => SizeLevel = Math.Clamp(level, 0, SizeLevels - 1);

    /// <summary>开始画草稿。没有选中工具时返回 false。</summary>
    public bool Begin(double x, double y)
    {
        if (ActiveTool is null || IsDrafting)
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

        _operations.Add(operation);
        _nextId++;
        return true;
    }

    /// <summary>放弃正在画的草稿（例如右键、Esc）。</summary>
    public void CancelDraft()
    {
        IsDrafting = false;
        _draftPoints.Clear();
    }

    /// <summary>撤销最后一个标注。没有可撤销的返回 false。</summary>
    public bool Undo()
    {
        if (IsDrafting || _operations.Count == 0)
        {
            return false;
        }

        _operations.RemoveAt(_operations.Count - 1);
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
                    id, AnnotationMosaicMode.Brush, Rect: null, _draftPoints.ToArray(), width, MosaicBlockSize));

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
            _ => op,
        }).ToList();
    }
}
