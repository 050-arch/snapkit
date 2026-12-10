using System.Collections.Concurrent;
using Ta.HotKeys;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI.Home;

namespace Ta.Shell.Composition;

/// <summary>录新快捷键期间的暂停状态。到点自动恢复，免得快捷键一直失灵。</summary>
internal sealed class HotKeyPause
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private DateTime? _until;

    public bool Active => _until is not null;

    public bool Expired => _until is { } until && DateTime.UtcNow >= until;

    public void Begin() => _until = DateTime.UtcNow + Limit;

    public void End() => _until = null;
}

/// <summary>主界面改快捷键。注册快捷键只能在主线程做，所以都排进主循环的队列。</summary>
internal sealed class HomeHotKeys : IHomeHotKeys
{
    private readonly PlatformHotKeyService _service;
    private readonly Func<AppModel> _app;
    private readonly ConcurrentQueue<Action> _main;
    private readonly HotKeyPause _pause;

    public HomeHotKeys(PlatformHotKeyService service, Func<AppModel> app, ConcurrentQueue<Action> main, HotKeyPause pause)
    {
        _service = service;
        _app = app;
        _main = main;
        _pause = pause;
    }

    public IReadOnlyDictionary<GlobalHotKeyAction, HotKeyShortcut> Shortcuts => _service.Shortcuts;

    public bool Blocked => _app().HotKeyRegistrationPending;

    public void Pause(bool on) => _main.Enqueue(() =>
    {
        if (on)
        {
            _pause.Begin();
            _service.Pause();
        }
        else if (_pause.Active)
        {
            _pause.End();
            _service.Reload();
        }
    });

    public Task<string?> ChangeAsync(GlobalHotKeyAction action, HotKeyShortcut shortcut)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Enqueue(() =>
        {
            try
            {
                _pause.End();
                var failure = _service.TryChange(action, shortcut);
                if (failure is null && _app().HotKeyRegistrationPending)
                {
                    _app().RetryHotKeyRegistration();
                }

                done.SetResult(failure);
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        });
        return done.Task;
    }
}
