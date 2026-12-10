using Ta.Core.Agent;
using Ta.Platform;
using Ta.Platform.Overlay;
using Ta.Shell.Contracts;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Ta.Shell.Composition;

public sealed partial class InlineAnnotationEditor
{
    /// <summary>标注窗口的工具栏：和截图时同一套图标和画法。第一行是工具，第二行是当前工具的选项。</summary>
    internal sealed partial class EditorForm
    {
        private const int ToolbarTop = 8;
        private const int UndoButton = 100;
        private const int RedoButton = 101;
        private const int SaveButton = 102;
        private const int PinButton = 103;
        private const int CancelButton = 104;
        private const int DoneButton = 105;

        private static readonly int ToolbarHeight =
            ToolbarTop * 2 + ToolbarLayout.Height + OptionsBarLayout.Margin + OptionsBarLayout.Height;

        private static readonly Drawing.Color ToolbarColor = Drawing.Color.FromArgb(240, 240, 242);
        private static readonly Drawing.Color CanvasColor = Drawing.Color.FromArgb(222, 222, 226);

        /// <summary>按钮的动作是 <see cref="EditorTool"/>，或上面那几个编号。</summary>
        private static readonly ToolbarItem[] Items =
        {
            new(ToolbarIcon.Rectangle, "矩形", (int)EditorTool.Rectangle),
            new(ToolbarIcon.Ellipse, "椭圆", (int)EditorTool.Ellipse),
            new(ToolbarIcon.Arrow, "箭头", (int)EditorTool.Arrow),
            new(ToolbarIcon.Pen, "画笔", (int)EditorTool.Pen),
            new(ToolbarIcon.Highlighter, "荧光笔", (int)EditorTool.Highlighter),
            new(ToolbarIcon.Mosaic, "马赛克", (int)EditorTool.MosaicBrush),
            new(ToolbarIcon.MosaicBox, "打码框（拉一个框打码）", (int)EditorTool.Mosaic),
            new(ToolbarIcon.Blur, "模糊", (int)EditorTool.Blur),
            new(ToolbarIcon.Text, "文字", (int)EditorTool.Text),
            new(ToolbarIcon.Emoji, "表情", (int)EditorTool.Emoji),
            new(ToolbarIcon.Number, "编号", (int)EditorTool.Number),
            new(ToolbarIcon.Magnify, "放大镜", (int)EditorTool.Magnify),

            new(ToolbarIcon.Eraser, "橡皮（点一下擦掉一个）", (int)EditorTool.Eraser, StartsGroup: true),
            new(ToolbarIcon.Crop, "裁剪", (int)EditorTool.Crop),

            new(ToolbarIcon.Undo, "撤销（Ctrl+Z）", UndoButton, StartsGroup: true),
            new(ToolbarIcon.Redo, "重做（Ctrl+Y）", RedoButton),
            new(ToolbarIcon.Save, "保存", SaveButton),
            new(ToolbarIcon.Pin, "钉在屏幕上", PinButton),

            new(ToolbarIcon.Cancel, "不改了（Esc）", CancelButton, StartsGroup: true),
            new(ToolbarIcon.Done, "完成并复制（Enter）", DoneButton),
        };

        /// <summary>按钮在 <see cref="_tools"/> 里的位置。</summary>
        private static readonly ToolbarLayout ToolsLayout = LayOutTools();

        private readonly Surface _tools = new();
        private int _hoverButton = -1;

        private static ToolbarLayout LayOutTools()
        {
            // 排在左上角，再整体挪到 (0, 0)。
            var at = new PixelRect(0, -ToolbarLayout.Margin, 0, -ToolbarLayout.Margin);
            var layout = ToolbarLayout.Compute(Items, at, 9999, 9999);
            var dx = layout.Bounds.Left;
            PixelRect Shift(PixelRect r) => new(r.Left - dx, r.Top, r.Right - dx, r.Bottom);
            return new ToolbarLayout(
                Shift(layout.Bounds), layout.Buttons.Select(Shift).ToList(),
                layout.SeparatorXs.Select(x => x - dx).ToList(), IsAbove: false);
        }

        private void SetUpToolbar()
        {
            _tools.BackColor = ToolbarColor;
            _tools.Size = new Drawing.Size(ToolsLayout.Bounds.Width + 1, ToolsLayout.Bounds.Height + 1);
            _tools.Paint += (_, e) =>
            {
                e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                ToolbarPainter.DrawButtons(e.Graphics, ToolsLayout, Items, _hoverButton,
                    item => item.Action == (int)_tool,
                    item => item.Action switch
                    {
                        UndoButton => _session.CanUndo,
                        RedoButton => _session.CanRedo,
                        _ => true,
                    });
            };
            _tools.MouseMove += (_, e) => HoverButton(ToolsLayout.HitTest(e.X, e.Y));
            _tools.MouseLeave += (_, _) => HoverButton(-1);
            _tools.MouseDown += (_, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left && ToolsLayout.HitTest(e.X, e.Y) is >= 0 and var hit)
                {
                    ClickButton(Items[hit].Action);
                }
            };
            _toolbar.Controls.Add(_tools);
            _toolbar.Resize += (_, _) => LayOutToolbar();
            _canvasPanel.Resize += (_, _) => CenterCanvas();
        }

        private void HoverButton(int index)
        {
            if (index == _hoverButton)
            {
                return;
            }

            _hoverButton = index;
            _tip.SetToolTip(_tools, index >= 0 ? Items[index].Tooltip : null);
            _tools.Invalidate();
        }

        private void ClickButton(int action)
        {
            FinishText();
            switch (action)
            {
                case UndoButton:
                    Undo();
                    break;
                case RedoButton:
                    Redo();
                    break;
                case SaveButton:
                    Commit(AnnotationEditAction.Save);
                    break;
                case PinButton:
                    Commit(AnnotationEditAction.Pin);
                    break;
                case DoneButton:
                    Commit(AnnotationEditAction.Copy);
                    break;
                case CancelButton:
                    Close();
                    break;
                default:
                    SelectTool((EditorTool)action);
                    break;
            }
        }

        private void SelectTool(EditorTool tool)
        {
            _tool = tool;
            FinishText();

            // 颜色、粗细、写字的样子都放在 _session 里，按最接近的截图工具算。
            AnnotationTool? wanted = tool switch
            {
                EditorTool.Rectangle => AnnotationTool.Rectangle,
                EditorTool.Ellipse => AnnotationTool.Ellipse,
                EditorTool.Arrow => AnnotationTool.Arrow,
                EditorTool.Pen or EditorTool.Highlighter or EditorTool.Number => AnnotationTool.Pen,
                EditorTool.Text => AnnotationTool.Text,
                EditorTool.Emoji => AnnotationTool.Emoji,
                EditorTool.Mosaic or EditorTool.MosaicBrush => AnnotationTool.Mosaic,
                _ => null,
            };
            if (_session.ActiveTool != wanted && (wanted ?? _session.ActiveTool) is { } toggled)
            {
                _session.ToggleTool(toggled);
            }

            _session.Select(null);
            LayOutToolbar();
            _tools.Invalidate();
            _canvas.Cursor = tool switch
            {
                EditorTool.Text => WinForms.Cursors.IBeam,
                EditorTool.Eraser => WinForms.Cursors.Hand,
                _ => WinForms.Cursors.Cross,
            };
            _canvas.Invalidate();
        }

        /// <summary>工具居中；选项跟在选中的工具下面。</summary>
        private void LayOutToolbar()
        {
            CloseMenu();
            var width = _toolbar.ClientSize.Width;
            _tools.Location = new Drawing.Point(Math.Max(4, (width - _tools.Width) / 2), ToolbarTop);

            if (_session.ActiveTool is not { } tool)
            {
                _bar.Visible = false;
                return;
            }

            PixelRect Place(PixelRect r) =>
                new(r.Left + _tools.Left, r.Top + _tools.Top, r.Right + _tools.Left, r.Bottom + _tools.Top);

            var button = Array.FindIndex(Items, item => item.Action == (int)_tool);
            _barLayout = OptionsBarLayout.Compute(
                ToolsLayout with { Bounds = Place(ToolsLayout.Bounds) }, Place(ToolsLayout.Buttons[button]),
                tool switch
                {
                    AnnotationTool.Mosaic => AnnotationSession.MosaicBlocks.Count,
                    AnnotationTool.Emoji => AnnotationSession.EmojiPalette.Count,
                    _ => AnnotationSession.Palette.Count,
                },
                width, 9999, tool);

            // 拉方框打码没有粗细可选。
            if (_tool == EditorTool.Mosaic)
            {
                var old = _barLayout.Bounds;
                var gone = _barLayout.Colors[0].Left - old.Left - OptionsBarLayout.Padding;
                _barLayout = _barLayout with
                {
                    Bounds = new PixelRect(old.Left, old.Top, old.Right - gone, old.Bottom),
                    Sizes = [],
                    Colors = _barLayout.Colors.Select(r => new PixelRect(r.Left - gone, r.Top, r.Right - gone, r.Bottom)).ToList(),
                };
            }

            var b = _barLayout.Bounds;
            _bar.Bounds = new Drawing.Rectangle(b.Left, b.Top, b.Width + 1, b.Height + 1);
            _bar.Visible = true;
            _bar.Invalidate();
        }

        /// <summary>图比窗口小就放中间。</summary>
        private void CenterCanvas()
        {
            var room = _canvasPanel.ClientSize;
            var at = new Drawing.Point(
                _canvas.Width < room.Width ? (room.Width - _canvas.Width) / 2 : _canvasPanel.AutoScrollPosition.X,
                _canvas.Height < room.Height ? (room.Height - _canvas.Height) / 2 : _canvasPanel.AutoScrollPosition.Y);
            if (_canvas.Location != at)
            {
                _canvas.Location = at;
            }
        }
    }
}
