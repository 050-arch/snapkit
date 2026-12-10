using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Core.LongCapture;

namespace Ta.LongSession;

/// <summary>会话完成结果。</summary>
public sealed record LongCaptureSessionResult(IReadOnlyList<RgbaBitmap> Images, int AcceptedFrames, int SkippedFrames);

/// <summary>
/// 长截图会话（snapkit 重写，对标微信）。
///
/// 默认由用户自己滚：每 0.1 秒截一次选区，和上一段接得上就拼到长图下面，预览实时变长；
/// 接不上（滚太快）就提示往回滚一点，基准还是上一段，滚回来自然接上。点“完成”直接出图。
/// “自动滚动”代替用户滚滚轮：滚一步、等画面停稳、拼上，再滚下一步，画面不再变化就是到底。
///
/// 上游的做法是一开始就自动滚（而且滚不动，见 <see cref="MouseWheelDriver"/>），完成后还要先过一个
/// “接缝复查”窗口；那套已经删掉，接缝改为逐像素校准，不需要人工修。
/// </summary>
public sealed class LongCaptureSessionController : IDisposable
{
    /// <summary>单张长图的最大高度，再长就分成几张。</summary>
    public const int MaximumImageHeight = 30_000;

    private const int TickMilliseconds = 100;

    /// <summary>滚动动画途中，位移超过选区高度的这么多才收一帧；停稳后不限。</summary>
    private const double MovingCommitFraction = 0.25;

    /// <summary>自动滚动每步的目标位移（占选区高度），留足重叠才接得上。</summary>
    private const double AutoStepFraction = 0.4;
    private const int MaximumNotches = 8;

    /// <summary>滚一步之后至少等这么久再看结果；每次没动静再多等一些，给网页加载留时间。</summary>
    private const double AutoSettleSeconds = 0.25;
    private const double AutoRetryExtraSeconds = 0.4;

    /// <summary>页面一直在动（视频、动画）时，最多等这么久。</summary>
    private const double AutoMaximumWaitSeconds = 3;

    /// <summary>连续这么多步没动静就是到底了。</summary>
    private const int BottomConfirmations = 3;

    /// <summary>自动滚动连续接不上几次就停，交还给用户。</summary>
    private const int MaximumAutoMisses = 3;

    private readonly object _lock = new();
    private readonly IScreenCapture _capture;
    private readonly IScrollStitchEngine _stitcher;
    private readonly IWheelDriver _wheel;
    private readonly ILongCaptureHud _hud;
    private readonly IClock _clock;
    private readonly ViewportMotionDetector _motion = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private CaptureSelection _selection;
    private int _displayId;
    private bool _active;
    private bool _disposed;

    private int _accepted;
    private int _skipped;
    private LongCaptureHint _hint;

    /// <summary>画面停稳后已经看过一次，再动之前不用重复匹配。</summary>
    private bool _stillFrameSeen;

    // 自动滚动
    private bool _auto;
    private bool _awaitingScroll;
    private bool _undoingScroll;
    private double _scrolledAt;
    private int _notches;
    private int _idleScrolls;
    private int _autoMisses;

    public LongCaptureSessionController(
        IScreenCapture capture,
        IScrollStitchEngine? stitcher = null,
        IWheelDriver? wheel = null,
        ILongCaptureHud? hud = null,
        IClock? clock = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _stitcher = stitcher ?? new BitmapStitchEngine();
        _wheel = wheel ?? new MouseWheelDriver();
        _hud = hud ?? new LongCaptureHud();
        _clock = clock ?? new StopwatchClock();
        _hud.ButtonPressed += OnHudButton;
    }

    public event Action<LongCaptureSessionResult>? Completed;

    public event Action? Cancelled;

    public event Action<string>? Failed;

    public void Start(CaptureSelection selection)
    {
        Begin(selection);
        var cts = new CancellationTokenSource();
        _cts = cts;
        _loop = Task.Run(() => LoopAsync(cts.Token));
    }

    /// <summary>初始化并显示控制条，不启动采集循环（测试自己调 <see cref="Tick"/>）。</summary>
    internal void Begin(CaptureSelection selection)
    {
        lock (_lock)
        {
            _stitcher.Reset();
            _motion.Reset();
            _selection = selection;
            _displayId = ResolveDisplayId(selection);
            _accepted = 0;
            _skipped = 0;
            _hint = LongCaptureHint.ScrollDown;
            _stillFrameSeen = false;
            _auto = false;
            _active = true;
        }

        _hud.Start(selection);
    }

    /// <summary>完成：停止采集，合成长图。</summary>
    public void Finish()
    {
        lock (_lock)
        {
            if (!_active || _accepted == 0)
            {
                return;
            }

            _active = false;
        }

        // 合成长图要一点时间，别卡在控制条的窗口线程上。
        Task.Run(() =>
        {
            Stop();
            LongCaptureSessionResult result;
            try
            {
                lock (_lock)
                {
                    result = new LongCaptureSessionResult(
                        _stitcher.MakeImages(MaximumImageHeight), _accepted, _skipped);
                    _stitcher.Reset();
                }
            }
            catch (Exception error)
            {
                Failed?.Invoke(error.Message);
                return;
            }

            Completed?.Invoke(result);
        });
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            _active = false;
        }

        Task.Run(() =>
        {
            Stop();
            Cancelled?.Invoke();
        });
    }

    public void ToggleAutoScroll()
    {
        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            if (_auto)
            {
                StopAuto(LongCaptureHint.Growing);
            }
            else
            {
                _auto = true;
                _awaitingScroll = false;
                _undoingScroll = false;
                _notches = 1;
                _idleScrolls = 0;
                _autoMisses = 0;
                _hint = LongCaptureHint.AutoScrolling;

                // 鼠标这时在按钮上；移到页面中间滚轮才滚得到它。只移这一次，之后不跟用户抢鼠标。
                _wheel.MoveCursorTo(_selection.GlobalRect);
            }

            PushHud(preview: false);
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Tick();
                await Task.Delay(TickMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                lock (_lock)
                {
                    if (!_active)
                    {
                        return;
                    }

                    _active = false;
                }

                _hud.Close();
                Failed?.Invoke(error.Message);
                return;
            }
        }
    }

    /// <summary>截一次选区并处理。</summary>
    internal void Tick()
    {
        var image = _capture.CropFrozen(
            _capture.CaptureDisplay(_displayId, _selection.BackingScaleFactor), _selection);
        var sample = image.ToGrayscale(BitmapStitchFrame.DefaultSampleWidth, BitmapStitchFrame.DefaultSampleHeight);

        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            var motion = _motion.Compare(sample);
            _motion.Commit(sample);
            var still = motion is { HasReference: true, IsStationary: true };
            if (!still)
            {
                _stillFrameSeen = false;
            }

            if (_accepted == 0)
            {
                _stitcher.Append(image);
                _accepted = 1;
                PushHud(preview: true);
                return;
            }

            if (_auto)
            {
                AutoTick(image, still);
            }
            else
            {
                ManualTick(image, still);
            }
        }
    }

    private void ManualTick(RgbaBitmap image, bool still)
    {
        if (still && _stillFrameSeen)
        {
            return;
        }

        _stillFrameSeen = still;

        var disposition = Append(image, still ? 0 : (int)(image.Height * MovingCommitFraction));
        switch (disposition)
        {
            case FrameDisposition.Appended:
                _hint = LongCaptureHint.Growing;
                break;

            case FrameDisposition.Duplicate:
                if (_hint == LongCaptureHint.LostTrack)
                {
                    _hint = LongCaptureHint.Growing;
                }

                break;

            // 滚动途中接不上很正常（可能正往回滚），停稳了还接不上才提示。
            case FrameDisposition.Rejected when still:
                _skipped++;
                _hint = LongCaptureHint.LostTrack;
                break;

            default:
                return;
        }

        PushHud(preview: disposition == FrameDisposition.Appended);
    }

    private void AutoTick(RgbaBitmap image, bool still)
    {
        if (!_wheel.IsCursorOver(_selection.GlobalRect))
        {
            _hint = LongCaptureHint.AutoWaitingForCursor;
            PushHud(preview: false);
            return;
        }

        _hint = LongCaptureHint.AutoScrolling;
        var now = _clock.Now();
        if (_awaitingScroll)
        {
            var waited = now - _scrolledAt;
            if (waited < AutoSettleSeconds + (_idleScrolls * AutoRetryExtraSeconds)
                || (!still && waited < AutoMaximumWaitSeconds))
            {
                return;
            }

            _awaitingScroll = false;
            var heightBefore = _stitcher.OutputPixelHeight;
            switch (Append(image, 0))
            {
                case FrameDisposition.Appended:
                    _idleScrolls = 0;
                    _autoMisses = 0;
                    _undoingScroll = false;
                    AdjustStep(_stitcher.OutputPixelHeight - heightBefore, image.Height);
                    PushHud(preview: true);
                    break;

                case FrameDisposition.Duplicate:
                    // 退回上一步之后画面本来就该和上一段一样，不算到底。
                    if (_undoingScroll)
                    {
                        _undoingScroll = false;
                    }
                    else if (++_idleScrolls >= BottomConfirmations)
                    {
                        StopAuto(LongCaptureHint.ReachedBottom);
                        PushHud(preview: false);
                        return;
                    }

                    break;

                case FrameDisposition.Rejected:
                    _skipped++;
                    if (++_autoMisses >= MaximumAutoMisses)
                    {
                        StopAuto(LongCaptureHint.LostTrack);
                        PushHud(preview: false);
                        return;
                    }

                    // 这一步滚多了没接上：滚回去，下次滚小一点。
                    _wheel.Scroll(-_notches);
                    _notches = Math.Max(1, _notches / 2);
                    _undoingScroll = true;
                    _awaitingScroll = true;
                    _scrolledAt = now;
                    return;
            }
        }

        _wheel.Scroll(_notches);
        _awaitingScroll = true;
        _scrolledAt = now;
        PushHud(preview: false);
    }

    /// <summary>按实际滚了多少像素调整下一步滚几格。</summary>
    private void AdjustStep(int scrolledPixels, int viewportHeight)
    {
        var pixelsPerNotch = Math.Max(1.0, scrolledPixels / (double)_notches);
        _notches = Math.Clamp((int)(viewportHeight * AutoStepFraction / pixelsPerNotch), 1, MaximumNotches);
    }

    private void StopAuto(LongCaptureHint hint)
    {
        _auto = false;
        _awaitingScroll = false;
        _stillFrameSeen = true;
        _hint = hint;
    }

    /// <summary>只往下接：往回滚时不动长图，滚回没截过的地方再继续。</summary>
    private FrameDisposition Append(RgbaBitmap image, int minimumShift)
    {
        var disposition = _stitcher.Append(image, ScrollConstraint.DownwardOnly, minimumShift);
        if (disposition == FrameDisposition.Appended)
        {
            _accepted++;
        }

        return disposition;
    }

    private void PushHud(bool preview) => _hud.Update(new LongCaptureHudState
    {
        Hint = _hint,
        IsAutoScrolling = _auto,
        PixelHeight = _stitcher.OutputPixelHeight,
        FinishEnabled = _accepted > 0,
        Preview = preview
            ? LongCapturePreviewWindow.Shrink(
                _stitcher.Strips, LongCapturePreviewWindow.ImageWidth, LongCapturePreviewWindow.ImageHeight)
            : null,
    });

    private void OnHudButton(HudButton button)
    {
        switch (button)
        {
            case HudButton.AutoScroll:
                ToggleAutoScroll();
                break;
            case HudButton.Cancel:
                Cancel();
                break;
            case HudButton.Finish:
                Finish();
                break;
        }
    }

    private void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        cts?.Cancel();
        _hud.Close();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 循环里的异常已经由 LoopAsync 上报。
        }

        cts?.Dispose();
    }

    /// <summary>选区中心所在的显示器。</summary>
    private int ResolveDisplayId(CaptureSelection selection)
    {
        var rect = selection.GlobalRect;
        var x = rect.X + (rect.Width / 2);
        var y = rect.Y + (rect.Height / 2);
        var display = _capture.Displays.FirstOrDefault(d =>
                x >= d.Frame.MinX && x < d.Frame.MaxX && y >= d.Frame.MinY && y < d.Frame.MaxY)
            ?? _capture.Displays.FirstOrDefault(d => d.IsPrimary);
        return display?.Id ?? 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_lock)
        {
            _active = false;
        }

        _hud.ButtonPressed -= OnHudButton;
        Stop();
        (_hud as IDisposable)?.Dispose();
    }
}
