using Ta.Core.Agent;
using Ta.Core.Imaging;

namespace Ta.Annotation;

/// <summary>
/// Agent 连续标注会话（snapkit M5）：多次 apply 的配方**累积**到同一张图上，支持 undo / redo。
///
/// 上游 Windows 移植的 bug：会话只记下每次的配方，渲染时却只画**最后一个**配方 ——
/// 先打码再加箭头，打码就没了（Ta Windows v0.1.0 已知缺陷第一条，处理敏感截图时会泄露信息）。
///
/// 这里按 Mac 版 TaAgentAnnotationSession 的设计累积：
/// <list type="bullet">
///   <item>每次 apply 先用 <see cref="AnnotationRecipe.Validate"/> 带上已有元素 ID 校验（重复 ID 报错、
///     eraser 只能擦已有元素）；</item>
///   <item>普通操作追加到元素列表；eraser 从列表里移除目标元素；crop 替换当前裁剪框；</item>
///   <item>每次渲染都用原图 + 全部元素重画，马赛克/模糊始终取原图像素，不会被后续操作冲掉。</item>
/// </list>
/// 坐标约定与配方渲染器一致：有裁剪时元素坐标相对裁剪后的画布。后一个配方带新的 crop 时以新的为准。
/// </summary>
public sealed class AnnotationRecipeSession
{
    private readonly RgbaBitmap _baseImage;
    private readonly TaAgentAnnotationRenderer _renderer = new();
    private readonly Stack<State> _undo = new();
    private readonly Stack<State> _redo = new();
    private readonly object _gate = new();
    private State _current = State.Empty;

    public AnnotationRecipeSession(RgbaBitmap baseImage)
    {
        _baseImage = baseImage ?? throw new ArgumentNullException(nameof(baseImage));
    }

    /// <summary>一次渲染的结果。</summary>
    public sealed record Result(RgbaBitmap Image, int ElementCount, bool CanUndo, bool CanRedo);

    /// <summary>当前累积的元素（不含 crop 与 eraser）。</summary>
    public IReadOnlyList<AnnotationOperation> Elements
    {
        get
        {
            lock (_gate)
            {
                return _current.Elements;
            }
        }
    }

    /// <summary>应用一个配方。校验失败时抛 <see cref="AnnotationRecipeValidationError"/>，会话状态不变。</summary>
    public Result Apply(AnnotationRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        lock (_gate)
        {
            var existing = _current.Elements
                .Select(e => e.ElementId)
                .OfType<string>()
                .ToHashSet();
            recipe.Validate(existing);

            var elements = _current.Elements.ToList();
            var crop = _current.Crop;

            foreach (var operation in recipe.Operations)
            {
                switch (operation.Type)
                {
                    case AnnotationOperationType.Crop:
                        crop = operation.Crop!.Rect;
                        break;

                    case AnnotationOperationType.Eraser:
                        var targets = operation.Eraser!.TargetIds.ToHashSet();
                        elements.RemoveAll(e => e.ElementId is { } id && targets.Contains(id));
                        break;

                    default:
                        elements.Add(operation);
                        break;
                }
            }

            _undo.Push(_current);
            _redo.Clear();
            _current = new State(elements, crop);
            return Render();
        }
    }

    public Result Undo()
    {
        lock (_gate)
        {
            if (_undo.Count > 0)
            {
                _redo.Push(_current);
                _current = _undo.Pop();
            }

            return Render();
        }
    }

    public Result Redo()
    {
        lock (_gate)
        {
            if (_redo.Count > 0)
            {
                _undo.Push(_current);
                _current = _redo.Pop();
            }

            return Render();
        }
    }

    private Result Render()
    {
        RgbaBitmap image;
        if (_current.Elements.Count == 0 && _current.Crop is null)
        {
            // 没有任何标注：返回原图拷贝（调用方可能会改写或释放结果）。
            image = new RgbaBitmap(_baseImage.Width, _baseImage.Height);
            Array.Copy(_baseImage.Pixels, image.Pixels, image.Pixels.Length);
        }
        else
        {
            image = _renderer.Render(_baseImage, _current.Crop, _current.Elements);
        }

        return new Result(image, _current.Elements.Count, _undo.Count > 0, _redo.Count > 0);
    }

    private sealed record State(IReadOnlyList<AnnotationOperation> Elements, AnnotationRect? Crop)
    {
        public static State Empty { get; } = new(Array.Empty<AnnotationOperation>(), null);
    }
}
