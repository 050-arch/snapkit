using System.Diagnostics;

namespace Ta.Recording;

/// <summary>
/// 录屏计时：只累计「正在录」的时间，暂停的那段不计入视频时长（纯逻辑，时间源可注入）。
/// 线程安全：捕获线程读、HUD 按钮线程写。
/// </summary>
public sealed class RecordingClock
{
    private readonly Func<TimeSpan> _now;
    private readonly object _sync = new();
    private TimeSpan _accumulated;
    private TimeSpan? _runningSince;
    private bool _started;

    public RecordingClock(Func<TimeSpan>? now = null)
    {
        if (now is null)
        {
            var stopwatch = Stopwatch.StartNew();
            now = () => stopwatch.Elapsed;
        }

        _now = now;
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _runningSince is not null;
            }
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_sync)
            {
                return _started && _runningSince is null;
            }
        }
    }

    /// <summary>已录时长（不含暂停）。</summary>
    public TimeSpan Elapsed
    {
        get
        {
            lock (_sync)
            {
                return _runningSince is { } since ? _accumulated + (_now() - since) : _accumulated;
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _runningSince = _now();
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_runningSince is { } since)
            {
                _accumulated += _now() - since;
                _runningSince = null;
            }
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (_started && _runningSince is null)
            {
                _runningSince = _now();
            }
        }
    }

    /// <summary>HUD 上的时长文本：不到一小时 mm:ss，否则 h:mm:ss。</summary>
    public static string Format(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
}
