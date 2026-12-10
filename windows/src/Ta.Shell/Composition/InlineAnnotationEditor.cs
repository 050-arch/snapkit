using Ta.Core.Agent;
using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Platform.Overlay;
using Ta.Shell.Contracts;
using Ta.Shell.Platform;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Ta.Shell.Composition;

/// <summary>
/// 交互式标注编辑器。对应 Mac 版 <c>InlineAnnotationController</c>
/// （AIScreenshotApp/Editor/InlineAnnotationController.swift:129-210）：
/// 框选结果弹到屏幕上原位标注，工具条提供颜色/线宽/撤销重做，
/// 动作按钮（复制/保存/钉图）通过 <c>actionHandler</c> 回交编排层。
///
/// 渲染不另起炉灶：编辑产物 = 一串 <see cref="AnnotationOperation"/>，
/// 最终位图由 <see cref="Ta.Annotation.TaAgentAnnotationRenderer"/> 产出 ——
/// 与 Agent 桥 <c>transform.image</c> 配方渲染是同一条像素管线（Mac 亦然）。
///
/// 支持工具：矩形、椭圆、箭头、画笔、荧光笔、文字、编号、马赛克、打码框、
/// 模糊、放大镜、橡皮、裁剪。快捷键：Ctrl+Z 撤销、Ctrl+Y 重做、
/// Enter 复制、Esc 关闭（返回 null 表示取消）。
/// </summary>
public sealed partial class InlineAnnotationEditor : IAnnotationEditor
{
    /// <summary>渲染器与 Agent 桥共用（同一条像素管线）。</summary>
    private static readonly Ta.Annotation.TaAgentAnnotationRenderer Renderer = new();

    /// <inheritdoc />
    public Task<AnnotationEditAction?> OpenAsync(
        RgbaBitmap image,
        CaptureSelection selection,
        Func<AnnotationEditAction, RgbaBitmap, bool> actionHandler,
        CancellationToken cancellationToken = default)
    {
        _ = selection; // 位置信息仅用于日志语义；编辑窗居中显示。
        _ = cancellationToken;

        using var form = new EditorForm(image, actionHandler);
        var dialogResult = form.ShowDialog();
        _ = dialogResult; // 结果以动作表达；Esc/关闭 = null（取消）。
        return Task.FromResult(form.CommittedAction);
    }

    /// <summary>RgbaBitmap（RGBA 字节序）→ GDI+ 位图（BGRA 字节序）。</summary>
    internal static Drawing.Bitmap ToBitmap(RgbaBitmap bitmap)
    {
        var result = new Drawing.Bitmap(bitmap.Width, bitmap.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
        var target = result.LockBits(
            new Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height),
            Drawing.Imaging.ImageLockMode.WriteOnly,
            Drawing.Imaging.PixelFormat.Format32bppArgb);

        try
        {
            var source = bitmap.Pixels;
            var stride = target.Stride;
            unsafe
            {
                var basePointer = (byte*)target.Scan0;
                for (var y = 0; y < bitmap.Height; y++)
                {
                    var sourceIndex = y * bitmap.Stride;
                    var targetIndex = y * stride;
                    for (var x = 0; x < bitmap.Width; x++)
                    {
                        // RGBA 字节序 → BGRA 字节序。
                        basePointer[targetIndex] = source[sourceIndex + 2];
                        basePointer[targetIndex + 1] = source[sourceIndex + 1];
                        basePointer[targetIndex + 2] = source[sourceIndex];
                        basePointer[targetIndex + 3] = source[sourceIndex + 3];
                        sourceIndex += 4;
                        targetIndex += 4;
                    }
                }
            }
        }
        finally
        {
            result.UnlockBits(target);
        }

        return result;
    }

    // ═══════════════════════════════════════════════════════════════════
    // 编辑窗体
    // ═══════════════════════════════════════════════════════════════════

    internal sealed partial class EditorForm : WinForms.Form
    {
        private readonly RgbaBitmap _source;
        private readonly Func<AnnotationEditAction, RgbaBitmap, bool> _actionHandler;

        /// <summary>画好的标注、撤销重做，以及写字（与截图用同一套）。</summary>
        private readonly AnnotationSession _session = new();

        private int _numberNext = 1;

        private EditorTool _tool = EditorTool.Rectangle;

        // 拖拽草稿（图像像素坐标）。
        private AnnotationPoint? _dragStart;
        private AnnotationPoint? _dragCurrent;
        private List<AnnotationPoint> _dragStroke = new();

        private readonly WinForms.Panel _canvasPanel;
        private readonly WinForms.PictureBox _canvas;
        private readonly WinForms.Panel _toolbar;
        private Drawing.Bitmap? _displayImage;

        /// <summary>提交的动作；null 表示用户取消。</summary>
        public AnnotationEditAction? CommittedAction { get; private set; }

        public EditorForm(RgbaBitmap image, Func<AnnotationEditAction, RgbaBitmap, bool> actionHandler)
        {
            _source = image;
            _actionHandler = actionHandler;

            Text = "标注 · snapkit";
            StartPosition = WinForms.FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            TopMost = true; // 钉图在最前面，标注窗口不能被它挡住
            KeyPreview = true;
            BackColor = ToolbarColor;
            ShowIcon = false;
            Font = new Drawing.Font("Microsoft YaHei UI", 9f);

            // 窗口尺寸：图像 1:1（上限 85% 屏幕区域，超出出滚动条）。
            var screen = Screen.FromPoint(Cursor.Position).Bounds;
            var chromeWidth = 24;
            var chromeHeight = ToolbarHeight + 24;
            var clientWidth = Math.Min(image.Width, (int)(screen.Width * 0.85)) + chromeWidth;
            var clientHeight = Math.Min(image.Height, (int)(screen.Height * 0.80)) + chromeHeight;
            ClientSize = new Drawing.Size(clientWidth, clientHeight);
            MinimumSize = new Drawing.Size(760, 460);

            // 工具条。
            _toolbar = new WinForms.Panel
            {
                Dock = WinForms.DockStyle.Top,
                Height = ToolbarHeight,
                BackColor = ToolbarColor,
            };

            // 画布。
            _canvasPanel = new WinForms.Panel
            {
                Dock = WinForms.DockStyle.Fill,
                AutoScroll = true,
                BackColor = CanvasColor,
            };

            _canvas = new WinForms.PictureBox
            {
                SizeMode = WinForms.PictureBoxSizeMode.AutoSize,
                Location = new Drawing.Point(0, 0),
                BackColor = CanvasColor,
            };
            _canvas.MouseDown += OnCanvasMouseDown;
            _canvas.MouseMove += OnCanvasMouseMove;
            _canvas.MouseUp += OnCanvasMouseUp;
            _canvas.Paint += OnCanvasPaint;
            _canvasPanel.Controls.Add(_canvas);

            Controls.Add(_canvasPanel);
            Controls.Add(_toolbar);
            SetUpToolbar();
            SetUpText();

            KeyDown += OnFormKeyDown;
            Shown += (_, _) =>
            {
                RenderToDisplay();
                Activate();
            };
            SelectTool(EditorTool.Rectangle);
        }

        // ── 鼠标交互 ─────────────────────────────────────────────────

        private AnnotationPoint ImagePointOf(WinForms.MouseEventArgs e)
        {
            // PictureBox 跟着滚动条一起移动，鼠标位置加上裁剪的起点就是原图上的位置。
            var shown = Kept;
            return new AnnotationPoint(e.X + shown.X, e.Y + shown.Y);
        }

        private void OnCanvasMouseDown(object? sender, WinForms.MouseEventArgs e)
        {
            if (e.Button != WinForms.MouseButtons.Left || _displayImage is null)
            {
                return;
            }

            var point = ImagePointOf(e);

            if (_tool == EditorTool.Eraser)
            {
                EraseAt(point);
                return;
            }

            if (_tool == EditorTool.Text)
            {
                TextMouseDown(point);
                return;
            }

            if (_tool == EditorTool.Emoji)
            {
                EmojiMouseDown(point);
                return;
            }

            if (_tool == EditorTool.Number)
            {
                AppendOperation(AnnotationOperation.CreateNumber(new AnnotationNumberOperation(
                    NewId(), point, _numberNext++, _session.Color, Diameter: Math.Max(28, _session.LineWidth * 4))));
                return;
            }

            _dragStart = point;
            _dragCurrent = point;
            _dragStroke = new List<AnnotationPoint> { point };
        }

        private void OnCanvasMouseMove(object? sender, WinForms.MouseEventArgs e)
        {
            if (_tool == EditorTool.Text)
            {
                TextMouseMove(ImagePointOf(e));
                return;
            }

            if (_tool == EditorTool.Emoji)
            {
                EmojiMouseMove(ImagePointOf(e));
                return;
            }

            if (_dragStart is null || e.Button != WinForms.MouseButtons.Left)
            {
                return;
            }

            var point = ImagePointOf(e);
            _dragCurrent = point;

            if (_tool is EditorTool.Pen or EditorTool.Highlighter or EditorTool.MosaicBrush)
            {
                _dragStroke.Add(point);
            }

            _canvas.Invalidate();
        }

        private void OnCanvasMouseUp(object? sender, WinForms.MouseEventArgs e)
        {
            if (_tool == EditorTool.Text && e.Button == WinForms.MouseButtons.Left)
            {
                TextMouseUp(ImagePointOf(e));
                return;
            }

            if (_tool == EditorTool.Emoji)
            {
                EmojiMouseUp(ImagePointOf(e));
                return;
            }

            if (_dragStart is null)
            {
                return;
            }

            var start = _dragStart.Value;
            var end = ImagePointOf(e);
            _dragStart = null;
            _dragCurrent = null;

            var rect = NormalizeRect(start, end);
            var tiny = Math.Abs(end.X - start.X) < 3 && Math.Abs(end.Y - start.Y) < 3;

            switch (_tool)
            {
                case EditorTool.Rectangle when !tiny:
                    AppendOperation(AnnotationOperation.CreateRectangle(new AnnotationRectOperation(
                        NewId(), rect, _session.Color, _session.LineWidth, Dashed: false)));
                    break;

                case EditorTool.Ellipse when !tiny:
                    AppendOperation(AnnotationOperation.CreateEllipse(new AnnotationRectOperation(
                        NewId(), rect, _session.Color, _session.LineWidth, Dashed: false)));
                    break;

                case EditorTool.Arrow when !tiny:
                    AppendOperation(AnnotationOperation.CreateArrow(new AnnotationArrowOperation(
                        NewId(), start, end, _session.Color, _session.LineWidth, Dashed: false)));
                    break;

                case EditorTool.Pen when _dragStroke.Count > 1:
                    AppendOperation(AnnotationOperation.CreatePen(new AnnotationStrokeOperation(
                        NewId(), _dragStroke.ToArray(), _session.Color, _session.LineWidth, Dashed: false)));
                    break;

                case EditorTool.Highlighter when _dragStroke.Count > 1:
                    // 荧光笔半透明：叠加当前色的 35% alpha（Mac 的 AnnotationColor.Highlighter 同式）。
                    AppendOperation(AnnotationOperation.CreateHighlighter(new AnnotationStrokeOperation(
                        NewId(), _dragStroke.ToArray(),
                        new AnnotationColor(_session.Color.Red, _session.Color.Green, _session.Color.Blue, 0.35),
                        Math.Max(12, _session.LineWidth * 2.5), Dashed: false)));
                    break;

                case EditorTool.Mosaic when !tiny:
                    AppendOperation(AnnotationOperation.CreateMosaic(new AnnotationMosaicOperation(
                        NewId(), AnnotationMosaicMode.Rect, rect, null, 0, MosaicBlock)));
                    break;

                case EditorTool.MosaicBrush when _dragStroke.Count > 0:
                    AppendOperation(AnnotationOperation.CreateMosaic(new AnnotationMosaicOperation(
                        NewId(), AnnotationMosaicMode.Brush, null,
                        _dragStroke.ToArray(), _session.LineWidth, MosaicBlock)));
                    break;

                case EditorTool.Blur when !tiny:
                    AppendOperation(AnnotationOperation.CreateBlur(new AnnotationBlurOperation(
                        NewId(), rect, Radius: 10)));
                    break;

                case EditorTool.Magnify when !tiny:
                    AppendOperation(AnnotationOperation.CreateMagnify(new AnnotationMagnifyOperation(
                        NewId(), rect, Factor: 2)));
                    break;

                case EditorTool.Crop when !tiny:
                    Crop(rect);
                    break;
            }

            _dragStroke = new List<AnnotationPoint>();
            _canvas.Invalidate();
        }

        private void OnCanvasPaint(object? sender, WinForms.PaintEventArgs e)
        {
            e.Graphics.TranslateTransform(-Kept.X, -Kept.Y);
            PaintText(e.Graphics);
            PaintEmoji(e.Graphics);
            if (_dragStart is null || _dragCurrent is null || _displayImage is null)
            {
                return;
            }

            var start = _dragStart.Value;
            var end = _dragCurrent.Value;
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb((int)(_session.Color.Red * 255), (int)(_session.Color.Green * 255), (int)(_session.Color.Blue * 255)), (float)_session.LineWidth);

            var rect = new Drawing.Rectangle(
                (int)Math.Min(start.X, end.X), (int)Math.Min(start.Y, end.Y),
                (int)Math.Abs(end.X - start.X), (int)Math.Abs(end.Y - start.Y));

            switch (_tool)
            {
                case EditorTool.Rectangle:
                    e.Graphics.DrawRectangle(pen, rect);
                    break;
                case EditorTool.Crop:
                    using (var shade = new Drawing.SolidBrush(Drawing.Color.FromArgb(110, 0, 0, 0)))
                    using (var region = new Drawing.Region(Kept))
                    using (var edge = new Drawing.Pen(TextView.FrameColor, 1))
                    {
                        region.Exclude(rect);
                        e.Graphics.FillRegion(shade, region);
                        e.Graphics.DrawRectangle(edge, rect);
                    }

                    break;
                case EditorTool.Ellipse:
                    e.Graphics.DrawEllipse(pen, rect);
                    break;
                case EditorTool.Arrow:
                    e.Graphics.DrawLine(pen, (int)start.X, (int)start.Y, (int)end.X, (int)end.Y);
                    DrawArrowHead(e.Graphics, pen, start, end);
                    break;
                case EditorTool.Mosaic or EditorTool.MosaicBrush:
                    DrawMosaicDraft(e.Graphics, rect);
                    break;
                case EditorTool.Pen or EditorTool.Highlighter
                    when _dragStroke.Count > 1:
                    pen.Width = _tool == EditorTool.Highlighter
                        ? (float)Math.Max(12, _session.LineWidth * 2)
                        : (float)_session.LineWidth;
                    pen.StartCap = pen.EndCap = Drawing.Drawing2D.LineCap.Round;
                    e.Graphics.DrawLines(pen, _dragStroke
                        .Select(p => new Drawing.PointF((float)p.X, (float)p.Y))
                        .ToArray());
                    break;
            }
        }

        private static void DrawArrowHead(Drawing.Graphics graphics, Drawing.Pen pen, AnnotationPoint start, AnnotationPoint end)
        {
            var angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
            var length = Math.Max(10, pen.Width * 2.4);
            var left = (end.X - length * Math.Cos(angle - Math.PI / 6), end.Y - length * Math.Sin(angle - Math.PI / 6));
            var right = (end.X - length * Math.Cos(angle + Math.PI / 6), end.Y - length * Math.Sin(angle + Math.PI / 6));
            graphics.DrawLines(pen, new[]
            {
                new Drawing.PointF((float)left.Item1, (float)left.Item2),
                new Drawing.PointF((float)end.X, (float)end.Y),
                new Drawing.PointF((float)right.Item1, (float)right.Item2),
            });
        }

        // ── 橡皮 ─────────────────────────────────────────────────────

        private void EraseAt(AnnotationPoint point)
        {
            const double hitRadius = 12;

            for (var index = _session.Operations.Count - 1; index >= 0; index--)
            {
                if (!OperationHits(_session.Operations[index], point, hitRadius))
                {
                    continue;
                }

                _session.Select(index);
                _session.DeleteSelected();
                RenderToDisplay();
                return;
            }
        }

        private static bool OperationHits(AnnotationOperation operation, AnnotationPoint point, double radius)
        {
            bool InRect(AnnotationRect rect) =>
                point.X >= rect.X - radius && point.X <= rect.X + rect.Width + radius &&
                point.Y >= rect.Y - radius && point.Y <= rect.Y + rect.Height + radius;

            return operation switch
            {
                _ when operation.RectShape is { } shape => InRect(shape.Rect),
                _ when operation.Arrow is { } arrow => DistanceToSegment(point, arrow.Start, arrow.End) <= radius + arrow.LineWidth / 2,
                _ when operation.Stroke is { } stroke => stroke.Points.Length > 0 &&
                    stroke.Points.Any(p => Distance(point, p) <= radius + stroke.LineWidth / 2),
                _ when operation.Text is not null || operation.Sticker is not null => InRect(AnnotationGeometry.Bounds(operation)),
                _ when operation.Number is { } number => Distance(point, number.Center) <= number.Diameter / 2 + radius,
                _ when operation.Mosaic is not null => AnnotationGeometry.Hit(operation, point.X, point.Y, radius),
                _ when operation.Blur is { } blur => InRect(blur.Rect),
                _ when operation.Magnify is { } magnify => InRect(magnify.Rect),
                _ => false,
            };
        }

        private static double Distance(AnnotationPoint a, AnnotationPoint b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double DistanceToSegment(AnnotationPoint point, AnnotationPoint start, AnnotationPoint end)
        {
            var vx = end.X - start.X;
            var vy = end.Y - start.Y;
            var lengthSquared = vx * vx + vy * vy;
            if (lengthSquared < 1e-9)
            {
                return Distance(point, start);
            }

            var t = Math.Clamp(((point.X - start.X) * vx + (point.Y - start.Y) * vy) / lengthSquared, 0, 1);
            return Distance(point, new AnnotationPoint(start.X + t * vx, start.Y + t * vy));
        }

        // ── 撤销 / 重做 / 提交 ───────────────────────────────────────

        private void AppendOperation(AnnotationOperation? operation)
        {
            if (operation is not null)
            {
                _session.Add(operation);
            }

            RenderToDisplay();
        }

        private void Undo()
        {
            _session.Undo();
            RenderToDisplay();
        }

        private void Redo()
        {
            _session.Redo();
            RenderToDisplay();
        }

        private void Commit(AnnotationEditAction action)
        {
            FinishText();

            // 交给编排层（复制/保存/钉图各自走共享后端），成功才关窗。
            // 保存会弹另存为，先让开，别挡住它。
            TopMost = false;
            var done = _actionHandler(action, RenderCurrent());
            TopMost = true;
            if (done)
            {
                CommittedAction = action;
                Close();
            }
        }

        private void OnFormKeyDown(object? sender, WinForms.KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case WinForms.Keys.Escape:
                    CommittedAction = null;
                    Close();
                    break;
                case WinForms.Keys.Enter:
                    Commit(AnnotationEditAction.Copy);
                    break;
                case WinForms.Keys.Delete when _session.DeleteSelected():
                    RenderToDisplay();
                    e.Handled = true;
                    break;
                case WinForms.Keys.Z when e.Control && e.Shift:
                    Redo();
                    e.Handled = true;
                    break;
                case WinForms.Keys.Z when e.Control:
                    Undo();
                    e.Handled = true;
                    break;
                case WinForms.Keys.Y when e.Control:
                    Redo();
                    e.Handled = true;
                    break;
            }
        }

        // ── 渲染 ─────────────────────────────────────────────────────

        /// <summary>
        /// 裁剪后留下的是原图的哪一块。裁剪也是一步操作（撤销重做都管得到），
        /// 标注一律按原图的位置存，裁剪只是最后取哪一块，所以怎么裁标注都不会错位。
        /// </summary>
        private Drawing.Rectangle Kept => _session.Operations.LastOrDefault(op => op.Crop is not null)?.Crop is { } crop
            ? new Drawing.Rectangle((int)crop.Rect.X, (int)crop.Rect.Y, (int)crop.Rect.Width, (int)crop.Rect.Height)
            : new Drawing.Rectangle(0, 0, _source.Width, _source.Height);

        private void Crop(AnnotationRect rect)
        {
            var kept = Drawing.Rectangle.Intersect(Kept, Drawing.Rectangle.FromLTRB(
                (int)Math.Floor(rect.X), (int)Math.Floor(rect.Y),
                (int)Math.Ceiling(rect.X + rect.Width), (int)Math.Ceiling(rect.Y + rect.Height)));
            if (kept.Width > 0 && kept.Height > 0)
            {
                AppendOperation(AnnotationOperation.CreateCrop(new AnnotationCropOperation(
                    new AnnotationRect(kept.X, kept.Y, kept.Width, kept.Height))));
            }
        }

        private RgbaBitmap CropToShown(RgbaBitmap full)
        {
            var shown = Kept;
            return shown.Width == full.Width && shown.Height == full.Height
                ? full
                : full.Crop(shown.X, shown.Y, shown.Width, shown.Height);
        }

        private RgbaBitmap RenderCurrent() => CropToShown(Renderer.Render(_source, null, _session.Operations));

        private void RenderToDisplay()
        {
            // 正在写、正在拖的那段文字不进底图，由 PaintText 单独画。
            var rendered = Renderer.Render(_source, null,
                _session.Operations.Where((_, i) => i != LiveIndex).ToList());
            _rendered = rendered;
            var newImage = ToBitmap(CropToShown(rendered));
            var old = _displayImage;
            _displayImage = newImage;
            _canvas.Image = newImage;
            old?.Dispose();
            CenterCanvas();
            _tools.Invalidate();
            _canvas.Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _displayImage?.Dispose();
                DisposeText();
            }

            base.Dispose(disposing);
        }

        private static AnnotationRect NormalizeRect(AnnotationPoint a, AnnotationPoint b) => new(
            Math.Min(a.X, b.X),
            Math.Min(a.Y, b.Y),
            Math.Abs(b.X - a.X),
            Math.Abs(b.Y - a.Y));

        private static string NewId() => Guid.NewGuid().ToString("D").ToLowerInvariant();
    }

    /// <summary>编辑工具。对应 Mac 版 inline 工具集的子集命名。</summary>
    internal enum EditorTool
    {
        Rectangle,
        Ellipse,
        Arrow,
        Pen,
        Highlighter,
        Text,
        Emoji,
        Number,
        Mosaic,
        MosaicBrush,
        Blur,
        Magnify,
        Eraser,
        Crop,
    }
}
