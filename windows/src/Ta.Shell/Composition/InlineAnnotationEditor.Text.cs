using Ta.Core.Agent;
using Ta.Core.Imaging;
using Ta.Platform.Overlay;
using Ta.Shell.Platform;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Ta.Shell.Composition;

public sealed partial class InlineAnnotationEditor
{
    /// <summary>
    /// 钉图标注窗口里的写字，和截图时一样：直接写在图上，点一下能再改，能拖、能拉大小。
    /// 看不见的 <see cref="TextInputBox"/> 收键盘和输入法，字由出图的渲染器画。
    /// </summary>
    internal sealed partial class EditorForm
    {
        private readonly WinForms.Timer _caretTimer = new() { Interval = TextView.CaretBlinkMs };
        private readonly WinForms.ToolTip _tip = new() { ShowAlways = true };
        private Surface _bar = null!;
        private Surface _menuView = null!;
        private OptionsBarLayout _barLayout = null!;
        private OptionsMenu? _menu;
        private OptionsPart? _hoverPart;
        private int _hoverColor = -1;
        private int _hoverSize = -1;

        private TextInputBox? _input;
        private RgbaBitmap? _rendered;
        private LiveText? _live;
        private long _caretSince;
        private int? _selectAnchor;
        private AnnotationPoint _moveStart;

        /// <summary>正在写或正在拖的是哪一个标注。</summary>
        private int? LiveIndex =>
            _session.EditingText is not null ? _session.EditingIndex
            : _session.IsMoving ? _session.SelectedIndex
            : null;

        private void SetUpText()
        {
            if (PlatformSelectionOverlay.LoadTextStyle() is { } style)
            {
                _session.Style = style;
            }

            _bar = new Surface { BackColor = _toolbar.BackColor, Visible = false };
            _bar.Paint += (_, e) =>
            {
                e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.TranslateTransform(-_bar.Left, -_bar.Top);

                // 它画的提示文字在条外面，会被裁掉；提示另用系统的（见 HoverBar）。
                ToolbarPainter.DrawOptions(e.Graphics, _barLayout, _session, _hoverSize, _hoverColor, _hoverPart, _menu?.Part);
            };
            _bar.MouseMove += (_, e) => HoverBar(e.X + _bar.Left, e.Y + _bar.Top);
            _bar.MouseLeave += (_, _) => HoverBar(-1, -1);
            _bar.MouseDown += (_, e) => ClickBar(e.X + _bar.Left, e.Y + _bar.Top);
            _toolbar.Controls.Add(_bar);

            _menuView = new Surface { Visible = false, BackColor = BackColor };
            _menuView.Paint += (_, e) =>
            {
                e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.TranslateTransform(-_menuView.Left, -_menuView.Top);
                _menu?.Draw(e.Graphics, _session);
            };
            _menuView.MouseMove += (_, e) =>
            {
                if (_menu is { } menu && menu.Hover != (menu.Hover = menu.HitTest(e.X + _menuView.Left, e.Y + _menuView.Top)))
                {
                    _menuView.Invalidate();
                }
            };
            _menuView.MouseWheel += (_, e) =>
            {
                _menu?.Scroll(e.Delta > 0 ? -2 : 2);
                _menuView.Invalidate();
            };
            _menuView.MouseDown += (_, e) =>
            {
                if (_menu is { } menu && menu.HitTest(e.X + _menuView.Left, e.Y + _menuView.Top) is >= 0 and var choice)
                {
                    menu.Apply(choice, _session);
                    CloseMenu();
                    ShowNewStyle();
                }
            };
            Controls.Add(_menuView);
            _menuView.BringToFront();

            _caretTimer.Tick += (_, _) => _canvas.Invalidate();

            // 点了工具条上别的按钮、标题栏：先把字收好。
            Activated += (_, _) => FinishText();
            FormClosing += (_, _) =>
            {
                FinishText();
                PlatformSelectionOverlay.SaveTextStyle(_session.Style);
            };
        }

        /// <summary>写字时点图、点写字条都不抢键盘，能接着写。</summary>
        protected override void WndProc(ref WinForms.Message m)
        {
            const int wmMouseActivate = 0x0021;
            if (m.Msg == wmMouseActivate && _input is { IsForeground: true })
            {
                var at = WinForms.Cursor.Position;
                bool Over(WinForms.Control control) =>
                    control.Visible && control.RectangleToScreen(control.ClientRectangle).Contains(at);

                if (Over(_bar) || Over(_menuView) || Over(_canvasPanel))
                {
                    m.Result = 3; // MA_NOACTIVATE
                    return;
                }
            }

            base.WndProc(ref m);
        }

        // ── 第二行的选项 ───────────────────────────────────────────────────

        private void HoverBar(int x, int y)
        {
            var part = _barLayout.HitPart(x, y);
            var color = _barLayout.HitColor(x, y);
            var size = _barLayout.HitSize(x, y);
            if (part == _hoverPart && color == _hoverColor && size == _hoverSize)
            {
                return;
            }

            _tip.SetToolTip(_bar, part is { } p ? ToolbarPainter.TipOf(p)
                : _session.ActiveTool == AnnotationTool.Mosaic && color >= 0 ? ToolbarPainter.MosaicTips[color]
                : null);
            (_hoverPart, _hoverColor, _hoverSize) = (part, color, size);
            _bar.Invalidate();
        }

        private void ClickBar(int x, int y)
        {
            var open = _menu?.Part;
            CloseMenu();
            switch (_barLayout.HitPart(x, y))
            {
                case OptionsPart.Smaller:
                    _session.SetTextSize(_session.FontSize - 2);
                    break;
                case OptionsPart.Larger:
                    _session.SetTextSize(_session.FontSize + 2);
                    break;
                case OptionsPart.Bold:
                    _session.ToggleBold();
                    break;
                case OptionsPart.Plate:
                    _session.TogglePlate();
                    break;
                case { } part when part != open:
                    _menu = OptionsMenu.Open(part, _barLayout, _session, ClientSize.Width, ClientSize.Height);
                    _menuView.Bounds = new Drawing.Rectangle(
                        _menu.Bounds.Left, _menu.Bounds.Top, _menu.Bounds.Width + 1, _menu.Bounds.Height + 1);
                    _menuView.Visible = true;
                    _menuView.BringToFront();
                    _menuView.Invalidate();
                    break;
                case null when _barLayout.HitColor(x, y) is >= 0 and var color:
                    switch (_session.ActiveTool)
                    {
                        case AnnotationTool.Mosaic:
                            _session.SelectMosaicStrength(color);
                            break;
                        case AnnotationTool.Emoji:
                            _session.SelectEmoji(color);
                            break;
                        default:
                            _session.SelectColor(color);
                            break;
                    }

                    break;
                case null when _barLayout.HitSize(x, y) is >= 0 and var size:
                    _session.SelectSize(size);
                    break;
            }

            ShowNewStyle();
        }

        private void CloseMenu()
        {
            _menu = null;
            _menuView.Visible = false;
            _bar.Invalidate();
        }

        /// <summary>字体、字号、颜色变了：图上跟着变。</summary>
        private void ShowNewStyle()
        {
            RenderToDisplay();
            OnTextChanged();
            _bar.Invalidate();
        }

        // ── 鼠标 ─────────────────────────────────────────────────────

        private void TextMouseDown(AnnotationPoint point)
        {
            if (_menu is not null)
            {
                CloseMenu();
                return;
            }

            if (_input is not null)
            {
                if (ViewNow() is { } view && view.Bounds.Contains((float)point.X, (float)point.Y))
                {
                    var at = ViewNow(withComposition: false)!.Value.IndexAt(point.X, point.Y);
                    _input.Select(at, at);
                    _selectAnchor = at;
                    return;
                }

                // 点空白处只是收尾，不再冒出一个新的；圆点和别的字照常能点。
                var wasEmpty = string.IsNullOrWhiteSpace(_input.Text);
                FinishText();
                if (!wasEmpty && !TextView.OnScaleHandle(_session, point.X, point.Y) && HitText(point) is null)
                {
                    return;
                }
            }

            _moveStart = point;
            if (TextView.OnScaleHandle(_session, point.X, point.Y) && _session.BeginScale())
            {
                RenderToDisplay();
                return;
            }

            if (HitText(point) is { } hit)
            {
                _session.Select(hit);
                _session.BeginMove();
                _bar.Invalidate();
                RenderToDisplay();
                return;
            }

            var shown = Kept;
            var (x, y) = TextView.StartAt(point.X - shown.X, point.Y - shown.Y, shown.Width, shown.Height, _session.FontSize);
            _session.BeginText(x + shown.X, y + shown.Y);
            OpenInput();
        }

        private void TextMouseMove(AnnotationPoint point)
        {
            if (_selectAnchor is { } anchor && ViewNow(withComposition: false) is { } view)
            {
                _input!.Select(anchor, view.IndexAt(point.X, point.Y));
            }
            else if (_session.IsScaling)
            {
                _session.ScaleTo(point.X - TextView.FramePad, point.Y - TextView.FramePad);
                _canvas.Invalidate();
            }
            else if (_session.IsMoving)
            {
                _session.Move(point.X - _moveStart.X, point.Y - _moveStart.Y);
                _canvas.Invalidate();
            }
            else if (_input is null)
            {
                _canvas.Cursor = TextView.OnScaleHandle(_session, point.X, point.Y) ? WinForms.Cursors.SizeNWSE
                    : HitText(point) is not null ? WinForms.Cursors.SizeAll
                    : WinForms.Cursors.IBeam;
            }
        }

        private void TextMouseUp(AnnotationPoint point)
        {
            _selectAnchor = null;
            if (_session.IsScaling)
            {
                _session.EndScale();
                _bar.Invalidate();
                RenderToDisplay();
            }
            else if (_session.IsMoving)
            {
                // 点一下（手抖两三个像素不算拖）= 改它。
                var dx = point.X - _moveStart.X;
                var dy = point.Y - _moveStart.Y;
                var clicked = Math.Abs(dx) <= 3 && Math.Abs(dy) <= 3;
                _session.EndMove(clicked ? 0 : dx, clicked ? 0 : dy);
                if (clicked && _session.SelectedIndex is { } index && _session.BeginEditText(index))
                {
                    OpenInput();
                    var at = ViewNow()!.Value.IndexAt(point.X, point.Y);
                    _input!.Select(at, at);
                }

                RenderToDisplay();
            }
        }

        private int? HitText(AnnotationPoint point) =>
            _session.HitTest(point.X, point.Y) is { } i && _session.Operations[i].Text is not null ? i : null;

        // ── 写 ───────────────────────────────────────────────────────

        private TextView? ViewNow(bool withComposition = true) =>
            TextView.Of(_input, _session.EditingText, Kept.Right, withComposition);

        /// <summary>图上的位置在屏幕的哪里。</summary>
        private Drawing.Point OnScreen(double x, double y) =>
            _canvas.PointToScreen(new Drawing.Point((int)x - Kept.X, (int)y - Kept.Y));

        private void OpenInput()
        {
            var text = _session.EditingText!;
            var at = OnScreen(text.Origin.X, text.Origin.Y);
            _input = new TextInputBox(Handle, at.X, at.Y, (int)Math.Round(text.FontSize), text.Text);
            _input.Changed += OnTextChanged;
            _input.Done += () =>
            {
                // 开着小菜单时 Esc 只关菜单。
                if (_menu is not null)
                {
                    CloseMenu();
                    return;
                }

                FinishText();
            };
            _canvas.Cursor = WinForms.Cursors.IBeam;
            _caretTimer.Start();
            _bar.Invalidate();
            OnTextChanged();
        }

        private void OnTextChanged()
        {
            if (_input is not { IsOpen: true } box)
            {
                return;
            }

            _session.UpdateText(box.Text);
            _caretSince = Environment.TickCount64;
            var caret = ViewNow()!.Value.InputAt;
            var at = OnScreen(caret.X, caret.Y);
            box.PlaceCaretAt(at.X, at.Y);
            _canvas.Invalidate();
        }

        /// <summary>写完：字留在图上（空的就算了），保持选中，可以接着拖。</summary>
        private void FinishText()
        {
            if (_input is not { } box)
            {
                return;
            }

            if (ViewNow(withComposition: false) is { } view)
            {
                _session.UpdateText(view.Joined);
            }

            _input = null;
            _selectAnchor = null;
            _caretTimer.Stop();
            CloseMenu();
            box.Dispose();
            _session.EndText();
            RenderToDisplay();
        }

        private void PaintText(Drawing.Graphics g)
        {
            if (_tool != EditorTool.Text || _rendered is null)
            {
                return;
            }

            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (ViewNow() is { } view)
            {
                if (view.Text.Length > 0)
                {
                    DrawLive(g, AnnotationOperation.CreateText(_session.EditingText! with { Text = view.Joined }));
                }

                view.DrawMarks(g, _caretSince);
                view.DrawFrame(g);
                return;
            }

            if (_session.Selected is not { Text: not null } selected)
            {
                return;
            }

            if (_session.IsMoving)
            {
                DrawLive(g, selected);
            }

            var b = AnnotationGeometry.Bounds(selected);
            using var pen = new Drawing.Pen(TextView.FrameColor, 1) { DashStyle = Drawing.Drawing2D.DashStyle.Dash };
            g.DrawRectangle(pen, (float)b.X - TextView.FramePad, (float)b.Y - TextView.FramePad,
                (float)b.Width + TextView.FramePad * 2, (float)b.Height + TextView.FramePad * 2);
            var handle = TextView.ScaleHandle(_session)!.Value;
            using var dot = new Drawing.SolidBrush(TextView.FrameColor);
            g.FillEllipse(dot, handle.X - 5, handle.Y - 5, 10, 10);
            g.DrawEllipse(Drawing.Pens.White, handle.X - 5, handle.Y - 5, 10, 10);
        }

        private void DrawLive(Drawing.Graphics g, AnnotationOperation op)
        {
            if (_live?.Op != op || _liveUnder != _rendered)
            {
                _live?.Image.Dispose();
                _live = LiveText.Render(PlatformSelectionOverlay.RenderAnnotations, _rendered!, 1, [], op);
                _liveUnder = _rendered;
            }

            if (_live is { } live)
            {
                g.DrawImage(live.Image, live.At);
            }
        }

        // ── 表情 ─────────────────────────────────────────────────────

        private bool OnEmoji(AnnotationPoint point, out int index)
        {
            index = _session.HitTest(point.X, point.Y) ?? -1;
            return index >= 0 && _session.Operations[index].Sticker is not null;
        }

        /// <summary>点在表情上是拖它，点别处是贴一个新的（贴完不松手也能接着拖）。</summary>
        private void EmojiMouseDown(AnnotationPoint point)
        {
            _moveStart = point;
            if (OnEmoji(point, out var hit))
            {
                _session.Select(hit);
                _session.BeginMove();
            }
            else
            {
                _session.AddSticker(point.X, point.Y);
                _session.BeginMove();
            }

            RenderToDisplay();
        }

        private void EmojiMouseMove(AnnotationPoint point)
        {
            if (_session.IsMoving)
            {
                _session.Move(point.X - _moveStart.X, point.Y - _moveStart.Y);
                _canvas.Invalidate();
            }
            else
            {
                _canvas.Cursor = OnEmoji(point, out _) ? WinForms.Cursors.SizeAll : WinForms.Cursors.Cross;
            }
        }

        private void EmojiMouseUp(AnnotationPoint point)
        {
            if (_session.IsMoving)
            {
                _session.EndMove(point.X - _moveStart.X, point.Y - _moveStart.Y);
                RenderToDisplay();
            }
        }

        private void PaintEmoji(Drawing.Graphics g)
        {
            if (_tool != EditorTool.Emoji || _session.Selected is not { Sticker: { } sticker } selected)
            {
                return;
            }

            var b = AnnotationGeometry.Bounds(selected);
            var size = (int)Math.Round(sticker.Size);
            if (_session.IsMoving && ToolbarPainter.EmojiImage(sticker.Emoji, size) is { } image)
            {
                g.DrawImage(image, (float)b.X, (float)b.Y, size, size);
            }

            using var pen = new Drawing.Pen(TextView.FrameColor, 1) { DashStyle = Drawing.Drawing2D.DashStyle.Dash };
            g.DrawRectangle(pen, (float)b.X - 3, (float)b.Y - 3, (float)b.Width + 6, (float)b.Height + 6);
        }

        // ── 马赛克预览 ───────────────────────────────────────────────

        private Drawing.Bitmap? _mosaicImage;
        private Drawing.TextureBrush? _mosaicBrush;
        private int _mosaicKey;

        private double MosaicBlock => AnnotationSession.MosaicBlocks[_session.MosaicStrength];

        /// <summary>整张图打好码当画笔的纹理，拖的时候看到的就是画完的样子。换力度后重做。</summary>
        private Drawing.TextureBrush MosaicBrush()
        {
            var key = _session.MosaicStrength;
            if (_mosaicBrush is null || _mosaicKey != key)
            {
                _mosaicBrush?.Dispose();
                _mosaicImage?.Dispose();
                _mosaicImage = ToBitmap(Renderer.Render(_source, null,
                [
                    AnnotationOperation.CreateMosaic(new AnnotationMosaicOperation("preview", AnnotationMosaicMode.Rect,
                        new AnnotationRect(0, 0, _rendered!.Width, _rendered.Height), null, 0, MosaicBlock)),
                ]));
                _mosaicBrush = new Drawing.TextureBrush(_mosaicImage, Drawing.Drawing2D.WrapMode.Clamp);
                _mosaicKey = key;
            }

            return _mosaicBrush;
        }

        private void DrawMosaicDraft(Drawing.Graphics g, Drawing.Rectangle rect)
        {
            var brush = MosaicBrush();
            if (_tool == EditorTool.Mosaic)
            {
                g.FillRectangle(brush, rect);
                using var edge = new Drawing.Pen(TextView.FrameColor, 1);
                g.DrawRectangle(edge, rect);
                return;
            }

            var points = _dragStroke.Select(p => new Drawing.PointF((float)p.X, (float)p.Y)).ToArray();
            var width = (float)_session.LineWidth;
            if (points.Length == 1)
            {
                g.FillEllipse(brush, points[0].X - width / 2, points[0].Y - width / 2, width, width);
                return;
            }

            using var pen = new Drawing.Pen(brush, width)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
                LineJoin = Drawing.Drawing2D.LineJoin.Round,
            };
            g.DrawLines(pen, points);
        }

        /// <summary>实时文字是画在哪张底图上的；底图换了要重画。</summary>
        private RgbaBitmap? _liveUnder;

        private void DisposeText()
        {
            _input?.Dispose();
            _input = null;
            _mosaicBrush?.Dispose();
            _mosaicImage?.Dispose();
            _caretTimer.Dispose();
            _tip.Dispose();
            _live?.Image.Dispose();
            _live = null;
        }

        /// <summary>自己画的一块，点了不抢键盘。</summary>
        private sealed class Surface : WinForms.Control
        {
            public Surface()
            {
                SetStyle(WinForms.ControlStyles.UserPaint | WinForms.ControlStyles.AllPaintingInWmPaint
                    | WinForms.ControlStyles.OptimizedDoubleBuffer, true);
                SetStyle(WinForms.ControlStyles.Selectable | WinForms.ControlStyles.StandardDoubleClick, false);
            }
        }
    }
}
