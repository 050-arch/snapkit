using Ta.Core.Capture;

namespace Ta.Recording;

/// <summary>一次录屏会话的结局。</summary>
public sealed record RecordingSessionOutcome
{
    private RecordingSessionOutcome(bool cancelled, RecordingResult? result, string? failure)
    {
        WasCancelled = cancelled;
        Result = result;
        FailureMessage = failure;
    }

    public bool WasCancelled { get; }

    public RecordingResult? Result { get; }

    public string? FailureMessage { get; }

    public static RecordingSessionOutcome Cancelled() => new(true, null, null);

    public static RecordingSessionOutcome Failed(string message) => new(false, null, message);

    public static RecordingSessionOutcome Completed(RecordingResult result) => new(false, result, null);
}

/// <summary>
/// 录屏会话（snapkit V2）：引擎 + 控制条 + 区域边框。
///
/// 用户在控制条上点「完成」/「取消」，或再按一次截图快捷键（<see cref="RequestFinish"/>）结束。
/// 同一时间只有一个会话（<see cref="IsActive"/>）。
/// </summary>
public sealed class RecordingSession
{
    private readonly object _sync = new();
    private TaskCompletionSource<bool>? _finish; // true = 完成保存，false = 取消

    /// <summary>是否正在录。</summary>
    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                return _finish is not null;
            }
        }
    }

    /// <summary>结束并保存（快捷键再按一次）。没有在录时什么也不做。</summary>
    public void RequestFinish()
    {
        lock (_sync)
        {
            _finish?.TrySetResult(true);
        }
    }

    public async Task<RecordingSessionOutcome> RunAsync(
        CaptureSelection selection,
        RecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_finish is not null)
            {
                return RecordingSessionOutcome.Failed("已经在录屏了");
            }

            _finish = finish;
        }

        ScreenRecorder? recorder = null;
        RecordingHud? hud = null;
        RecordingFrameWindow? frame = null;
        try
        {
            try
            {
                recorder = await ScreenRecorder.StartAsync(selection, options).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                return RecordingSessionOutcome.Failed(error.Message);
            }

            var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.Failed += message => failure.TrySetResult(message);

            frame = new RecordingFrameWindow(selection);
            frame.Start();

            var active = recorder;
            hud = new RecordingHud(selection, () => (active.Clock.Elapsed, active.Clock.IsPaused));
            hud.ButtonPressed += button =>
            {
                switch (button)
                {
                    case RecordingHudButton.Pause:
                        if (active.Clock.IsPaused)
                        {
                            active.Resume();
                        }
                        else
                        {
                            active.Pause();
                        }

                        hud.Refresh();
                        break;

                    case RecordingHudButton.Finish:
                        finish.TrySetResult(true);
                        break;

                    case RecordingHudButton.Cancel:
                        finish.TrySetResult(false);
                        break;
                }
            };
            hud.Start();

            using var registration = cancellationToken.Register(() => finish.TrySetResult(false));

            var ended = await Task.WhenAny(finish.Task, failure.Task).ConfigureAwait(false);

            // 先收起控制条和边框，再收尾编码（写 moov 可能要几百毫秒，界面不该挂着）。
            hud.Close();
            frame.Close();

            if (ended == failure.Task)
            {
                await recorder.CancelAsync().ConfigureAwait(false);
                return RecordingSessionOutcome.Failed(failure.Task.Result);
            }

            if (!finish.Task.Result)
            {
                await recorder.CancelAsync().ConfigureAwait(false);
                return RecordingSessionOutcome.Cancelled();
            }

            try
            {
                return RecordingSessionOutcome.Completed(await recorder.StopAsync().ConfigureAwait(false));
            }
            catch (Exception error)
            {
                return RecordingSessionOutcome.Failed(error.Message);
            }
        }
        finally
        {
            hud?.Close();
            frame?.Close();
            lock (_sync)
            {
                _finish = null;
            }
        }
    }
}
